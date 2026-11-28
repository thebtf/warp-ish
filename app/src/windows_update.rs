use std::fs;
use std::io::{self, Write as _};
use std::os::windows::process::CommandExt as _;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, Instant};

use anyhow::{Context as _, Result};
use directories::BaseDirs;
use uuid::Uuid;
use warp_core::channel::ChannelState;
use winreg::RegKey;
use winreg::enums::HKEY_CURRENT_USER;

const UNINSTALL_KEY: &str =
    r"Software\Microsoft\Windows\CurrentVersion\Uninstall\dev.warpish.WarpIsh_is1";
const CREATE_NO_WINDOW: u32 = 0x08000000;

fn channel() -> Option<PathBuf> {
    Some(
        BaseDirs::new()?
            .data_local_dir()
            .join("warpish")
            .join("warp-ish-staged-updates"),
    )
}

fn installation() -> Option<PathBuf> {
    let key = RegKey::predef(HKEY_CURRENT_USER)
        .open_subkey(UNINSTALL_KEY)
        .ok()?;
    let path: String = key.get_value("InstallLocation").ok()?;
    let directory = PathBuf::from(path);
    let current = std::env::current_exe().ok()?.canonicalize().ok()?;
    (directory.join("warp-ish.exe").canonicalize().ok()? == current).then_some(directory)
}

pub(crate) fn enabled() -> Option<bool> {
    installation()?;
    Some(channel()?.join("automatic-updates").is_file())
}

pub(crate) fn set_enabled(enable: bool) -> Result<()> {
    let directory =
        installation().context("The current executable is not the installed warp-ish")?;
    let cache = channel().context("Cannot locate the update cache")?;
    let flag = cache.join("automatic-updates");
    if enable {
        fs::create_dir_all(&cache)?;
        fs::write(&flag, b"enabled\n")?;
        stage(&directory);
    } else if flag.exists() {
        fs::remove_file(flag)?;
    }
    Ok(())
}

fn worker(exe: &Path, command: &str, installation: &Path) -> Command {
    let mut process = Command::new(exe);
    process
        .creation_flags(CREATE_NO_WINDOW)
        .arg(command)
        .arg(installation)
        .arg(ChannelState::windows_warp_ish_data_profile().unwrap_or_default());
    process
}

fn stage(installation: &Path) {
    let _ = worker(
        &installation.join("warp-ish-updater.exe"),
        "stage",
        installation,
    )
    .spawn();
}

fn apply_busy(cache: &Path) -> bool {
    fs::File::open(cache.join("apply.lock"))
        .is_err_and(|err| matches!(err.raw_os_error(), Some(32 | 33)))
}

fn handoff(installation: &Path, cache: &Path) -> Result<bool> {
    let id = Uuid::new_v4().simple().to_string();
    let executable = cache.join(format!("worker-{id}.exe"));
    let mut temporary = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&executable)?;
    let mut installed = fs::File::open(installation.join("warp-ish-updater.exe"))?;
    io::copy(&mut installed, &mut temporary)?;
    temporary.flush()?;
    drop(temporary);
    let signal = cache.join(format!("handoff-{id}"));
    let result = (|| -> Result<bool> {
        let mut child = worker(&executable, "apply", installation)
            .arg(std::process::id().to_string())
            .arg(id)
            .spawn()?;
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if signal.is_file() {
                return Ok(true);
            }
            if child.try_wait()?.is_some() {
                return Ok(false);
            }
            std::thread::sleep(Duration::from_millis(25));
        }
        // If the worker missed its handshake, leave the terminal open. It also times out waiting for us.
        Ok(false)
    })();
    let _ = fs::remove_file(signal);
    let _ = fs::remove_file(executable);
    result
}

/// Called after Windows single-instance forwarding and before opening user databases or creating PTYs.
pub(crate) fn on_primary_start() -> bool {
    let Some(cache) = channel() else { return false };
    let pending = cache.join("transaction.json").is_file();
    let directory = installation().or_else(|| {
        // A Setup interrupted while replacing its uninstall key can still recover offline.
        // The worker authenticates the journal independently using this installation's identity.
        if !pending {
            return None;
        }
        let directory = PathBuf::from(fs::read_to_string(cache.join("installation.path")).ok()?);
        let current = std::env::current_exe().ok()?.canonicalize().ok()?;
        (directory.join("warp-ish.exe").canonicalize().ok()? == current).then_some(directory)
    });
    let Some(directory) = directory else {
        return false;
    };
    if apply_busy(&cache) {
        return true;
    }
    if std::env::args_os().len() != 1
        || std::env::var_os("WARP_DATA_PROFILE").is_some()
        || !(pending || cache.join("automatic-updates").is_file())
    {
        return false;
    }
    if let Ok(entries) = fs::read_dir(&cache) {
        for entry in entries.flatten() {
            let name = entry.file_name();
            let Some(name) = name.to_str() else { continue };
            if let Some(id) = name
                .strip_prefix("worker-")
                .and_then(|n| n.strip_suffix(".exe"))
                && id.len() == 32
                && Uuid::parse_str(id).is_ok()
                && entry.file_type().is_ok_and(|t| t.is_file())
            {
                let _ = fs::remove_file(entry.path());
            }
        }
    }
    if pending || cache.join("candidate.json").is_file() {
        match handoff(&directory, &cache) {
            Ok(true) => return true,
            Ok(false) => {}
            Err(error) => log::warn!("Could not hand off the update: {error:#}"),
        }
    }
    stage(&directory);
    false
}

pub(crate) fn is_private_probe() -> bool {
    let Ok(id) = std::env::var("WARP_ISH_UPDATE_HEALTH") else {
        return false;
    };
    id.len() == 32
        && Uuid::parse_str(&id).is_ok()
        && std::env::var("WARP_DATA_PROFILE").is_ok_and(|profile| profile == format!("update-{id}"))
        && std::env::args_os().any(|arg| arg == "--finish-update")
}

/// A worker crash must not strand the private validation copy as a running terminal.
pub(crate) fn arm_probe_deadline() {
    if is_private_probe() {
        std::thread::spawn(|| {
            std::thread::sleep(Duration::from_secs(135));
            std::process::exit(1);
        });
    }
}

/// The copied profile has gone through normal SQLite migration. Exit before restoring any
/// windows, executing a user's shell profile, or relaunching a saved process.
#[cfg(feature = "local_tty")]
pub(crate) fn finish_private_probe(database_ready: bool) {
    if !is_private_probe() {
        return;
    }
    let run = || -> Result<()> {
        anyhow::ensure!(database_ready, "The migrated profile could not be read");
        warp_terminal::local_tty::windows::check_update_shell()?;
        let version =
            ChannelState::app_version().context("Could not read the installed release version")?;
        anyhow::ensure!(
            std::env::var("WARP_ISH_EXPECTED_VERSION")? == version.trim_start_matches('v'),
            "Installed candidate version differs from the staged release"
        );
        Ok(())
    };
    if let Err(error) = run() {
        log::warn!("Private update validation failed: {error:#}");
        std::process::exit(1);
    }
    // Reserved success status for the isolated worker-owned process. A normal GUI exit is zero.
    std::process::exit(67);
}
