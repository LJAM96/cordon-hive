//! Keeps the machine-wide (Velopack, per-machine MSI) Hive install up to date.
//!
//! Lab users are not administrators, so the app cannot update its own Program Files install. The agent runs
//! as SYSTEM: it polls the server's update feed (`agent/updates/releases.win.json`, device-authenticated),
//! downloads and SHA-256-verifies newer full packages into ProgramData, and applies them with Velopack's
//! `Update.exe apply` only while no one has the Hive app open (typically at boot before logon, or after
//! logoff), so nobody's session is interrupted. The package's update hook then refreshes this agent itself.

use std::path::{Path, PathBuf};

use hive_transport::AgentTransport;
use serde::Deserialize;
use sha2::{Digest, Sha256};

use crate::config::AgentConfig;

pub const PACKAGE_ID: &str = "CordonHive";
const FEED_FILE: &str = "releases.win.json";
const APP_IMAGE_NAME: &str = "Hive.App.exe";
/// Written just before applying an update: which version, so the restarted agent reopens the app afterwards.
const RELAUNCH_MARKER: &str = "relaunch-app.txt";
/// How long an apply may take before the agent gives up waiting and reopens the app anyway.
const RELAUNCH_WINDOW: std::time::Duration = std::time::Duration::from_secs(10 * 60);
/// After this many failed applies of one version, stop asking the app to restart for it (it then applies the
/// next time Hive is closed naturally, e.g. at logoff).
const MAX_RESTART_ATTEMPTS: u32 = 3;

static PENDING_VERSION: std::sync::Mutex<Option<String>> = std::sync::Mutex::new(None);
static ATTEMPTS: std::sync::Mutex<Option<(String, u32)>> = std::sync::Mutex::new(None);

fn attempts_for(version: &str) -> u32 {
    ATTEMPTS
        .lock()
        .ok()
        .and_then(|a| a.as_ref().filter(|(v, _)| v == version).map(|(_, n)| *n))
        .unwrap_or(0)
}

fn record_attempt(version: &str) {
    if let Ok(mut slot) = ATTEMPTS.lock() {
        let next = attempts_for_locked(slot.as_ref(), version) + 1;
        *slot = Some((version.to_string(), next));
    }
}

fn attempts_for_locked(slot: Option<&(String, u32)>, version: &str) -> u32 {
    slot.filter(|(v, _)| v == version).map_or(0, |(_, n)| *n)
}

/// The downloaded update waiting for the app to close, if any (reported to the app over IPC).
pub fn pending_version() -> Option<String> {
    PENDING_VERSION.lock().ok().and_then(|v| v.clone())
}

/// True while an applied update still has to reopen the app (check again soon).
pub fn relaunch_pending() -> bool {
    staging_dir().join(RELAUNCH_MARKER).is_file()
}

fn set_pending_version(version: Option<String>) {
    if let Ok(mut slot) = PENDING_VERSION.lock() {
        *slot = version;
    }
}

#[derive(Debug, Clone, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
pub struct FeedAsset {
    pub package_id: String,
    pub version: String,
    #[serde(rename = "Type")]
    pub asset_type: String,
    pub file_name: String,
    #[serde(rename = "SHA256", default)]
    pub sha256: String,
    #[serde(default)]
    pub size: u64,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ReleaseFeed {
    #[serde(default)]
    pub assets: Vec<FeedAsset>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum UpdateOutcome {
    Disabled,
    UpToDate,
    /// Downloaded and verified, waiting until no one is running the app.
    Staged(String),
    Applying(String),
}

/// Parses `major.minor.patch` (pre-release/build suffixes ignored).
pub fn parse_version(value: &str) -> Option<(u64, u64, u64)> {
    let core = value.trim().split(['-', '+']).next()?;
    let mut parts = core.split('.').map(|p| p.parse::<u64>().ok());
    Some((
        parts.next()??,
        parts.next().flatten()?,
        parts.next().flatten()?,
    ))
}

/// Version of the installed package, from Velopack's `current\sq.version` nuspec.
pub fn installed_version(install_root: &Path) -> Option<(u64, u64, u64)> {
    let text = std::fs::read_to_string(install_root.join("current").join("sq.version")).ok()?;
    let start = text.find("<version>")? + "<version>".len();
    let end = start + text[start..].find("</version>")?;
    parse_version(&text[start..end])
}

/// Newest full package for this app that is strictly newer than `installed`.
pub fn select_update(feed: &ReleaseFeed, installed: (u64, u64, u64)) -> Option<&FeedAsset> {
    feed.assets
        .iter()
        .filter(|a| a.package_id.eq_ignore_ascii_case(PACKAGE_ID))
        .filter(|a| a.asset_type.eq_ignore_ascii_case("Full"))
        .filter(|a| is_safe_file_name(&a.file_name) && !a.sha256.trim().is_empty())
        .filter_map(|a| parse_version(&a.version).map(|v| (v, a)))
        .filter(|(v, _)| *v > installed)
        .max_by_key(|(v, _)| *v)
        .map(|(_, a)| a)
}

pub fn sha256_matches(bytes: &[u8], expected_hex: &str) -> bool {
    hex::encode(Sha256::digest(bytes)).eq_ignore_ascii_case(expected_hex.trim())
}

fn is_safe_file_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 200
        && name
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_'))
        && !name.starts_with('.')
}

fn staging_dir() -> PathBuf {
    let program_data =
        std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(program_data)
        .join("CordonHive")
        .join("updates")
}

/// One update pass. Blocking (network + disk); call from a blocking task.
pub fn check_and_apply<T: AgentTransport + ?Sized>(
    config: &AgentConfig,
    transport: &T,
) -> Result<UpdateOutcome, String> {
    let Some(root) = config
        .app_install_root
        .as_deref()
        .map(str::trim)
        .filter(|r| !r.is_empty())
        .map(PathBuf::from)
    else {
        return Ok(UpdateOutcome::Disabled);
    };
    let update_exe = root.join("Update.exe");
    if !update_exe.is_file() {
        return Ok(UpdateOutcome::Disabled);
    }
    let installed = installed_version(&root).ok_or("cannot read installed app version")?;
    reopen_app_after_update(&root, installed);
    let thumbprint = config.certificate_thumbprint.as_deref();
    let api = config.api_base_url.trim();

    let feed_bytes = transport
        .download_update_file(api, thumbprint, FEED_FILE)
        .map_err(|e| format!("update feed: {e}"))?;
    let feed: ReleaseFeed =
        serde_json::from_slice(&feed_bytes).map_err(|e| format!("update feed JSON: {e}"))?;
    let Some(asset) = select_update(&feed, installed) else {
        set_pending_version(None);
        return Ok(UpdateOutcome::UpToDate);
    };

    let dir = staging_dir();
    std::fs::create_dir_all(&dir).map_err(|e| format!("create {}: {e}", dir.display()))?;
    let package = dir.join(&asset.file_name);
    let staged_ok = std::fs::read(&package)
        .map(|b| sha256_matches(&b, &asset.sha256))
        .unwrap_or(false);
    if !staged_ok {
        let bytes = transport
            .download_update_file(api, thumbprint, &asset.file_name)
            .map_err(|e| format!("download {}: {e}", asset.file_name))?;
        if !sha256_matches(&bytes, &asset.sha256) {
            return Err(format!("{} failed SHA-256 verification", asset.file_name));
        }
        let partial = package.with_extension("partial");
        std::fs::write(&partial, &bytes).map_err(|e| format!("write package: {e}"))?;
        std::fs::rename(&partial, &package).map_err(|e| format!("stage package: {e}"))?;
        tracing::info!(version = %asset.version, "app update downloaded and verified");
    }

    // Never restart the agent under a running tool install; try again on the next pass.
    if crate::installs::install_active() {
        set_pending_version(None);
        return Ok(UpdateOutcome::Staged(asset.version.clone()));
    }

    if hive_windows::telemetry::is_process_running(APP_IMAGE_NAME) {
        // The app sees this over IPC and restarts itself once nobody is in the middle of something.
        let ask_app = attempts_for(&asset.version) < MAX_RESTART_ATTEMPTS;
        set_pending_version(ask_app.then(|| asset.version.clone()));
        return Ok(UpdateOutcome::Staged(asset.version.clone()));
    }

    let _ = std::fs::write(dir.join(RELAUNCH_MARKER), &asset.version);
    set_pending_version(None);
    record_attempt(&asset.version);
    spawn_detached_apply(&update_exe, &root, &package)?;
    Ok(UpdateOutcome::Applying(asset.version.clone()))
}

/// After an update has been applied (this agent was restarted by the package hook), reopen the Hive app on the
/// desktops of everyone signed in, as the app would have been running for them before it closed to update.
fn reopen_app_after_update(root: &Path, installed: (u64, u64, u64)) {
    let marker = staging_dir().join(RELAUNCH_MARKER);
    let Ok(text) = std::fs::read_to_string(&marker) else {
        return;
    };
    let fresh = std::fs::metadata(&marker)
        .and_then(|m| m.modified())
        .ok()
        .and_then(|t| t.elapsed().ok())
        .is_some_and(|age| age < RELAUNCH_WINDOW);
    let applied = parse_version(&text).is_some_and(|v| v <= installed);
    if !applied && fresh {
        // Still applying; try again on the next pass.
        return;
    }
    let _ = std::fs::remove_file(&marker);
    // Reopen Hive either way: after a successful update, or because applying it failed and Hive must not stay
    // closed for the people who had it open.
    let exe = root.join("current").join(APP_IMAGE_NAME);
    let sessions = hive_windows::user_sessions::launch_in_active_sessions(&exe, "--background");
    if applied {
        tracing::info!(version = %text.trim(), ?sessions, "reopened Hive after updating it");
    } else {
        tracing::warn!(version = %text.trim(), ?sessions, "Hive update did not apply in time; reopened the current version");
    }
}

/// Starts `Update.exe apply` outside this service's process tree: the package's update hook stops and
/// restarts this service, which must not take the updater down with it.
fn spawn_detached_apply(update_exe: &Path, root: &Path, package: &Path) -> Result<(), String> {
    let mut command = std::process::Command::new(update_exe);
    command
        .arg("apply")
        .arg("--silent")
        .arg("--norestart")
        .arg("--rootDir")
        .arg(root)
        .arg("--package")
        .arg(package)
        .current_dir(root);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const DETACHED_PROCESS: u32 = 0x0000_0008;
        const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;
        const CREATE_BREAKAWAY_FROM_JOB: u32 = 0x0100_0000;
        command.creation_flags(
            DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_BREAKAWAY_FROM_JOB,
        );
    }
    command
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("start Update.exe: {e}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn asset(version: &str, kind: &str) -> FeedAsset {
        FeedAsset {
            package_id: PACKAGE_ID.into(),
            version: version.into(),
            asset_type: kind.into(),
            file_name: format!("CordonHive-{version}-{}.nupkg", kind.to_lowercase()),
            sha256: "AB".into(),
            size: 1,
        }
    }

    #[test]
    fn parses_velopack_feed_and_selects_newest_full_package() {
        let json = r#"{"Assets":[
            {"PackageId":"CordonHive","Version":"0.1.0","Type":"Full","FileName":"CordonHive-0.1.0-full.nupkg","SHA1":"x","SHA256":"5C","Size":9},
            {"PackageId":"CordonHive","Version":"0.3.0","Type":"Delta","FileName":"CordonHive-0.3.0-delta.nupkg","SHA256":"5D","Size":9},
            {"PackageId":"CordonHive","Version":"0.2.0","Type":"Full","FileName":"CordonHive-0.2.0-full.nupkg","SHA256":"5E","Size":9}]}"#;
        let feed: ReleaseFeed = serde_json::from_str(json).unwrap();

        let chosen = select_update(&feed, (0, 1, 0)).unwrap();
        assert_eq!(chosen.version, "0.2.0");
        assert!(select_update(&feed, (0, 2, 0)).is_none());
    }

    #[test]
    fn ignores_other_packages_unsafe_names_and_missing_hashes() {
        let mut other = asset("9.0.0", "Full");
        other.package_id = "Other".into();
        let mut traversal = asset("9.0.0", "Full");
        traversal.file_name = "..\\evil.nupkg".into();
        let mut unhashed = asset("9.0.0", "Full");
        unhashed.sha256 = String::new();
        let feed = ReleaseFeed {
            assets: vec![other, traversal, unhashed],
        };

        assert!(select_update(&feed, (0, 0, 1)).is_none());
    }

    #[test]
    fn reads_installed_version_from_sq_version() {
        let dir = tempfile::TempDir::new().unwrap();
        std::fs::create_dir_all(dir.path().join("current")).unwrap();
        std::fs::write(
            dir.path().join("current").join("sq.version"),
            "<package><metadata><id>CordonHive</id><version>1.4.2</version></metadata></package>",
        )
        .unwrap();

        assert_eq!(installed_version(dir.path()), Some((1, 4, 2)));
    }

    #[test]
    fn version_parsing_and_hash_check() {
        assert_eq!(parse_version("1.2.3-beta+5"), Some((1, 2, 3)));
        assert_eq!(parse_version("1.2"), None);
        assert!(sha256_matches(
            b"abc",
            "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"
        ));
        assert!(!sha256_matches(b"abd", "BA7816BF"));
    }

    #[test]
    fn disabled_without_install_root() {
        let transport = hive_transport::FakeTransport::new();
        let outcome = check_and_apply(&AgentConfig::default(), &transport).unwrap();
        assert_eq!(outcome, UpdateOutcome::Disabled);
    }
}
