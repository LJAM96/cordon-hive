//! Software installs queued by the server (Software Centre requests and tools set to Force Update).
//!
//! Each cycle asks the server for this PC's queued installs and, for each one:
//! 1. verifies the signed release manifest (ECDSA P-256 over the canonical JSON, expiry, package details);
//! 2. downloads the package, checks its size and SHA-256 against the signed manifest, and keeps it in
//!    `%ProgramData%\CordonHive\packages` (reports Downloading → Staged);
//! 3. waits while any of the tool's protected processes are running, then takes the server's install lease;
//! 4. runs the installer quietly with no restart (`msiexec /i … /qn /norestart`) and reports
//!    Installing → Verifying → Verified (or PendingReboot when Windows needs a restart, or Failed);
//! 5. confirms the expected version is now installed before reporting Verified.
//!
//! The server owns the state machine; this module only ever reports transitions it allows.

use std::collections::{HashMap, HashSet};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use chrono::{DateTime, TimeDelta, Utc};
use hive_protocol::dto::{
    AgentPendingDeploymentDto, DeploymentEventRequest, SignedPortableInstall, SignedReleaseManifest,
};
use hive_protocol::signing::{VerifiedReleaseManifest, verify_release_manifest};
use hive_transport::{AgentTransport, TransportError};
use sha2::{Digest, Sha256};
use uuid::Uuid;

/// The server needs at least this much free space, or three times the package size, before downloading.
const MIN_FREE_BYTES: u64 = 2 * 1024 * 1024 * 1024;
/// How long to wait before re-checking when the PC is busy (a protected tool is open) or the lease is refused.
pub const BUSY_RETRY: TimeDelta = TimeDelta::minutes(6);
const NO_SPACE_RETRY: TimeDelta = TimeDelta::hours(1);
/// Installers that run longer than this are treated as stuck (e.g. waiting on a hidden prompt), stopped, and reported
/// as failed. Large forensic suites take 10-20 minutes; this leaves headroom without leaving a hung PC for hours.
pub const INSTALLER_TIMEOUT: Duration = Duration::from_secs(45 * 60);
/// How long a finished uninstaller's entry may linger before the removal is reported as failed.
const UNINSTALL_SETTLE: Duration = Duration::from_secs(10 * 60);

const MSI_SUCCESS: i32 = 0;
const MSI_SUCCESS_REBOOT_INITIATED: i32 = 1641;
const MSI_SUCCESS_REBOOT_REQUIRED: i32 = 3010;
const MSI_ANOTHER_INSTALL_IN_PROGRESS: i32 = 1618;

#[derive(Debug, Clone)]
pub struct InstallSettings {
    pub api_base_url: String,
    pub cert_thumbprint: Option<String>,
    pub package_dir: PathBuf,
    /// When set, only manifests signed with this key id are accepted.
    pub pinned_key_id: Option<String>,
}

/// A command line to run an installer.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InstallerCommand {
    pub program: PathBuf,
    pub args: Vec<String>,
    pub working_dir: Option<PathBuf>,
}

/// The machine-facing side of installs, separated so the pipeline can be tested without installing anything.
pub trait InstallHost: Send + Sync {
    fn free_bytes(&self, dir: &Path) -> Option<u64>;
    /// Which of `image_names` (e.g. `xwforensics64.exe`) are running now.
    fn running_processes(&self, image_names: &[String]) -> Vec<String>;
    /// Runs the installer to completion and returns its exit code.
    fn run_installer(&self, command: &InstallerCommand) -> Result<i32, String>;
    /// Versions of installed programs whose name contains `match_pattern` (case-insensitive).
    fn installed_versions(&self, match_pattern: &str) -> Vec<String>;
    /// Unpacks a portable tool's verified archive into its folder and creates its shortcuts.
    fn install_portable(&self, archive: &Path, spec: &SignedPortableInstall) -> Result<(), String>;
    /// File version of a program (for portable tools, which have no uninstall entry).
    fn file_version(&self, path: &Path) -> Option<String>;
    /// Silently removes the installed copies of a tool (before rolling back to an older version) and returns the
    /// names removed. Fails if a copy has no silent uninstall or is still there afterwards.
    fn remove_installed(
        &self,
        match_pattern: &str,
        product_name: &str,
    ) -> Result<Vec<String>, String>;
    /// Takes a portable tool off the PC: its shortcuts go, and its folder is set aside (renamed, never deleted, since
    /// it may hold cases or settings) so the tool is no longer detected.
    fn remove_portable(&self, spec: &SignedPortableInstall) -> Result<(), String>;
}

/// True while a tool's installer (or a portable unpack) is running. Hive's own self-update waits for it: applying
/// restarts this agent, which would orphan the installer and then mis-verify the half-finished install.
static INSTALL_ACTIVE: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub fn install_active() -> bool {
    INSTALL_ACTIVE.load(std::sync::atomic::Ordering::SeqCst)
}

struct InstallActiveGuard;

impl InstallActiveGuard {
    fn new() -> Self {
        INSTALL_ACTIVE.store(true, std::sync::atomic::Ordering::SeqCst);
        Self
    }
}

impl Drop for InstallActiveGuard {
    fn drop(&mut self) {
        INSTALL_ACTIVE.store(false, std::sync::atomic::Ordering::SeqCst);
    }
}

/// What the agent remembers between cycles (lost on restart, which is fine: the server holds the state).
#[derive(Debug, Default)]
pub struct InstallMemory {
    not_before: HashMap<Uuid, DateTime<Utc>>,
    awaiting_reboot: HashSet<Uuid>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum TargetOutcome {
    Verified,
    PendingReboot,
    Deferred(String),
    Failed(String),
    Waiting,
    Skipped(String),
}

/// One pass over this PC's queued installs. Transport failures end the pass (it is retried next cycle).
pub fn run_install_cycle<T: AgentTransport + ?Sized, H: InstallHost + ?Sized>(
    settings: &InstallSettings,
    transport: &T,
    host: &H,
    memory: &mut InstallMemory,
    now: DateTime<Utc>,
) -> Result<Vec<(Uuid, TargetOutcome)>, TransportError> {
    let sync =
        transport.sync_deployments(&settings.api_base_url, settings.cert_thumbprint.as_deref())?;
    if let Some(rules) = &sync.portable_detections {
        crate::portable::set_detections(rules.clone());
    }
    let live: HashSet<Uuid> = sync
        .pending_deployments
        .iter()
        .map(|d| d.target_id)
        .collect();
    memory.not_before.retain(|id, _| live.contains(id));
    memory.awaiting_reboot.retain(|id| live.contains(id));

    let mut outcomes = Vec::new();
    for item in &sync.pending_deployments {
        let runner = TargetRunner {
            settings,
            transport,
            host,
            item,
        };
        match runner.run(memory, now) {
            Ok(outcome) => outcomes.push((item.target_id, outcome)),
            // The server refused a transition (e.g. the install was cancelled meanwhile): move on.
            Err(TransportError::ClientRejected { status, detail }) => outcomes.push((
                item.target_id,
                TargetOutcome::Skipped(format!("server rejected update (HTTP {status}): {detail}")),
            )),
            Err(other) => return Err(other),
        }
    }
    Ok(outcomes)
}

struct TargetRunner<'a, T: ?Sized, H: ?Sized> {
    settings: &'a InstallSettings,
    transport: &'a T,
    host: &'a H,
    item: &'a AgentPendingDeploymentDto,
}

impl<T: AgentTransport + ?Sized, H: InstallHost + ?Sized> TargetRunner<'_, T, H> {
    /// Software Centre "Uninstall": nothing is downloaded; the tool is removed and confirmed gone.
    fn is_uninstall(&self) -> bool {
        self.item.policy.eq_ignore_ascii_case("Uninstall")
    }

    /// Rollbacks and Software Centre "Reinstall" remove the installed copy before running the installer.
    fn removes_first(&self) -> bool {
        self.item.policy.eq_ignore_ascii_case("Rollback")
            || self.item.policy.eq_ignore_ascii_case("Reinstall")
    }

    fn run(
        &self,
        memory: &mut InstallMemory,
        now: DateTime<Utc>,
    ) -> Result<TargetOutcome, TransportError> {
        let target = self.item.target_id;
        if memory.not_before.get(&target).is_some_and(|t| *t > now) {
            return Ok(TargetOutcome::Waiting);
        }

        let verified = match verify_release_manifest(
            &self.item.envelope,
            self.settings.pinned_key_id.as_deref(),
            now,
        ) {
            Ok(v) => v,
            Err(reason) => {
                return self.fail(
                    reason,
                    "The signed release manifest did not pass verification.",
                    None,
                    None,
                );
            }
        };
        let kind = match InstallerKind::from_manifest(&verified.manifest) {
            Some(kind) => kind,
            None => {
                return self.fail(
                    "installer_type_unsupported",
                    &format!(
                        "Installer type '{}' is not supported.",
                        verified.manifest.installer_type
                    ),
                    None,
                    None,
                );
            }
        };
        let stage_dir = verified.files[0].file_name.as_ref().map(|_| {
            let digest = hex::encode(Sha256::digest(&self.item.envelope.manifest_canonical_json));
            self.settings.package_dir.join(format!("{target}-{digest}"))
        });
        if let Some(name) = &verified.files[0].file_name
            && !Path::new(name)
                .extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case(kind.extension()))
        {
            return self.fail(
                "manifest_file_name_invalid",
                "The installer filename does not match its type.",
                None,
                None,
            );
        }
        let file_paths = verified
            .files
            .iter()
            .map(|file| match (&stage_dir, &file.file_name) {
                (Some(dir), Some(name)) => dir.join(name),
                _ => {
                    self.settings
                        .package_dir
                        .join(format!("{}.{}", file.sha256, kind.extension()))
                }
            })
            .collect();
        let job = Job {
            verified: &verified,
            kind,
            stage_dir,
            file_paths,
        };

        match self.item.state.as_str() {
            "Pending" => {
                self.report("Downloading", "download_started", None, None, None, None)?;
                self.stage_then_install(&job, memory, now, "Downloading")
            }
            "Downloading" => self.stage_then_install(&job, memory, now, "Downloading"),
            "Staged" => self.stage_then_install(&job, memory, now, "Staged"),
            "Deferred" => {
                if let Some(outcome) = self.stage(&job, memory, now, "Deferred")? {
                    return Ok(outcome);
                }
                self.report(
                    "Staged",
                    "retrying",
                    Some("Retrying the deferred install."),
                    None,
                    None,
                    None,
                )?;
                self.install(&job, memory, now)
            }
            // The agent stopped mid-install (service restart, power loss): find out what happened.
            "Installing" => {
                self.report(
                    "Unknown",
                    "install_interrupted",
                    Some("The agent restarted while the installer was running."),
                    None,
                    None,
                    None,
                )?;
                self.verify_with_new_lease(&job, false)
            }
            "Unknown" => self.verify_with_new_lease(&job, false),
            "Verifying" => self.verify_with_new_lease(&job, true),
            "PendingReboot" => {
                if memory.awaiting_reboot.contains(&target) {
                    Ok(TargetOutcome::Waiting)
                } else {
                    // The agent has restarted since the install asked for a reboot: check the result.
                    self.verify_with_new_lease(&job, false)
                }
            }
            other => Ok(TargetOutcome::Skipped(format!("state {other}"))),
        }
    }

    fn stage_then_install(
        &self,
        job: &Job<'_>,
        memory: &mut InstallMemory,
        now: DateTime<Utc>,
        state: &str,
    ) -> Result<TargetOutcome, TransportError> {
        if let Some(outcome) = self.stage(job, memory, now, state)? {
            return Ok(outcome);
        }
        if state == "Downloading" {
            let reason = if self.is_uninstall() {
                "nothing_to_download"
            } else {
                "package_verified"
            };
            self.report("Staged", reason, None, None, None, None)?;
        }
        self.install(job, memory, now)
    }

    /// Makes sure the verified package is on disk. Returns an outcome when the target can't proceed now.
    fn stage(
        &self,
        job: &Job<'_>,
        memory: &mut InstallMemory,
        now: DateTime<Utc>,
        state: &str,
    ) -> Result<Option<TargetOutcome>, TransportError> {
        if self.is_uninstall() {
            return Ok(None);
        }
        let manifest = &job.verified.manifest;
        let missing: Vec<_> = job
            .files()
            .enumerate()
            .filter(|(_, (path, file))| !package_matches(path, file.size_bytes, &file.sha256))
            .collect();
        if missing.is_empty() {
            return Ok(None);
        }

        let dir = job
            .stage_dir
            .as_deref()
            .unwrap_or(&self.settings.package_dir);
        std::fs::create_dir_all(dir)
            .map_err(|e| TransportError::Transient(format!("create {}: {e}", dir.display())))?;
        let size = job
            .verified
            .files
            .iter()
            .fold(0u64, |total, file| total.saturating_add(file.size_bytes));
        let needed = MIN_FREE_BYTES.max(size.saturating_mul(3));
        if self
            .host
            .free_bytes(&self.settings.package_dir)
            .is_some_and(|free| free < needed)
        {
            let until = now + NO_SPACE_RETRY;
            memory.not_before.insert(self.item.target_id, until);
            let message = format!(
                "Not enough free disk space: {} GB is needed to download and install {} {}.",
                needed.div_ceil(1024 * 1024 * 1024),
                manifest.product_name,
                manifest.version
            );
            // Deferred → Deferred is not a transition; a deferred target simply waits.
            if state != "Deferred" {
                self.report(
                    "Deferred",
                    "insufficient_disk_space",
                    Some(&message),
                    None,
                    None,
                    Some(until),
                )?;
            }
            return Ok(Some(TargetOutcome::Deferred(
                "insufficient_disk_space".into(),
            )));
        }

        for (index, (path, file)) in missing {
            let partial = self
                .settings
                .package_dir
                .join(format!("{}-{index}.partial", self.item.target_id));
            let _ = std::fs::remove_file(&partial);
            if let Err(error) = self.transport.download_package(
                &self.settings.api_base_url,
                self.settings.cert_thumbprint.as_deref(),
                file.package_id,
                &partial,
                file.size_bytes,
            ) {
                let _ = std::fs::remove_file(&partial);
                return Err(error);
            }
            if !package_matches(&partial, file.size_bytes, &file.sha256) {
                let _ = std::fs::remove_file(&partial);
                return self.fail(
                    "package_hash_mismatch",
                    "A downloaded file does not match the size and SHA-256 in the signed manifest.",
                    None,
                    None,
                ).map(Some);
            }
            let _ = std::fs::remove_file(path);
            std::fs::rename(&partial, path)
                .map_err(|e| TransportError::Transient(format!("stage package: {e}")))?;
        }
        Ok(None)
    }

    /// From Staged: wait for protected tools to close, take the lease, run the installer and verify.
    fn install(
        &self,
        job: &Job<'_>,
        memory: &mut InstallMemory,
        now: DateTime<Utc>,
    ) -> Result<TargetOutcome, TransportError> {
        let manifest = &job.verified.manifest;
        let running = self.host.running_processes(&manifest.protected_processes);
        if !running.is_empty() {
            let until = now + BUSY_RETRY;
            memory.not_before.insert(self.item.target_id, until);
            let verb = if self.is_uninstall() {
                "removing"
            } else {
                "updating"
            };
            let message = format!(
                "Waiting for {} to close before {verb} {}.",
                running.join(", "),
                manifest.product_name
            );
            self.report(
                "Deferred",
                "protected_workload_active",
                Some(&message),
                None,
                None,
                Some(until),
            )?;
            return Ok(TargetOutcome::Deferred("protected_workload_active".into()));
        }

        let lease = self.transport.acquire_deployment_lease(
            &self.settings.api_base_url,
            self.settings.cert_thumbprint.as_deref(),
            self.item.target_id,
        )?;
        let Some(lease_id) = lease.lease_id.filter(|_| lease.granted) else {
            let until = now + BUSY_RETRY;
            memory.not_before.insert(self.item.target_id, until);
            let message = lease
                .message
                .unwrap_or_else(|| "The server did not grant the install lease.".into());
            self.report(
                "Deferred",
                &lease.reason_code,
                Some(&message),
                None,
                None,
                Some(until),
            )?;
            return Ok(TargetOutcome::Deferred(lease.reason_code));
        };

        // Re-check the file right before running it.
        if !self.is_uninstall()
            && job
                .files()
                .any(|(path, file)| !package_matches(path, file.size_bytes, &file.sha256))
        {
            return self.fail(
                "package_hash_mismatch",
                "The staged package changed on disk.",
                Some(lease_id),
                None,
            );
        }

        self.report(
            "Installing",
            "installer_started",
            None,
            Some(lease_id),
            None,
            None,
        )?;
        let active = InstallActiveGuard::new();

        if self.is_uninstall() {
            let result = match (job.kind, &manifest.portable) {
                (InstallerKind::Zip, Some(portable)) => self.host.remove_portable(portable),
                _ => self
                    .host
                    .remove_installed(&manifest.verification_target, &manifest.product_name)
                    .map(|removed| {
                        tracing::info!(target_id = %self.item.target_id, ?removed, "uninstalled");
                    }),
            };
            drop(active);
            let lease_id = self.renew_lease_if_expired(lease_id, lease.lease_expires_utc)?;
            if let Err(error) = result {
                return self.fail(
                    "uninstall_failed",
                    &format!("Couldn't uninstall {}: {error}", manifest.product_name),
                    Some(lease_id),
                    None,
                );
            }
            self.report(
                "Verifying",
                "uninstall_succeeded",
                None,
                Some(lease_id),
                None,
                None,
            )?;
            return self.finish_verification(job, lease_id);
        }

        // Rolling back or reinstalling: the installed version is removed first, because most installers refuse to
        // downgrade (or skip when the same version is there). Portable tools are simply overlaid with the files.
        if self.removes_first() && job.kind != InstallerKind::Zip {
            match self
                .host
                .remove_installed(&manifest.verification_target, &manifest.product_name)
            {
                Ok(removed) => {
                    tracing::info!(target_id = %self.item.target_id, ?removed, policy = %self.item.policy, "removed installed version first");
                }
                Err(error) => {
                    let (reason, doing) = if self.item.policy.eq_ignore_ascii_case("Rollback") {
                        ("rollback_uninstall_failed", "rolling back")
                    } else {
                        ("reinstall_uninstall_failed", "reinstalling")
                    };
                    return self.fail(
                        reason,
                        &format!(
                            "Couldn't remove the installed {} before {doing}: {error}",
                            manifest.product_name
                        ),
                        Some(lease_id),
                        None,
                    );
                }
            }
        }

        let exit_code = if let (InstallerKind::Zip, Some(portable)) = (job.kind, &manifest.portable)
        {
            match self.host.install_portable(&job.file_paths[0], portable) {
                Ok(()) => MSI_SUCCESS,
                Err(error) => {
                    return self.fail("portable_install_failed", &error, Some(lease_id), None);
                }
            }
        } else {
            let mut command = build_installer_command(
                job.kind,
                &job.file_paths[0],
                &manifest.silent_args,
                &self.settings.package_dir,
            );
            command.working_dir.clone_from(&job.stage_dir);
            match self.host.run_installer(&command) {
                Ok(code) => code,
                Err(error) => {
                    let reason = if error.contains("timed out") {
                        "installer_timeout"
                    } else {
                        "installer_start_failed"
                    };
                    return self.fail(reason, &error, Some(lease_id), None);
                }
            }
        };

        drop(active);

        // A long install can outlast the lease: take a fresh one for the remaining reports if needed.
        let lease_id = self.renew_lease_if_expired(lease_id, lease.lease_expires_utc)?;

        match exit_code {
            MSI_SUCCESS => {
                self.report(
                    "Verifying",
                    "installer_succeeded",
                    None,
                    Some(lease_id),
                    Some(exit_code),
                    None,
                )?;
                self.finish_verification(job, lease_id)
            }
            MSI_SUCCESS_REBOOT_REQUIRED | MSI_SUCCESS_REBOOT_INITIATED => {
                self.report(
                    "Verifying",
                    "installer_succeeded",
                    None,
                    Some(lease_id),
                    Some(exit_code),
                    None,
                )?;
                self.report(
                    "PendingReboot",
                    "reboot_required",
                    Some("Installed; Windows will finish the update the next time this PC restarts. No restart was forced."),
                    Some(lease_id),
                    Some(exit_code),
                    None,
                )?;
                memory.awaiting_reboot.insert(self.item.target_id);
                Ok(TargetOutcome::PendingReboot)
            }
            MSI_ANOTHER_INSTALL_IN_PROGRESS => self.fail(
                "installer_busy",
                "Another installation was already running on this PC.",
                Some(lease_id),
                Some(exit_code),
            ),
            code => self.fail(
                "installer_failed",
                &format!("The installer exited with code {code}."),
                Some(lease_id),
                Some(code),
            ),
        }
    }

    fn renew_lease_if_expired(
        &self,
        lease_id: Uuid,
        expires: Option<DateTime<Utc>>,
    ) -> Result<Uuid, TransportError> {
        let needs_new = expires.is_some_and(|e| e <= Utc::now() + TimeDelta::minutes(1));
        if !needs_new {
            return Ok(lease_id);
        }
        let renewed = self.transport.acquire_deployment_lease(
            &self.settings.api_base_url,
            self.settings.cert_thumbprint.as_deref(),
            self.item.target_id,
        )?;
        Ok(renewed
            .lease_id
            .filter(|_| renewed.granted)
            .unwrap_or(lease_id))
    }

    /// After an interruption or a reboot: take a fresh lease and report what is actually installed.
    fn verify_with_new_lease(
        &self,
        job: &Job<'_>,
        already_verifying: bool,
    ) -> Result<TargetOutcome, TransportError> {
        let lease = self.transport.acquire_deployment_lease(
            &self.settings.api_base_url,
            self.settings.cert_thumbprint.as_deref(),
            self.item.target_id,
        )?;
        let Some(lease_id) = lease.lease_id.filter(|_| lease.granted) else {
            return Ok(TargetOutcome::Waiting);
        };
        if !already_verifying {
            self.report(
                "Verifying",
                "verifying_after_restart",
                None,
                Some(lease_id),
                None,
                None,
            )?;
        }
        self.finish_verification(job, lease_id)
    }

    fn finish_verification(
        &self,
        job: &Job<'_>,
        lease_id: Uuid,
    ) -> Result<TargetOutcome, TransportError> {
        let manifest = &job.verified.manifest;
        if self.is_uninstall() {
            return self.finish_uninstall_verification(job, lease_id);
        }
        if manifest
            .verification_type
            .eq_ignore_ascii_case("FileVersion")
        {
            let path = Path::new(&manifest.verification_target);
            let found = self.host.file_version(path);
            if !found
                .as_deref()
                .is_some_and(|v| versions_equal(v, &manifest.expected_version))
            {
                return self.fail(
                    "verification_failed",
                    &format!(
                        "Expected {} {} in {}, but found {}.",
                        manifest.product_name,
                        manifest.expected_version,
                        path.display(),
                        found.as_deref().unwrap_or("no version")
                    ),
                    Some(lease_id),
                    None,
                );
            }
        } else if manifest
            .verification_type
            .eq_ignore_ascii_case("SoftwareInventory")
        {
            let found = self.host.installed_versions(&manifest.verification_target);
            if !found
                .iter()
                .any(|v| versions_equal(v, &manifest.expected_version))
            {
                let seen = if found.is_empty() {
                    "nothing matching".to_string()
                } else {
                    found.join(", ")
                };
                return self.fail(
                    "verification_failed",
                    &format!(
                        "Expected {} {} after installing, but found {seen}.",
                        manifest.product_name, manifest.expected_version
                    ),
                    Some(lease_id),
                    None,
                );
            }
        }
        self.report(
            "Verified",
            "install_verified",
            Some(&format!(
                "{} {} is installed.",
                manifest.product_name, manifest.version
            )),
            Some(lease_id),
            None,
            None,
        )?;
        for path in &job.file_paths {
            let _ = std::fs::remove_file(path);
        }
        if let Some(dir) = &job.stage_dir {
            let _ = std::fs::remove_dir(dir);
        }
        Ok(TargetOutcome::Verified)
    }

    /// Confirms an uninstalled tool is gone before reporting Verified.
    fn finish_uninstall_verification(
        &self,
        job: &Job<'_>,
        lease_id: Uuid,
    ) -> Result<TargetOutcome, TransportError> {
        let manifest = &job.verified.manifest;
        let left = if manifest
            .verification_type
            .eq_ignore_ascii_case("FileVersion")
        {
            let path = Path::new(&manifest.verification_target);
            self.host
                .file_version(path)
                .map(|v| format!("{} {v}", path.display()))
        } else {
            let found = self.host.installed_versions(&manifest.verification_target);
            (!found.is_empty()).then(|| found.join(", "))
        };
        if let Some(left) = left {
            return self.fail(
                "uninstall_verification_failed",
                &format!(
                    "{} is still installed after uninstalling ({left}).",
                    manifest.product_name
                ),
                Some(lease_id),
                None,
            );
        }
        self.report(
            "Verified",
            "uninstall_verified",
            Some(&format!("{} was uninstalled.", manifest.product_name)),
            Some(lease_id),
            None,
            None,
        )?;
        Ok(TargetOutcome::Verified)
    }

    fn fail(
        &self,
        reason: &str,
        message: &str,
        lease_id: Option<Uuid>,
        exit_code: Option<i32>,
    ) -> Result<TargetOutcome, TransportError> {
        tracing::warn!(target_id = %self.item.target_id, reason, message, "software install failed");
        self.report("Failed", reason, Some(message), lease_id, exit_code, None)?;
        Ok(TargetOutcome::Failed(reason.to_string()))
    }

    fn report(
        &self,
        state: &str,
        reason: &str,
        message: Option<&str>,
        lease_id: Option<Uuid>,
        exit_code: Option<i32>,
        deferred_until: Option<DateTime<Utc>>,
    ) -> Result<(), TransportError> {
        self.transport.report_deployment_event(
            &self.settings.api_base_url,
            self.settings.cert_thumbprint.as_deref(),
            self.item.target_id,
            &DeploymentEventRequest {
                state: state.to_string(),
                reason_code: reason.to_string(),
                message: message.map(str::to_string),
                lease_id,
                exit_code,
                deferred_until_utc: deferred_until,
            },
        )
    }
}

struct Job<'a> {
    verified: &'a VerifiedReleaseManifest,
    kind: InstallerKind,
    stage_dir: Option<PathBuf>,
    file_paths: Vec<PathBuf>,
}

impl Job<'_> {
    fn files(
        &self,
    ) -> impl Iterator<Item = (&PathBuf, &hive_protocol::signing::VerifiedPackageFile)> {
        self.file_paths.iter().zip(&self.verified.files)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstallerKind {
    Msi,
    Exe,
    /// A portable tool's folder, unpacked rather than run.
    Zip,
}

impl InstallerKind {
    fn from_manifest(manifest: &SignedReleaseManifest) -> Option<Self> {
        match manifest.installer_type.trim().to_ascii_uppercase().as_str() {
            "MSI" => Some(Self::Msi),
            "EXE" => Some(Self::Exe),
            "ZIP" if manifest.portable.is_some() => Some(Self::Zip),
            _ => None,
        }
    }

    fn extension(self) -> &'static str {
        match self {
            Self::Msi => "msi",
            Self::Exe => "exe",
            Self::Zip => "zip",
        }
    }
}

/// Builds the installer command line. MSIs always run silently with restarts suppressed, whatever the manifest
/// says; extra arguments from the signed manifest are passed through only if they are simple tokens.
pub fn build_installer_command(
    kind: InstallerKind,
    package: &Path,
    silent_args: &str,
    log_dir: &Path,
) -> InstallerCommand {
    let extra: Vec<String> = silent_args
        .split_whitespace()
        .filter(|token| is_safe_argument(token))
        .map(str::to_string)
        .collect();
    match kind {
        InstallerKind::Msi => {
            let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
            let mut args = vec![
                "/i".to_string(),
                package.to_string_lossy().into_owned(),
                "/qn".to_string(),
                "/norestart".to_string(),
                "REBOOT=ReallySuppress".to_string(),
                "/l*v".to_string(),
                log_dir
                    .join(format!(
                        "{}.log",
                        package
                            .file_stem()
                            .map(|s| s.to_string_lossy())
                            .unwrap_or_default()
                    ))
                    .to_string_lossy()
                    .into_owned(),
            ];
            const FIXED: [&str; 6] = [
                "/qn",
                "/quiet",
                "/passive",
                "/norestart",
                "/forcerestart",
                "/promptrestart",
            ];
            args.extend(extra.into_iter().filter(|a| {
                !FIXED.iter().any(|f| a.eq_ignore_ascii_case(f))
                    && !a.to_ascii_uppercase().starts_with("REBOOT=")
                    && !a.starts_with("/i")
                    && !a.starts_with("/l")
            }));
            InstallerCommand {
                program: PathBuf::from(system_root)
                    .join("System32")
                    .join("msiexec.exe"),
                args,
                working_dir: None,
            }
        }
        InstallerKind::Exe | InstallerKind::Zip => InstallerCommand {
            program: package.to_path_buf(),
            args: extra,
            working_dir: None,
        },
    }
}

fn is_safe_argument(token: &str) -> bool {
    !token.is_empty()
        && token.len() <= 256
        && token
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || "/-_=.:+,".contains(c))
}

/// Compares versions segment by segment, so `4.7.3` equals `4.7.3.0`; falls back to a case-insensitive match.
pub fn versions_equal(observed: &str, expected: &str) -> bool {
    fn segments(v: &str) -> Option<Vec<u64>> {
        let mut parts: Vec<u64> = v
            .trim()
            .split('.')
            .map(|p| p.parse().ok())
            .collect::<Option<_>>()?;
        while parts.len() > 1 && parts.last() == Some(&0) {
            parts.pop();
        }
        Some(parts)
    }
    match (segments(observed), segments(expected)) {
        (Some(a), Some(b)) => a == b,
        _ => observed.trim().eq_ignore_ascii_case(expected.trim()),
    }
}

fn package_matches(path: &Path, expected_size: u64, expected_sha256: &str) -> bool {
    let Ok(meta) = std::fs::metadata(path) else {
        return false;
    };
    if meta.len() != expected_size {
        return false;
    }
    let Ok(mut file) = std::fs::File::open(path) else {
        return false;
    };
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; 1024 * 1024];
    loop {
        match file.read(&mut buf) {
            Ok(0) => break,
            Ok(n) => hasher.update(&buf[..n]),
            Err(_) => return false,
        }
    }
    hex::encode(hasher.finalize()).eq_ignore_ascii_case(expected_sha256)
}

/// The real machine: Win32 disk/process queries, the installed-programs registry, and `std::process`.
pub struct WindowsInstallHost;

impl InstallHost for WindowsInstallHost {
    fn free_bytes(&self, dir: &Path) -> Option<u64> {
        hive_windows::telemetry::free_disk_bytes(dir)
    }

    fn running_processes(&self, image_names: &[String]) -> Vec<String> {
        image_names
            .iter()
            .filter(|name| {
                !name.trim().is_empty() && hive_windows::telemetry::is_process_running(name.trim())
            })
            .cloned()
            .collect()
    }

    fn run_installer(&self, command: &InstallerCommand) -> Result<i32, String> {
        let mut process = std::process::Command::new(&command.program);
        process.args(&command.args);
        if let Some(dir) = &command.working_dir {
            process.current_dir(dir);
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            process.creation_flags(CREATE_NO_WINDOW);
        }
        let mut child = process
            .spawn()
            .map_err(|e| format!("could not start {}: {e}", command.program.display()))?;
        let started = Instant::now();
        loop {
            match child.try_wait() {
                Ok(Some(status)) => return Ok(status.code().unwrap_or(-1)),
                Ok(None) if started.elapsed() > INSTALLER_TIMEOUT => {
                    let _ = child.kill();
                    let _ = child.wait();
                    return Err(format!(
                        "installer timed out after {} minutes",
                        INSTALLER_TIMEOUT.as_secs() / 60
                    ));
                }
                Ok(None) => std::thread::sleep(Duration::from_secs(1)),
                Err(e) => return Err(format!("waiting for installer: {e}")),
            }
        }
    }

    fn install_portable(&self, archive: &Path, spec: &SignedPortableInstall) -> Result<(), String> {
        crate::portable::install(archive, spec)
    }

    fn remove_portable(&self, spec: &SignedPortableInstall) -> Result<(), String> {
        crate::portable::remove(spec)
    }

    fn file_version(&self, path: &Path) -> Option<String> {
        hive_windows::portable::file_version(path)
    }

    fn remove_installed(
        &self,
        match_pattern: &str,
        product_name: &str,
    ) -> Result<Vec<String>, String> {
        use hive_windows::uninstall;
        if match_pattern.trim().is_empty() {
            return Err("the release has no program name to look for".into());
        }
        let entries = uninstall::installed_entries();
        let targets: Vec<uninstall::UninstallEntry> =
            uninstall::entries_to_remove(&entries, match_pattern, product_name)
                .into_iter()
                .cloned()
                .collect();
        let mut removed = Vec::new();
        for entry in targets {
            // Removing a bundle may already have removed this one.
            let still_there = uninstall::installed_entries().iter().any(|e| {
                e.display_name == entry.display_name && e.display_version == entry.display_version
            });
            if !still_there {
                continue;
            }
            let command = uninstall::silent_uninstall_command(&entry).ok_or_else(|| {
                format!(
                    "{} has no silent uninstall; remove it by hand, then retry",
                    entry.display_name
                )
            })?;
            let code = self.run_installer(&InstallerCommand {
                program: command.program,
                args: command.args,
                working_dir: None,
            })?;
            if !uninstall::uninstall_succeeded(code) {
                return Err(format!(
                    "uninstalling {} failed with exit code {code}",
                    entry.display_name
                ));
            }
            removed.push(entry.display_name);
        }
        // Some uninstallers (NSIS) copy themselves to a temp folder and return at once: give them time to finish.
        let pattern = match_pattern.trim().to_lowercase();
        let deadline = Instant::now() + UNINSTALL_SETTLE;
        loop {
            let left = uninstall::installed_entries()
                .into_iter()
                .find(|e| e.display_name.to_lowercase().contains(&pattern));
            match left {
                None => return Ok(removed),
                Some(left) if Instant::now() >= deadline => {
                    return Err(format!(
                        "{} is still installed after uninstalling",
                        left.display_name
                    ));
                }
                Some(_) => std::thread::sleep(Duration::from_secs(5)),
            }
        }
    }

    fn installed_versions(&self, match_pattern: &str) -> Vec<String> {
        let pattern = match_pattern.trim().to_lowercase();
        if pattern.is_empty() {
            return Vec::new();
        }
        let options = hive_windows::inventory::SoftwareInventoryOptions {
            include_current_user_registry: false,
            portable_apps: Vec::new(),
        };
        hive_windows::inventory::WindowsSoftwareInventoryCollector::new()
            .collect(0, &options)
            .items
            .into_iter()
            .filter(|item| item.display_name.to_lowercase().contains(&pattern))
            .filter_map(|item| item.observed_version_raw)
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine;
    use base64::engine::general_purpose::STANDARD as BASE64;
    use hive_protocol::dto::{
        AgentSyncResponse, DeploymentLeaseResponse, SignedManifestEnvelopeDto, SignedManifestFile,
    };
    use hive_protocol::signing::{RELEASE_MANIFEST_ALGORITHM, compute_key_id};
    use hive_transport::FakeTransport;
    use p256::ecdsa::signature::Signer;
    use p256::ecdsa::{Signature, SigningKey};
    use p256::pkcs8::{EncodePublicKey, LineEnding};
    use std::sync::Mutex;

    const PACKAGE_BYTES: &[u8] = b"pretend this is an MSI";

    struct FakeHost {
        free: Option<u64>,
        running: Mutex<Vec<String>>,
        exit_code: i32,
        versions_after_install: Vec<String>,
        installed: Mutex<bool>,
        commands: Mutex<Vec<InstallerCommand>>,
        portable_installs: Mutex<Vec<(PathBuf, SignedPortableInstall)>>,
        /// (match pattern, product name) of each "remove installed" call.
        removed: Mutex<Vec<(String, String)>>,
        remove_error: Option<String>,
        /// Set once "remove installed" succeeds: nothing is reported as installed afterwards (until reinstalled).
        gone: Mutex<bool>,
    }

    impl FakeHost {
        fn new(exit_code: i32, versions_after_install: &[&str]) -> Self {
            Self {
                free: Some(100 * 1024 * 1024 * 1024),
                running: Mutex::new(Vec::new()),
                exit_code,
                versions_after_install: versions_after_install
                    .iter()
                    .map(|v| v.to_string())
                    .collect(),
                installed: Mutex::new(false),
                commands: Mutex::new(Vec::new()),
                portable_installs: Mutex::new(Vec::new()),
                removed: Mutex::new(Vec::new()),
                remove_error: None,
                gone: Mutex::new(false),
            }
        }
    }

    impl InstallHost for FakeHost {
        fn free_bytes(&self, _dir: &Path) -> Option<u64> {
            self.free
        }
        fn running_processes(&self, image_names: &[String]) -> Vec<String> {
            let running = self.running.lock().unwrap();
            image_names
                .iter()
                .filter(|n| running.contains(n))
                .cloned()
                .collect()
        }
        fn run_installer(&self, command: &InstallerCommand) -> Result<i32, String> {
            self.commands.lock().unwrap().push(command.clone());
            *self.installed.lock().unwrap() = true;
            Ok(self.exit_code)
        }
        fn install_portable(
            &self,
            archive: &Path,
            spec: &SignedPortableInstall,
        ) -> Result<(), String> {
            self.portable_installs
                .lock()
                .unwrap()
                .push((archive.to_path_buf(), spec.clone()));
            *self.installed.lock().unwrap() = true;
            Ok(())
        }
        fn file_version(&self, _path: &Path) -> Option<String> {
            self.installed_versions("").into_iter().next()
        }
        fn remove_installed(
            &self,
            match_pattern: &str,
            product_name: &str,
        ) -> Result<Vec<String>, String> {
            self.removed
                .lock()
                .unwrap()
                .push((match_pattern.to_string(), product_name.to_string()));
            match &self.remove_error {
                Some(error) => Err(error.clone()),
                None => {
                    *self.gone.lock().unwrap() = true;
                    Ok(vec![product_name.to_string()])
                }
            }
        }
        fn remove_portable(&self, spec: &SignedPortableInstall) -> Result<(), String> {
            self.removed
                .lock()
                .unwrap()
                .push((spec.install_dir.clone(), spec.shortcut_name.clone()));
            *self.gone.lock().unwrap() = true;
            Ok(())
        }
        fn installed_versions(&self, _match_pattern: &str) -> Vec<String> {
            if *self.installed.lock().unwrap() {
                self.versions_after_install.clone()
            } else if *self.gone.lock().unwrap() {
                Vec::new()
            } else {
                vec!["4.7.1".into()]
            }
        }
    }

    fn signed_item(
        state: &str,
        package_id: Uuid,
        sha_hex: &str,
        size: i64,
        side_file: Option<SignedManifestFile>,
    ) -> AgentPendingDeploymentDto {
        signed_item_with(state, package_id, sha_hex, size, side_file, |_| {})
    }

    fn signed_item_with(
        state: &str,
        package_id: Uuid,
        sha_hex: &str,
        size: i64,
        side_file: Option<SignedManifestFile>,
        edit: impl FnOnce(&mut SignedReleaseManifest),
    ) -> AgentPendingDeploymentDto {
        let mut seed = [0u8; 32];
        seed[0] = 0x21;
        seed[31] = 7;
        let key = SigningKey::from_slice(&seed).unwrap();
        let pem = key
            .verifying_key()
            .to_public_key_pem(LineEnding::LF)
            .unwrap();
        let now = Utc::now();
        let mut manifest = SignedReleaseManifest {
            release_id: Uuid::new_v4(),
            product_id: Uuid::new_v4(),
            product_name: "FTK Imager".into(),
            version: "4.7.3".into(),
            installer_type: "MSI".into(),
            package_sha256: sha_hex.into(),
            package_size_bytes: size,
            download_relative_url: format!("/api/v1/packages/{package_id}/content"),
            silent_args: "/qn /norestart".into(),
            verification_type: "SoftwareInventory".into(),
            verification_target: "FTK Imager".into(),
            expected_version: "4.7.3".into(),
            protected_processes: vec!["FTK Imager.exe".into()],
            reboot_allowed: false,
            install_profile: "validated-msi-no-restart".into(),
            issued_utc: now - TimeDelta::minutes(5),
            expires_utc: now + TimeDelta::days(30),
            key_id: compute_key_id(&pem),
            package_file_name: side_file.as_ref().map(|_| "Tool Setup.msi".into()),
            additional_files: side_file.map(|file| vec![file]),
            portable: None,
        };
        edit(&mut manifest);
        let canonical = serde_json::to_string(&manifest).unwrap();
        let signature: Signature = key.sign(canonical.as_bytes());
        AgentPendingDeploymentDto {
            target_id: Uuid::new_v4(),
            job_id: Uuid::new_v4(),
            release_id: manifest.release_id,
            policy: "Mandatory".into(),
            state: state.into(),
            envelope: SignedManifestEnvelopeDto {
                manifest: serde_json::Value::Null,
                manifest_canonical_json: canonical,
                signature_base64: BASE64.encode(signature.to_bytes()),
                algorithm: RELEASE_MANIFEST_ALGORITHM.into(),
                public_key_pem: pem,
            },
        }
    }

    fn setup(
        state: &str,
    ) -> (
        tempfile::TempDir,
        InstallSettings,
        FakeTransport,
        AgentPendingDeploymentDto,
    ) {
        let dir = tempfile::tempdir().unwrap();
        let settings = InstallSettings {
            api_base_url: "https://hive.test".into(),
            cert_thumbprint: Some("THUMB".into()),
            package_dir: dir.path().join("packages"),
            pinned_key_id: None,
        };
        let package_id = Uuid::new_v4();
        let sha = hex::encode(Sha256::digest(PACKAGE_BYTES));
        let item = signed_item(state, package_id, &sha, PACKAGE_BYTES.len() as i64, None);
        let transport = FakeTransport::new();
        transport.set_package(package_id, PACKAGE_BYTES.to_vec());
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: vec![item.clone()],
            portable_detections: None,
        });
        (dir, settings, transport, item)
    }

    fn states(transport: &FakeTransport) -> Vec<String> {
        transport
            .recorded_deployment_events()
            .into_iter()
            .map(|(_, e)| e.state)
            .collect()
    }

    #[test]
    fn portable_tool_is_unpacked_into_its_folder_and_verified_by_file_version() {
        let dir = tempfile::tempdir().unwrap();
        let settings = InstallSettings {
            api_base_url: "https://hive.test".into(),
            cert_thumbprint: None,
            package_dir: dir.path().join("packages"),
            pinned_key_id: None,
        };
        let package_id = Uuid::new_v4();
        let sha = hex::encode(Sha256::digest(PACKAGE_BYTES));
        let item = signed_item_with(
            "Pending",
            package_id,
            &sha,
            PACKAGE_BYTES.len() as i64,
            None,
            |m| {
                m.product_name = "X-Ways Forensics".into();
                m.installer_type = "ZIP".into();
                m.silent_args = String::new();
                m.verification_type = "FileVersion".into();
                m.verification_target = r"C:\Program Files\X-Ways Forensics\xwb64.exe".into();
                m.expected_version = "21.3".into();
                m.protected_processes = vec!["xwb64.exe".into(), "xwb.exe".into()];
                m.package_file_name = Some("X-Ways Forensics 21.3.zip".into());
                m.portable = Some(SignedPortableInstall {
                    install_dir: r"C:\Program Files\X-Ways Forensics".into(),
                    launch_exe: "xwb64.exe".into(),
                    shortcut_name: "X-Ways Forensics".into(),
                });
            },
        );
        let transport = FakeTransport::new();
        transport.set_package(package_id, PACKAGE_BYTES.to_vec());
        let rules = vec![hive_protocol::dto::PortableDetectionRuleDto {
            display_name: "X-Ways Forensics".into(),
            exe_names: vec!["xwb64.exe".into()],
            managed_path: None,
        }];
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: vec![item.clone()],
            portable_detections: Some(rules),
        });

        // While X-Ways is open nothing is touched.
        let host = FakeHost::new(0, &["21.3.0.0"]);
        host.running.lock().unwrap().push("xwb.exe".into());
        let mut memory = InstallMemory::default();
        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();
        assert!(matches!(outcomes[0].1, TargetOutcome::Deferred(_)));
        assert!(host.portable_installs.lock().unwrap().is_empty());

        host.running.lock().unwrap().clear();
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut memory,
            Utc::now() + TimeDelta::hours(1),
        )
        .unwrap();
        assert_eq!(outcomes, vec![(item.target_id, TargetOutcome::Verified)]);
        let installs = host.portable_installs.lock().unwrap();
        assert_eq!(installs.len(), 1);
        assert!(
            installs[0]
                .0
                .to_string_lossy()
                .ends_with("X-Ways Forensics 21.3.zip")
        );
        assert_eq!(installs[0].1.launch_exe, "xwb64.exe");
        assert!(
            host.commands.lock().unwrap().is_empty(),
            "no installer is run"
        );
    }

    fn as_rollback(transport: &FakeTransport, item: &mut AgentPendingDeploymentDto) {
        as_policy(transport, item, "Rollback");
    }

    fn as_policy(transport: &FakeTransport, item: &mut AgentPendingDeploymentDto, policy: &str) {
        item.policy = policy.into();
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: vec![item.clone()],
            portable_detections: None,
        });
    }

    #[test]
    fn uninstall_downloads_nothing_removes_the_tool_and_confirms_it_is_gone() {
        let (_dir, settings, transport, mut item) = setup("Pending");
        as_policy(&transport, &mut item, "Uninstall");
        let host = FakeHost::new(0, &["4.7.3.0"]);
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert_eq!(outcomes, vec![(item.target_id, TargetOutcome::Verified)]);
        assert_eq!(host.removed.lock().unwrap().len(), 1);
        assert!(
            host.commands.lock().unwrap().is_empty(),
            "no installer is run"
        );
        assert_eq!(
            transport.recorded_package_downloads(),
            0,
            "nothing is downloaded for an uninstall"
        );
    }

    #[test]
    fn uninstall_fails_when_the_tool_cannot_be_removed() {
        let (_dir, settings, transport, mut item) = setup("Pending");
        as_policy(&transport, &mut item, "Uninstall");
        let mut host = FakeHost::new(0, &["4.7.3.0"]);
        host.remove_error = Some("Some Tool has no silent uninstall".into());
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert!(
            matches!(&outcomes[0].1, TargetOutcome::Failed(reason) if reason == "uninstall_failed")
        );
    }

    #[test]
    fn reinstall_removes_the_installed_copy_then_installs_and_verifies() {
        let (_dir, settings, transport, mut item) = setup("Pending");
        as_policy(&transport, &mut item, "Reinstall");
        let host = FakeHost::new(0, &["4.7.3.0"]);
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert_eq!(outcomes, vec![(item.target_id, TargetOutcome::Verified)]);
        assert_eq!(host.removed.lock().unwrap().len(), 1);
        assert_eq!(host.commands.lock().unwrap().len(), 1);
    }

    #[test]
    fn rollback_removes_the_newer_version_first_then_installs_and_verifies_the_older_one() {
        let (_dir, settings, transport, mut item) = setup("Pending");
        as_rollback(&transport, &mut item);
        let host = FakeHost::new(0, &["4.7.3.0"]);
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert_eq!(outcomes, vec![(item.target_id, TargetOutcome::Verified)]);
        let manifest: serde_json::Value =
            serde_json::from_str(&item.envelope.manifest_canonical_json).unwrap();
        let field = |name: &str| manifest[name].as_str().unwrap().to_string();
        assert_eq!(
            *host.removed.lock().unwrap(),
            [(field("verificationTarget"), field("productName"))]
        );
        assert_eq!(
            host.commands.lock().unwrap().len(),
            1,
            "the older installer ran once"
        );
    }

    #[test]
    fn rollback_stops_before_installing_when_the_newer_version_cannot_be_removed() {
        let (_dir, settings, transport, mut item) = setup("Pending");
        as_rollback(&transport, &mut item);
        let mut host = FakeHost::new(0, &["4.7.3.0"]);
        host.remove_error =
            Some("Tool has no silent uninstall; remove it by hand, then retry".into());
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert!(
            matches!(&outcomes[0].1, TargetOutcome::Failed(reason) if reason == "rollback_uninstall_failed")
        );
        assert!(
            host.commands.lock().unwrap().is_empty(),
            "the older installer never ran"
        );
        let events = transport.recorded_deployment_events();
        let (_, last) = events.last().unwrap();
        assert_eq!(last.state, "Failed");
        assert!(
            last.message
                .as_deref()
                .unwrap_or_default()
                .contains("no silent uninstall")
        );
    }

    #[test]
    fn pending_install_downloads_verifies_installs_quietly_and_reports_verified() {
        let (_dir, settings, transport, item) = setup("Pending");
        let host = FakeHost::new(0, &["4.7.3.0"]);
        let mut memory = InstallMemory::default();

        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, Utc::now()).unwrap();

        assert_eq!(outcomes, vec![(item.target_id, TargetOutcome::Verified)]);
        assert_eq!(
            states(&transport),
            [
                "Downloading",
                "Staged",
                "Installing",
                "Verifying",
                "Verified"
            ]
        );
        let events = transport.recorded_deployment_events();
        let lease = events[2].1.lease_id.expect("Installing carries the lease");
        assert!(events[2..].iter().all(|(_, e)| e.lease_id == Some(lease)));
        assert!(events[..2].iter().all(|(_, e)| e.lease_id.is_none()));

        let command = host.commands.lock().unwrap()[0].clone();
        assert!(command.program.ends_with("msiexec.exe"));
        for required in ["/i", "/qn", "/norestart", "REBOOT=ReallySuppress"] {
            assert!(
                command.args.iter().any(|a| a == required),
                "missing {required}: {:?}",
                command.args
            );
        }
        assert_eq!(command.args.iter().filter(|a| *a == "/qn").count(), 1);
        // The package is removed once verified.
        assert!(
            std::fs::read_dir(&settings.package_dir)
                .unwrap()
                .all(|e| { !e.unwrap().path().extension().is_some_and(|x| x == "msi") })
        );
    }

    #[test]
    fn stages_verified_side_files_beside_the_installer_and_rejects_corruption() {
        let (_dir, settings, transport, _) = setup("Pending");
        let installer_id = Uuid::new_v4();
        let side_id = Uuid::new_v4();
        let side_content = b"signed cabinet";
        let item = signed_item(
            "Pending",
            installer_id,
            &hex::encode(Sha256::digest(PACKAGE_BYTES)),
            PACKAGE_BYTES.len() as i64,
            Some(SignedManifestFile {
                file_name: "Tool Data.cab".into(),
                package_sha256: hex::encode(Sha256::digest(side_content)),
                package_size_bytes: side_content.len() as i64,
                download_relative_url: format!("/api/v1/packages/{side_id}/content"),
            }),
        );
        transport.set_package(installer_id, PACKAGE_BYTES.to_vec());
        transport.set_package(side_id, b"wrong cabinet!".to_vec());
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: vec![item.clone()],
            portable_detections: None,
        });
        let host = FakeHost::new(0, &["4.7.3"]);
        let mut memory = InstallMemory::default();
        let now = Utc::now();

        let outcomes = run_install_cycle(&settings, &transport, &host, &mut memory, now).unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Failed("package_hash_mismatch".into())
        );
        assert!(host.commands.lock().unwrap().is_empty());

        transport.set_package(side_id, side_content.to_vec());
        host.running.lock().unwrap().push("FTK Imager.exe".into());
        let outcomes = run_install_cycle(&settings, &transport, &host, &mut memory, now).unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Deferred("protected_workload_active".into())
        );
        let stage_dir = std::fs::read_dir(&settings.package_dir)
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        assert_eq!(
            std::fs::read(stage_dir.join("Tool Setup.msi")).unwrap(),
            PACKAGE_BYTES
        );
        assert_eq!(
            std::fs::read(stage_dir.join("Tool Data.cab")).unwrap(),
            side_content
        );

        host.running.lock().unwrap().clear();
        let outcomes =
            run_install_cycle(&settings, &transport, &host, &mut memory, now + BUSY_RETRY).unwrap();
        assert_eq!(outcomes[0].1, TargetOutcome::Verified);
        let commands = host.commands.lock().unwrap();
        assert_eq!(
            commands[0].working_dir.as_deref(),
            Some(stage_dir.as_path())
        );
        assert!(
            commands[0]
                .args
                .iter()
                .any(|arg| arg.ends_with("Tool Setup.msi"))
        );
        assert!(!stage_dir.exists());
    }

    #[test]
    fn waits_while_a_protected_tool_is_open_then_installs_later() {
        let (_dir, settings, transport, item) = setup("Staged");
        let host = FakeHost::new(0, &["4.7.3"]);
        host.running.lock().unwrap().push("FTK Imager.exe".into());
        let mut memory = InstallMemory::default();
        let now = Utc::now();

        let outcomes = run_install_cycle(&settings, &transport, &host, &mut memory, now).unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Deferred("protected_workload_active".into())
        );
        assert_eq!(states(&transport), ["Deferred"]);
        assert!(transport.recorded_lease_requests().is_empty());
        assert!(host.commands.lock().unwrap().is_empty());

        // Too soon: nothing happens.
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: now,
            pending_deployments: vec![AgentPendingDeploymentDto {
                state: "Deferred".into(),
                ..item.clone()
            }],
            portable_detections: None,
        });
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut memory,
            now + TimeDelta::minutes(5),
        )
        .unwrap();
        assert_eq!(outcomes[0].1, TargetOutcome::Waiting);

        // Tool closed and the wait is over.
        host.running.lock().unwrap().clear();
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut memory,
            now + TimeDelta::minutes(20),
        )
        .unwrap();
        assert_eq!(outcomes[0].1, TargetOutcome::Verified);
        assert_eq!(
            states(&transport),
            ["Deferred", "Staged", "Installing", "Verifying", "Verified"]
        );
    }

    #[test]
    fn lease_refusal_defers_and_reboot_required_ends_in_pending_reboot_without_restarting() {
        let (_dir, settings, transport, _item) = setup("Staged");
        transport.push_lease_response(DeploymentLeaseResponse {
            granted: false,
            target_id: Uuid::nil(),
            lease_id: None,
            lease_expires_utc: None,
            reason_code: "protection_state_unknown".into(),
            message: Some("stale heartbeat".into()),
        });
        let host = FakeHost::new(3010, &["4.7.3"]);
        let mut memory = InstallMemory::default();
        let now = Utc::now();

        let outcomes = run_install_cycle(&settings, &transport, &host, &mut memory, now).unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Deferred("protection_state_unknown".into())
        );

        let mut memory = InstallMemory::default();
        let outcomes = run_install_cycle(&settings, &transport, &host, &mut memory, now).unwrap();
        assert_eq!(outcomes[0].1, TargetOutcome::PendingReboot);
        assert_eq!(
            states(&transport),
            ["Deferred", "Installing", "Verifying", "PendingReboot"]
        );
        assert_eq!(
            transport
                .recorded_deployment_events()
                .last()
                .unwrap()
                .1
                .exit_code,
            Some(3010)
        );
    }

    #[test]
    fn failures_are_reported_with_reasons() {
        // Installer error code.
        let (_dir, settings, transport, _item) = setup("Staged");
        let host = FakeHost::new(1603, &[]);
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut InstallMemory::default(),
            Utc::now(),
        )
        .unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Failed("installer_failed".into())
        );
        let last = transport
            .recorded_deployment_events()
            .last()
            .unwrap()
            .1
            .clone();
        assert_eq!(
            (last.state.as_str(), last.exit_code),
            ("Failed", Some(1603))
        );

        // Installer "succeeded" but the old version is still there.
        let (_dir, settings, transport, _item) = setup("Staged");
        let host = FakeHost::new(0, &["4.7.1"]);
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut InstallMemory::default(),
            Utc::now(),
        )
        .unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Failed("verification_failed".into())
        );

        // Server serves bytes that don't match the signed hash: never run.
        let (_dir, settings, transport, item) = setup("Pending");
        let package_id = hive_protocol::signing::parse_package_content_url(
            &serde_json::from_str::<SignedReleaseManifest>(&item.envelope.manifest_canonical_json)
                .unwrap()
                .download_relative_url,
        )
        .unwrap();
        transport.set_package(package_id, b"pretend this is an MSJ".to_vec());
        let host = FakeHost::new(0, &["4.7.3"]);
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut InstallMemory::default(),
            Utc::now(),
        )
        .unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Failed("package_hash_mismatch".into())
        );
        assert!(host.commands.lock().unwrap().is_empty());

        // Tampered manifest.
        let (_dir, settings, transport, mut item) = setup("Pending");
        item.envelope.manifest_canonical_json = item
            .envelope
            .manifest_canonical_json
            .replace("4.7.3", "4.7.9");
        transport.set_deployment_sync(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: vec![item],
            portable_detections: None,
        });
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut InstallMemory::default(),
            Utc::now(),
        )
        .unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Failed("manifest_invalid_signature".into())
        );
        assert_eq!(transport.recorded_package_downloads(), 0);
    }

    #[test]
    fn not_enough_disk_space_defers_without_downloading() {
        let (_dir, settings, transport, _item) = setup("Downloading");
        let mut host = FakeHost::new(0, &["4.7.3"]);
        host.free = Some(1024 * 1024 * 1024);
        let outcomes = run_install_cycle(
            &settings,
            &transport,
            &host,
            &mut InstallMemory::default(),
            Utc::now(),
        )
        .unwrap();
        assert_eq!(
            outcomes[0].1,
            TargetOutcome::Deferred("insufficient_disk_space".into())
        );
        assert_eq!(states(&transport), ["Deferred"]);
        assert_eq!(transport.recorded_package_downloads(), 0);
    }

    #[test]
    fn after_a_restart_interrupted_and_reboot_pending_installs_are_verified() {
        for state in ["Installing", "PendingReboot", "Unknown"] {
            let (_dir, settings, transport, _item) = setup(state);
            let host = FakeHost::new(0, &["4.7.3"]);
            *host.installed.lock().unwrap() = true;
            let outcomes = run_install_cycle(
                &settings,
                &transport,
                &host,
                &mut InstallMemory::default(),
                Utc::now(),
            )
            .unwrap();
            assert_eq!(outcomes[0].1, TargetOutcome::Verified, "{state}");
            let expected: &[&str] = if state == "Installing" {
                &["Unknown", "Verifying", "Verified"]
            } else {
                &["Verifying", "Verified"]
            };
            assert_eq!(states(&transport), expected, "{state}");
            assert!(
                host.commands.lock().unwrap().is_empty(),
                "{state}: must not reinstall"
            );
        }
    }

    #[test]
    fn msi_command_ignores_unsafe_or_conflicting_arguments() {
        let cmd = build_installer_command(
            InstallerKind::Msi,
            Path::new(r"C:\ProgramData\CordonHive\packages\ab.msi"),
            "/quiet /forcerestart REBOOT=Force ALLUSERS=1 \"&calc\" /qn",
            Path::new(r"C:\ProgramData\CordonHive\packages"),
        );
        assert!(cmd.args.contains(&"ALLUSERS=1".to_string()));
        assert!(!cmd.args.iter().any(|a| a == "/forcerestart"
            || a == "/quiet"
            || a == "REBOOT=Force"
            || a.contains("calc")));
        assert_eq!(cmd.args.iter().filter(|a| a.as_str() == "/qn").count(), 1);
    }

    #[test]
    fn version_comparison_ignores_trailing_zero_segments() {
        assert!(versions_equal("4.7.3.0", "4.7.3"));
        assert!(versions_equal("21.2", "21.2.0.0"));
        assert!(!versions_equal("4.7.1", "4.7.3"));
        assert!(versions_equal("2024 R1", "2024 r1"));
    }
}
