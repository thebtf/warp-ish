use super::{ChannelState, OnceLock, Path, PathBuf, fs, root};
use serde::{Deserialize, Serialize};
use std::io::{BufRead, BufReader, Read, Write};
use sysinfo::{Pid, ProcessRefreshKind, ProcessesToUpdate, System, UpdateKind};
use uuid::Uuid;

// Shells consult this projection only when the entered command names OMP. An
// existing shell therefore sees preference changes without an idle watcher.
pub(super) fn update_marker(directory: &Path, enabled: bool) -> std::io::Result<()> {
    let marker = directory.join("plain-enabled");
    if enabled {
        fs::create_dir_all(directory)?;
        fs::File::create(marker)?;
    } else if let Err(error) = fs::remove_file(marker)
        && error.kind() != std::io::ErrorKind::NotFound
    {
        return Err(error);
    }
    Ok(())
}

pub(crate) fn set_enabled(enabled: bool) {
    if let Some(directory) = root()
        && let Err(error) = update_marker(&directory, enabled)
    {
        log::warn!("Could not apply the OMP restore preference to running shells: {error}");
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Registration {
    ordinary: bool,
    profile: Option<String>,
    #[serde(default)]
    transcript: Option<PathBuf>,
    #[serde(default)]
    session_id: Option<String>,
    pane: String,
    token: String,
    program: PathBuf,
    cwd: PathBuf,
    agent_dir: PathBuf,
    shell_pid: u32,
    shell_started: u64,
    launch_started: u64,
}

fn read_registration(path: &Path) -> Option<Registration> {
    serde_json::from_str(&bounded_text(path)?).ok()
}

pub(super) fn is_plain(path: &Path) -> bool {
    read_registration(path).is_some_and(|registration| registration.ordinary)
}

// Compare Windows file identities across case differences in existing paths.
fn same_path(first: &Path, second: &Path) -> bool {
    same_file::is_same_file(first, second).unwrap_or(false)
}

fn live_child(record: &Registration, processes: &OnceLock<System>) -> bool {
    let system = processes.get_or_init(|| {
        let mut system = System::new();
        system.refresh_processes_specifics(
            ProcessesToUpdate::All,
            true,
            ProcessRefreshKind::nothing().with_exe(UpdateKind::OnlyIfNotSet),
        );
        system
    });
    let pid = Pid::from_u32(record.shell_pid);
    if !system
        .process(pid)
        .is_some_and(|shell| shell.start_time() == record.shell_started)
    {
        return false;
    }
    let mut children = system.processes().values().filter(|child| {
        child.parent() == Some(pid)
            && child
                .name()
                .as_encoded_bytes()
                .eq_ignore_ascii_case(b"omp.exe")
    });
    let Some(child) = children.next() else {
        return false;
    };
    children.next().is_none()
        && child.start_time() >= record.launch_started
        && child
            .exe()
            .is_some_and(|exe| same_path(exe, &record.program))
}

pub(super) fn capture(
    path: &Path,
    pane: &str,
    processes: Option<&OnceLock<System>>,
) -> Option<Registration> {
    let mut record = read_registration(path)?;
    if !record.ordinary
        || record.pane != pane
        || record.token.len() != 32
        || !record.token.bytes().all(|b| b.is_ascii_hexdigit())
        || !record.program.is_absolute()
        || !record.agent_dir.is_absolute()
        || !record.cwd.is_absolute()
    {
        return None;
    }
    let crumb = record.agent_dir.join("terminal-sessions").join(format!(
        "apple-{}-{pane}-{}",
        ChannelState::data_domain(),
        record.token
    ));
    let content = bounded_text(&crumb)?;
    let mut lines = content.lines();
    if !same_path(Path::new(lines.next()?), &record.cwd) {
        return None;
    }
    let transcript = Path::new(lines.next()?);
    if !transcript.is_absolute() || !transcript.extension()?.eq_ignore_ascii_case("jsonl") {
        return None;
    }
    record.session_id = Some(transcript_id(transcript)?);
    if processes.is_some_and(|sys| !live_child(&record, sys)) {
        return None;
    }
    record.transcript = Some(transcript.to_owned());
    Some(record)
}

// OMP's physical JSONL starts with a session header, optionally preceded by
// its fixed-width title slot. Read only these two records under one byte cap.
fn transcript_id(path: &Path) -> Option<String> {
    #[derive(Deserialize)]
    struct Header {
        r#type: String,
        id: Option<String>,
    }
    let mut reader = BufReader::new(fs::File::open(path).ok()?.take(65536));
    let mut line = String::new();
    let mut next = || -> Option<Header> {
        line.clear();
        reader.read_line(&mut line).ok()?;
        if !line.ends_with('\n') {
            return None;
        }
        serde_json::from_str(&line).ok()
    };
    let mut header = next()?;
    if header.r#type == "title" {
        header = next()?;
    }
    let id = header.id?;
    (header.r#type == "session" && Uuid::parse_str(&id).is_ok()).then_some(id)
}

fn bounded_text(path: &Path) -> Option<String> {
    let mut text = String::new();
    fs::File::open(path)
        .ok()?
        .take(65537)
        .read_to_string(&mut text)
        .ok()?;
    (text.len() <= 65536).then_some(text)
}

pub(super) fn publish(source: &Path, pending: &Path, record: Registration) {
    fn persist(source: &Path, pending: &Path, record: &Registration) -> std::io::Result<()> {
        let mut snapshot = tempfile::NamedTempFile::new_in(source.parent().unwrap())?;
        serde_json::to_writer(&mut snapshot, record)?;
        snapshot.flush()?;
        snapshot.as_file().sync_all()?;
        // If PowerShell already returned to its prompt, it moved the registration
        // to manual or deleted it. Atomically claim it before publishing anything.
        let claimed = source.with_extension(format!("{}.sealing", record.token));
        super::move_if_absent(source, &claimed).map_err(std::io::Error::other)?;
        let saved = snapshot.persist_noclobber(pending);
        fs::remove_file(claimed)?;
        saved?;
        Ok(())
    }
    if let Err(error) = persist(source, pending, &record) {
        log::warn!(
            "Could not retain the active OMP launch for pane {}: {error}",
            record.pane
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_session_header_with_or_without_omps_fixed_width_title_slot() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("conversation.jsonl");
        let id = Uuid::new_v4().to_string();
        let header = serde_json::json!({"type":"session","id":id}).to_string();
        for title in ["", "a renamed conversation"] {
            let slot = serde_json::json!({"type":"title","v":1,"title":title,"pad":"   "});
            fs::write(&path, format!("{slot}\n{header}\n")).unwrap();
            assert_eq!(transcript_id(&path).as_deref(), Some(id.as_str()));
        }
        fs::write(&path, format!("{header}\n")).unwrap();
        assert_eq!(transcript_id(&path).as_deref(), Some(id.as_str()));
        fs::write(&path, format!("{{\"type\":\"message\"}}\n{header}\n")).unwrap();
        assert!(transcript_id(&path).is_none());
    }
}
