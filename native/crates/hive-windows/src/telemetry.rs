use std::collections::HashMap;
use std::sync::Mutex;
use std::time::Instant;

use chrono::{DateTime, Duration, TimeZone, Utc};
use hive_protocol::dto::{MetricSampleDto, ProcessEntryDto, ProcessSnapshotDto, VolumeSnapshotDto};
use uuid::Uuid;

use crate::sanitizer::{
    DEFAULT_MAX_PROCESSES, clamp_percent, sanitize_image_name, sanitize_volume_id,
};

#[derive(Default)]
struct CpuBaseline {
    has_baseline: bool,
    prev_idle: u64,
    prev_kernel: u64,
    prev_user: u64,
}

#[derive(Default)]
struct ProcessCpuBaseline {
    prev_sample_at: Option<Instant>,
    prev_cpu_ticks: HashMap<(i32, Option<DateTime<Utc>>), u64>,
}

/// Safe Win32 telemetry collector using `GetSystemTimes`, `GlobalMemoryStatusEx`,
/// logical drive capacity APIs, and `CreateToolhelp32Snapshot`.
/// Never uses WMI, never reads command lines or window titles, and never scans files/directories.
pub struct WindowsTelemetryCollector {
    cpu_state: Mutex<CpuBaseline>,
    process_state: Mutex<ProcessCpuBaseline>,
}

impl Default for WindowsTelemetryCollector {
    fn default() -> Self {
        Self::new()
    }
}

impl WindowsTelemetryCollector {
    pub fn new() -> Self {
        Self {
            cpu_state: Mutex::new(CpuBaseline::default()),
            process_state: Mutex::new(ProcessCpuBaseline::default()),
        }
    }

    pub fn sample_system_metrics(&self, boot_id: Uuid, sequence: i64) -> MetricSampleDto {
        let now_utc = Utc::now();
        let cpu_percent = self.sample_cpu_percent();
        let (memory_used_percent, memory_used_bytes, memory_total_bytes) = sample_memory_status();

        MetricSampleDto {
            boot_id,
            sample_sequence: sequence,
            sampled_at_utc: now_utc,
            cpu_percent,
            memory_used_percent,
            memory_used_bytes,
            memory_total_bytes,
            gpu_percent: None,
            disk_active_percent: None,
        }
    }

    fn sample_cpu_percent(&self) -> Option<f64> {
        let (idle, kernel, user) = query_system_times()?;
        let mut guard = self.cpu_state.lock().expect("cpu mutex poisoned");

        if !guard.has_baseline {
            guard.prev_idle = idle;
            guard.prev_kernel = kernel;
            guard.prev_user = user;
            guard.has_baseline = true;
            return None;
        }

        let delta_idle = idle.saturating_sub(guard.prev_idle);
        let delta_kernel = kernel.saturating_sub(guard.prev_kernel);
        let delta_user = user.saturating_sub(guard.prev_user);

        guard.prev_idle = idle;
        guard.prev_kernel = kernel;
        guard.prev_user = user;

        let total = delta_kernel + delta_user;
        if total == 0 {
            return None;
        }

        // On Windows, GetSystemTimes kernel time includes idle time.
        let busy = total.saturating_sub(delta_idle);
        clamp_percent(Some((busy as f64 * 100.0) / total as f64))
    }

    pub fn capture_volumes(&self) -> Vec<VolumeSnapshotDto> {
        capture_volumes_win32(Utc::now())
    }

    pub fn capture_process_snapshot(&self, max_processes: usize) -> ProcessSnapshotDto {
        let cap = max_processes.clamp(1, 500);
        let now_utc = Utc::now();
        let now_mono = Instant::now();
        let raw_entries = enumerate_processes_win32();
        let logical_cores = std::thread::available_parallelism()
            .map(|n| n.get().max(1))
            .unwrap_or(1);

        let mut next_cpu_map = HashMap::with_capacity(raw_entries.len());
        let mut entries = Vec::with_capacity(raw_entries.len());

        {
            let mut guard = self.process_state.lock().expect("process mutex poisoned");
            let elapsed_ms = guard
                .prev_sample_at
                .map(|prev| now_mono.duration_since(prev).as_secs_f64() * 1000.0)
                .unwrap_or(0.0);

            for item in raw_entries {
                let key = (item.pid, item.start_time_utc);
                let mut cpu_percent = None;

                if let Some(cpu_ticks) = item.total_cpu_ticks {
                    next_cpu_map.insert(key, cpu_ticks);
                    if elapsed_ms > 0.0
                        && let Some(&prev_ticks) = guard.prev_cpu_ticks.get(&key)
                        && cpu_ticks >= prev_ticks
                    {
                        // 100ns FILETIME ticks -> milliseconds (/ 10_000)
                        let delta_cpu_ms = (cpu_ticks - prev_ticks) as f64 / 10_000.0;
                        let pct = (delta_cpu_ms / (elapsed_ms * logical_cores as f64)) * 100.0;
                        cpu_percent = clamp_percent(Some(pct));
                    }
                }

                entries.push(ProcessEntryDto {
                    image_name: item.image_name,
                    pid: item.pid,
                    start_time_utc: item.start_time_utc,
                    cpu_percent,
                    working_set_bytes: item.working_set_bytes,
                });
            }

            guard.prev_cpu_ticks = next_cpu_map;
            guard.prev_sample_at = Some(now_mono);
        }

        entries.sort_by(|a, b| {
            b.working_set_bytes
                .cmp(&a.working_set_bytes)
                .then_with(|| a.pid.cmp(&b.pid))
        });
        entries.truncate(cap);

        ProcessSnapshotDto {
            snapshot_id: Uuid::new_v4(),
            sampled_at_utc: now_utc,
            processes: entries,
        }
    }

    pub fn capture_default_process_snapshot(&self) -> ProcessSnapshotDto {
        self.capture_process_snapshot(DEFAULT_MAX_PROCESSES)
    }
}

struct RawProcessEntry {
    image_name: String,
    pid: i32,
    start_time_utc: Option<DateTime<Utc>>,
    total_cpu_ticks: Option<u64>,
    working_set_bytes: i64,
}

#[cfg(windows)]
fn filetime_to_u64(ft: windows_sys::Win32::Foundation::FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

#[cfg(windows)]
fn filetime_to_datetime_utc(ft: windows_sys::Win32::Foundation::FILETIME) -> Option<DateTime<Utc>> {
    const UNIX_EPOCH_IN_FILETIME_TICKS: u64 = 116_444_736_000_000_000;
    let ticks = filetime_to_u64(ft);
    if ticks < UNIX_EPOCH_IN_FILETIME_TICKS {
        return None;
    }
    let rel_ticks = (ticks - UNIX_EPOCH_IN_FILETIME_TICKS) as i64;
    let secs = rel_ticks / 10_000_000;
    let rem_nanos = (rel_ticks % 10_000_000) * 100;
    Utc.timestamp_opt(0, 0)
        .single()
        .map(|epoch| epoch + Duration::seconds(secs) + Duration::nanoseconds(rem_nanos))
}

#[cfg(windows)]
fn query_system_times() -> Option<(u64, u64, u64)> {
    use windows_sys::Win32::Foundation::FILETIME;
    use windows_sys::Win32::System::Threading::GetSystemTimes;

    // SAFETY: FILETIME is a plain C struct of two u32 fields.
    let mut idle: FILETIME = unsafe { std::mem::zeroed() };
    let mut kernel: FILETIME = unsafe { std::mem::zeroed() };
    let mut user: FILETIME = unsafe { std::mem::zeroed() };
    // SAFETY: Stack pointers are valid and properly aligned FILETIME structs.
    let ok = unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) };
    if ok == 0 {
        return None;
    }
    Some((
        filetime_to_u64(idle),
        filetime_to_u64(kernel),
        filetime_to_u64(user),
    ))
}

#[cfg(not(windows))]
fn query_system_times() -> Option<(u64, u64, u64)> {
    None
}

#[cfg(windows)]
fn sample_memory_status() -> (Option<f64>, Option<i64>, Option<i64>) {
    use std::mem::size_of;
    use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};

    // SAFETY: MEMORYSTATUSEX is a plain Win32 C struct and `dwLength` is set immediately.
    let mut status: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
    status.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
    // SAFETY: `status.dwLength` is initialized to the exact struct size.
    let ok = unsafe { GlobalMemoryStatusEx(&mut status) };
    if ok == 0 || status.ullTotalPhys == 0 {
        return (None, None, None);
    }

    let total_u = status.ullTotalPhys;
    let used_u = total_u.saturating_sub(status.ullAvailPhys);
    let total_bytes = total_u.min(i64::MAX as u64) as i64;
    let used_bytes = used_u.min(total_bytes as u64) as i64;
    let used_percent = clamp_percent(Some((used_u as f64 * 100.0) / total_u as f64));
    (used_percent, Some(used_bytes), Some(total_bytes))
}

#[cfg(not(windows))]
fn sample_memory_status() -> (Option<f64>, Option<i64>, Option<i64>) {
    (None, None, None)
}

#[cfg(windows)]
fn capture_volumes_win32(now_utc: DateTime<Utc>) -> Vec<VolumeSnapshotDto> {
    use windows_sys::Win32::Storage::FileSystem::{
        GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDrives,
    };

    const DRIVE_REMOVABLE: u32 = 2;
    const DRIVE_FIXED: u32 = 3;

    // SAFETY: GetLogicalDrives returns a bitmask of currently available drive letters.
    let mask = unsafe { GetLogicalDrives() };
    let mut volumes = Vec::new();

    for idx in 0..26u8 {
        if (mask & (1u32 << idx)) == 0 {
            continue;
        }
        let letter = (b'A' + idx) as char;
        let root_utf16: [u16; 4] = [letter as u16, ':' as u16, '\\' as u16, 0];

        // SAFETY: root_utf16 is a NUL-terminated UTF-16 path.
        let dtype = unsafe { GetDriveTypeW(root_utf16.as_ptr()) };
        let drive_type_label = match dtype {
            DRIVE_FIXED => "Fixed",
            DRIVE_REMOVABLE => "Removable",
            _ => continue,
        };

        let mut free_avail: u64 = 0;
        let mut total_bytes_u: u64 = 0;
        let mut total_free_u: u64 = 0;
        // SAFETY: Stack pointers are valid; drives that aren't ready return 0 cleanly.
        let ok = unsafe {
            GetDiskFreeSpaceExW(
                root_utf16.as_ptr(),
                &mut free_avail,
                &mut total_bytes_u,
                &mut total_free_u,
            )
        };
        if ok == 0 {
            continue;
        }

        let total_bytes = total_bytes_u.min(i64::MAX as u64) as i64;
        let free_bytes = free_avail.min(total_bytes as u64) as i64;

        volumes.push(VolumeSnapshotDto {
            volume_id: sanitize_volume_id(&format!("{letter}:\\")),
            drive_type: drive_type_label.to_string(),
            total_bytes,
            free_bytes,
            observed_at_utc: now_utc,
        });
    }

    volumes
}

#[cfg(not(windows))]
fn capture_volumes_win32(_now_utc: DateTime<Utc>) -> Vec<VolumeSnapshotDto> {
    Vec::new()
}

#[cfg(windows)]
struct OwnedHandle(windows_sys::Win32::Foundation::HANDLE);

#[cfg(windows)]
impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != windows_sys::Win32::Foundation::INVALID_HANDLE_VALUE {
            // SAFETY: Handle was opened via Win32 and is valid until Drop.
            unsafe { windows_sys::Win32::Foundation::CloseHandle(self.0) };
        }
    }
}

#[cfg(windows)]
fn enumerate_processes_win32() -> Vec<RawProcessEntry> {
    use std::mem::size_of;
    use windows_sys::Win32::Foundation::{FILETIME, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::ProcessStatus::{
        K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
    };
    use windows_sys::Win32::System::Threading::{
        GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    // SAFETY: Takes a read-only process snapshot with no memory allocations passed in.
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Vec::new();
    }
    let _snap_guard = OwnedHandle(snap);

    // SAFETY: PROCESSENTRY32W is a plain Win32 C struct and `dwSize` is set immediately.
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;

    // SAFETY: `entry.dwSize` matches `PROCESSENTRY32W`.
    if unsafe { Process32FirstW(snap, &mut entry) } == 0 {
        return Vec::new();
    }

    let mut results = Vec::new();
    loop {
        let pid = entry.th32ProcessID;
        if pid != 0 {
            let exe_len = entry
                .szExeFile
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(entry.szExeFile.len());
            let raw_name = String::from_utf16_lossy(&entry.szExeFile[..exe_len]);
            let image_name = sanitize_image_name(&raw_name);

            // SAFETY: Least-privilege PROCESS_QUERY_LIMITED_INFORMATION handle wrapped in OwnedHandle.
            let proc_handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
            if !proc_handle.is_null() {
                let _proc_guard = OwnedHandle(proc_handle);

                // SAFETY: PROCESS_MEMORY_COUNTERS is a plain Win32 C struct and `cb` is set immediately.
                let mut mem: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
                mem.cb = size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
                // SAFETY: Valid handle + sized PROCESS_MEMORY_COUNTERS buffer.
                let mem_ok = unsafe {
                    K32GetProcessMemoryInfo(
                        proc_handle,
                        &mut mem,
                        size_of::<PROCESS_MEMORY_COUNTERS>() as u32,
                    )
                };

                if mem_ok != 0 {
                    let working_set_bytes = (mem.WorkingSetSize as u64).min(i64::MAX as u64) as i64;
                    // SAFETY: FILETIME is a plain C struct of two u32 fields.
                    let mut creation: FILETIME = unsafe { std::mem::zeroed() };
                    let mut exit: FILETIME = unsafe { std::mem::zeroed() };
                    let mut kernel: FILETIME = unsafe { std::mem::zeroed() };
                    let mut user: FILETIME = unsafe { std::mem::zeroed() };

                    // SAFETY: Valid process handle + valid stack FILETIME pointers.
                    let times_ok = unsafe {
                        GetProcessTimes(
                            proc_handle,
                            &mut creation,
                            &mut exit,
                            &mut kernel,
                            &mut user,
                        )
                    };

                    let (start_time_utc, total_cpu_ticks) = if times_ok != 0 {
                        (
                            filetime_to_datetime_utc(creation),
                            Some(filetime_to_u64(kernel) + filetime_to_u64(user)),
                        )
                    } else {
                        (None, None)
                    };

                    results.push(RawProcessEntry {
                        image_name,
                        pid: pid as i32,
                        start_time_utc,
                        total_cpu_ticks,
                        working_set_bytes,
                    });
                }
            }
        }

        // SAFETY: Iterate next snapshot entry while `snap` handle is held.
        if unsafe { Process32NextW(snap, &mut entry) } == 0 {
            break;
        }
    }

    results
}

#[cfg(not(windows))]
fn enumerate_processes_win32() -> Vec<RawProcessEntry> {
    Vec::new()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn system_metrics_preserve_first_sample_none_and_compute_second_sample_and_memory() {
        let collector = WindowsTelemetryCollector::new();
        let boot_id = Uuid::new_v4();

        let s1 = collector.sample_system_metrics(boot_id, 1);
        assert_eq!(s1.cpu_percent, None);
        assert_eq!(s1.gpu_percent, None);
        assert_eq!(s1.disk_active_percent, None);
        assert!(s1.memory_total_bytes.unwrap_or(0) > 0);
        assert!(s1.memory_used_percent.is_some());

        std::thread::sleep(std::time::Duration::from_millis(60));
        let s2 = collector.sample_system_metrics(boot_id, 2);
        assert!(s2.cpu_percent.is_some());
        let cpu = s2.cpu_percent.unwrap();
        assert!((0.0..=100.0).contains(&cpu));
    }

    #[test]
    fn volumes_and_processes_return_valid_sanitized_bounds() {
        let collector = WindowsTelemetryCollector::new();
        let vols = collector.capture_volumes();
        assert!(!vols.is_empty());
        for v in &vols {
            assert!(v.total_bytes >= 0);
            assert!(v.free_bytes >= 0 && v.free_bytes <= v.total_bytes);
            assert!(v.drive_type == "Fixed" || v.drive_type == "Removable");
        }

        let snap1 = collector.capture_process_snapshot(10);
        assert!(!snap1.processes.is_empty());
        assert!(snap1.processes.len() <= 10);
        for p in &snap1.processes {
            assert!(!p.image_name.is_empty());
            assert!(!p.image_name.contains('\\'));
            assert!(p.working_set_bytes >= 0);
        }

        std::thread::sleep(std::time::Duration::from_millis(50));
        let snap2 = collector.capture_process_snapshot(50);
        assert!(snap2.processes.len() <= 50);
    }
}
