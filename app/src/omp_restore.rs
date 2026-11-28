//! File ownership for the opt-in Windows PowerShell OMP restore command.
//! An ordinary exit removes the running registration. Application shutdown
//! transfers it before tearing down the PTY, so the shell cannot erase it.
mod plain;
pub(crate) use plain::set_enabled;
use std::{
    ffi::OsString,
    fs,
    os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    sync::OnceLock,
};

use uuid::Uuid;
use warp_core::channel::ChannelState;
use windows::{
    Win32::Storage::FileSystem::{FILE_SHARE_DELETE, MoveFileW},
    core::HSTRING,
};

fn owner() -> &'static Uuid {
    static OWNER: OnceLock<Uuid> = OnceLock::new();
    OWNER.get_or_init(Uuid::new_v4)
}

fn root() -> Option<PathBuf> {
    let dir = warp_core::paths::state_dir();
    dir.is_absolute().then(|| dir.join("omp-restore"))
}

pub(crate) fn environment(env: &mut std::collections::HashMap<OsString, OsString>, pane: &[u8]) {
    let Ok(pane) = Uuid::from_slice(pane) else {
        return;
    };
    let name = pane.simple().to_string();
    env.insert(
        "TERM_SESSION_ID".into(),
        format!("{}-{name}", ChannelState::data_domain()).into(),
    );
    if let Some(root) = root() {
        env.insert(
            "WARP_ISH_OMP_PLAIN_SETTING".into(),
            root.join("plain-enabled").into_os_string(),
        );
        let directory = root.join(&name);
        env.insert(
            "WARP_ISH_OMP_ACTIVE".into(),
            directory
                .join(format!("{}.active", owner().simple()))
                .into_os_string(),
        );
        env.insert(
            "WARP_ISH_OMP_PENDING".into(),
            directory.join("pending").into_os_string(),
        );
    }
}

pub(crate) fn pending(pane: &[u8], allow_plain: bool) -> bool {
    let (Ok(pane), Some(root)) = (Uuid::from_slice(pane), root()) else {
        return false;
    };
    let directory = root.join(pane.simple().to_string());
    if !recover(&directory) {
        return false;
    }
    let pending = directory.join("pending");
    if !allow_plain && plain::is_plain(&pending) {
        let manual = directory.join("pending.manual");
        if move_if_absent(&pending, &manual).is_err() && manual.is_file() {
            // An older manual retry already exists. Never arm this automatic
            // registration again just because the preference is later enabled.
            let _ = fs::remove_file(&pending);
        }
        return false;
    }
    true
}

fn move_if_absent(from: &Path, to: &Path) -> windows::core::Result<()> {
    // Both strings are owned and terminated. MoveFileW leaves an existing
    // destination untouched, including one published by a competing process.
    unsafe {
        MoveFileW(
            &HSTRING::from(from.as_os_str()),
            &HSTRING::from(to.as_os_str()),
        )
    }
}

fn recover(directory: &Path) -> bool {
    let pending = directory.join("pending");
    let Ok(entries) = directory.read_dir() else {
        return false;
    };
    let mut active = entries.filter_map(Result::ok).filter_map(|entry| {
        let path = entry.path();
        match path.extension()?.to_str()? {
            "active" => Some(path),
            "plain" => {
                // A normal close seals first. An abandoned, unsealed plain
                // launch has no verified foreground process after a crash.
                if let Ok(_claim) = fs::OpenOptions::new()
                    .read(true)
                    .write(true)
                    .share_mode(FILE_SHARE_DELETE.0)
                    .open(&path)
                {
                    let _ = fs::remove_file(path);
                }
                None
            }
            _ => None,
        }
    });
    let Some(path) = active.next() else {
        return pending.is_file();
    };
    if active.next().is_some() || pending.is_file() {
        return false;
    }
    // The PowerShell launcher holds a read lease that denies writes. Windows
    // releases it even on power loss. Never take a live shell's registration.
    let Ok(_claim) = fs::OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(FILE_SHARE_DELETE.0)
        .open(&path)
    else {
        return false;
    };
    move_if_absent(&path, &pending).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recover_only_one_inactive_registration() {
        let dir = tempfile::tempdir().unwrap();
        let active = dir.path().join("first.active");
        fs::write(&active, "one").unwrap();
        let lease = fs::OpenOptions::new()
            .read(true)
            .share_mode(
                windows::Win32::Storage::FileSystem::FILE_SHARE_READ.0 | FILE_SHARE_DELETE.0,
            )
            .open(&active)
            .unwrap();
        assert!(!recover(dir.path()));
        drop(lease);
        let other = dir.path().join("second.active");
        fs::write(&other, "two").unwrap();
        assert!(!recover(dir.path()));
        fs::remove_file(other).unwrap();
        assert!(recover(dir.path()));
        assert!(!active.exists());
        assert_eq!(
            fs::read_to_string(dir.path().join("pending")).unwrap(),
            "one"
        );
    }
}

pub(crate) fn seal_on_quit(allow_plain: bool) {
    let Some(root) = root() else { return };
    let Ok(entries) = std::fs::read_dir(&root) else {
        return;
    };
    let registration = format!("{}.active", owner().simple());
    let plain_registration = format!("{}.plain", owner().simple());
    let processes = OnceLock::new();
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(pane) = name.to_str() else { continue };
        if pane.len() != 32
            || Uuid::parse_str(pane).is_err()
            || !entry.file_type().is_ok_and(|kind| kind.is_dir())
        {
            continue;
        }
        let active = entry.path().join(&registration);
        let ordinary = entry.path().join(&plain_registration);
        let pending = entry.path().join("pending");
        if ordinary.is_file() && !active.is_file() {
            if allow_plain && let Some(record) = plain::capture(&ordinary, pane, Some(&processes)) {
                plain::publish(&ordinary, &pending, record);
            } else {
                let _ = fs::remove_file(&ordinary);
            }
        }
        // A previously restored plain launch is now owned by the synchronous
        // managed launcher. Capture its current conversation again on clean quit.
        if plain::is_plain(&active) {
            if allow_plain && let Some(record) = plain::capture(&active, pane, None) {
                plain::publish(&active, &pending, record);
            } else {
                let _ = fs::remove_file(&active);
            }
            continue;
        }
        if active.is_file()
            && let Err(error) = move_if_absent(&active, &entry.path().join("pending"))
        {
            log::warn!("Could not retain the OMP restore registration for pane {pane}: {error}");
        }
    }
}
