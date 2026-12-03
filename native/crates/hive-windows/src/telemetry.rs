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
/// logical drive capacity APIs, `CreateToolhelp32Snapshot` and PDH performance counters (GPU engine
/// utilisation, physical disk idle time).
/// Never uses WMI, never reads command lines or window titles, and never scans files/directories.
pub struct WindowsTelemetryCollector {
    cpu_state: Mutex<CpuBaseline>,
    process_state: Mutex<ProcessCpuBaseline>,
    perf: std::sync::Arc<Mutex<PerfState>>,
}

/// PDH counters open asynchronously (opening the GPU engine wildcard takes ~300 ms) and are sampled at most
/// every 500 ms: rates computed over a few milliseconds are noise.
#[derive(Default)]
struct PerfState {
    counters: Option<pdh::PerfCounters>,
    last_collect: Option<Instant>,
    last_values: (Option<f64>, Option<f64>),
}

const MIN_PERF_SAMPLE_INTERVAL: std::time::Duration = std::time::Duration::from_millis(500);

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
            perf: Self::open_perf_counters_in_background(),
        }
    }

    fn open_perf_counters_in_background() -> std::sync::Arc<Mutex<PerfState>> {
        let state = std::sync::Arc::new(Mutex::new(PerfState::default()));
        let target = std::sync::Arc::clone(&state);
        let _ = std::thread::Builder::new()
            .name("hive-pdh-open".into())
            .spawn(move || {
                if let Some(counters) = pdh::PerfCounters::open()
                    && let Ok(mut guard) = target.lock()
                {
                    guard.counters = Some(counters);
                    // The open call primed the rate counters: the next sample is the first real one.
                    guard.last_collect = Some(Instant::now());
                }
            });
        state
    }

    /// (GPU %, disk active %) from PDH. Rate counters need two collections, so the first call returns None.
    fn sample_perf_counters(&self) -> (Option<f64>, Option<f64>) {
        // Never block sampling on the background open.
        let Ok(mut guard) = self.perf.try_lock() else {
            return (None, None);
        };
        let state = &mut *guard;
        let Some(counters) = state.counters.as_mut() else {
            return (None, None);
        };
        let now = Instant::now();
        if state
            .last_collect
            .is_some_and(|t| now.duration_since(t) < MIN_PERF_SAMPLE_INTERVAL)
        {
            return state.last_values;
        }
        state.last_collect = Some(now);
        state.last_values = counters.sample();
        state.last_values
    }

    pub fn sample_system_metrics(&self, boot_id: Uuid, sequence: i64) -> MetricSampleDto {
        let now_utc = Utc::now();
        let cpu_percent = self.sample_cpu_percent();
        let (memory_used_percent, memory_used_bytes, memory_total_bytes) = sample_memory_status();
        let (gpu_percent, disk_active_percent) = self.sample_perf_counters();

        MetricSampleDto {
            boot_id,
            sample_sequence: sequence,
            sampled_at_utc: now_utc,
            cpu_percent,
            memory_used_percent,
            memory_used_bytes,
            memory_total_bytes,
            gpu_percent,
            disk_active_percent,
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

/// True when any process with this image name (e.g. `Hive.App.exe`, case-insensitive) is running.
#[cfg(windows)]
pub fn is_process_running(image_name: &str) -> bool {
    use std::mem::size_of;
    use windows_sys::Win32::Foundation::INVALID_HANDLE_VALUE;
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };

    // SAFETY: Takes a read-only process snapshot with no memory allocations passed in.
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        // Cannot tell: report "running" so callers err on the side of not disturbing users.
        return true;
    }
    let _snap_guard = OwnedHandle(snap);

    // SAFETY: PROCESSENTRY32W is a plain Win32 C struct and `dwSize` is set immediately.
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
    // SAFETY: `entry.dwSize` matches `PROCESSENTRY32W`.
    let mut more = unsafe { Process32FirstW(snap, &mut entry) } != 0;
    while more {
        let len = entry
            .szExeFile
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(entry.szExeFile.len());
        if String::from_utf16_lossy(&entry.szExeFile[..len]).eq_ignore_ascii_case(image_name) {
            return true;
        }
        // SAFETY: Same snapshot handle and sized entry.
        more = unsafe { Process32NextW(snap, &mut entry) } != 0;
    }
    false
}

#[cfg(not(windows))]
pub fn is_process_running(_image_name: &str) -> bool {
    false
}

/// Bytes free to this process on the volume holding `path` (which must exist), or None if it can't be read.
#[cfg(windows)]
pub fn free_disk_bytes(path: &std::path::Path) -> Option<u64> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;

    let wide: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let mut available: u64 = 0;
    // SAFETY: NUL-terminated path; only the first out-parameter is requested.
    let ok = unsafe {
        GetDiskFreeSpaceExW(
            wide.as_ptr(),
            &mut available,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    (ok != 0).then_some(available)
}

#[cfg(not(windows))]
pub fn free_disk_bytes(_path: &std::path::Path) -> Option<u64> {
    None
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

/// GPU utilisation is reported the way Task Manager does: per-engine utilisation summed over all processes,
/// then the busiest engine. Instance names look like `pid_1234_luid_0x0_0xD1A4_phys_0_eng_0_engtype_3D`.
pub fn busiest_gpu_engine_percent<'a>(
    instances: impl IntoIterator<Item = (&'a str, f64)>,
) -> Option<f64> {
    let mut per_engine: HashMap<&str, f64> = HashMap::new();
    let mut any = false;
    for (name, value) in instances {
        any = true;
        let key = name.find("luid_").map_or(name, |i| &name[i..]);
        *per_engine.entry(key).or_default() += value.max(0.0);
    }
    if !any {
        return None;
    }
    clamp_percent(Some(per_engine.values().copied().fold(0.0, f64::max)))
}

#[cfg(windows)]
mod pdh {
    use std::ptr;

    use windows_sys::Win32::System::Performance::{
        PDH_FMT_COUNTERVALUE, PDH_FMT_COUNTERVALUE_ITEM_W, PDH_FMT_DOUBLE, PdhAddEnglishCounterW,
        PdhCloseQuery, PdhCollectQueryData, PdhGetFormattedCounterArrayW,
        PdhGetFormattedCounterValue, PdhOpenQueryW,
    };

    use crate::sanitizer::clamp_percent;

    const PDH_FMT_NOCAP100: u32 = 0x0000_8000;
    const PDH_MORE_DATA: u32 = 0x8000_07D2;
    const PDH_CSTATUS_VALID_DATA: u32 = 0;
    const PDH_CSTATUS_NEW_DATA: u32 = 1;

    pub(super) struct PerfCounters {
        query: isize,
        disk_idle: Option<isize>,
        gpu_engines: Option<isize>,
    }

    impl PerfCounters {
        pub(super) fn open() -> Option<Self> {
            let mut query: isize = 0;
            // SAFETY: Out-param query handle; closed in Drop.
            if unsafe { PdhOpenQueryW(ptr::null(), 0, &mut query) } != 0 {
                return None;
            }
            let add = |path: &str| -> Option<isize> {
                let w: Vec<u16> = path.encode_utf16().chain([0]).collect();
                let mut counter: isize = 0;
                // SAFETY: Valid query handle and NUL-terminated English counter path.
                (unsafe { PdhAddEnglishCounterW(query, w.as_ptr(), 0, &mut counter) } == 0)
                    .then_some(counter)
            };
            let perf = Self {
                query,
                disk_idle: add(r"\PhysicalDisk(_Total)\% Idle Time"),
                gpu_engines: add(r"\GPU Engine(*)\Utilization Percentage"),
            };
            // Prime the rate counters.
            // SAFETY: Valid query handle.
            unsafe { PdhCollectQueryData(query) };
            Some(perf)
        }

        pub(super) fn sample(&mut self) -> (Option<f64>, Option<f64>) {
            // SAFETY: Valid query handle.
            if unsafe { PdhCollectQueryData(self.query) } != 0 {
                return (None, None);
            }
            let disk = self
                .disk_idle
                .and_then(single_value)
                .and_then(|idle| clamp_percent(Some(100.0 - idle.clamp(0.0, 100.0))));
            let gpu = self.gpu_engines.and_then(|c| {
                let items = array_values(c)?;
                super::busiest_gpu_engine_percent(items.iter().map(|(n, v)| (n.as_str(), *v)))
            });
            (gpu, disk)
        }
    }

    impl Drop for PerfCounters {
        fn drop(&mut self) {
            // SAFETY: Query opened in `open`.
            unsafe { PdhCloseQuery(self.query) };
        }
    }

    fn single_value(counter: isize) -> Option<f64> {
        // SAFETY: Plain C struct output.
        let mut value: PDH_FMT_COUNTERVALUE = unsafe { std::mem::zeroed() };
        // SAFETY: Valid counter handle; output struct sized by type.
        let rc = unsafe {
            PdhGetFormattedCounterValue(
                counter,
                PDH_FMT_DOUBLE | PDH_FMT_NOCAP100,
                ptr::null_mut(),
                &mut value,
            )
        };
        if rc != 0 || !matches!(value.CStatus, PDH_CSTATUS_VALID_DATA | PDH_CSTATUS_NEW_DATA) {
            return None;
        }
        // SAFETY: PDH_FMT_DOUBLE selects the doubleValue union member.
        Some(unsafe { value.Anonymous.doubleValue })
    }

    fn array_values(counter: isize) -> Option<Vec<(String, f64)>> {
        let fmt = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
        let mut size: u32 = 0;
        let mut count: u32 = 0;
        // SAFETY: Size probe with null buffer.
        let rc = unsafe {
            PdhGetFormattedCounterArrayW(counter, fmt, &mut size, &mut count, ptr::null_mut())
        };
        if rc != PDH_MORE_DATA || size == 0 {
            return if count == 0 && rc == 0 {
                Some(Vec::new())
            } else {
                None
            };
        }
        // u64-aligned backing store: items (pointers + union) followed by the instance-name strings.
        let mut buf = vec![0u64; (size as usize).div_ceil(8)];
        let items = buf.as_mut_ptr().cast::<PDH_FMT_COUNTERVALUE_ITEM_W>();
        // SAFETY: Buffer of at least `size` bytes.
        if unsafe { PdhGetFormattedCounterArrayW(counter, fmt, &mut size, &mut count, items) } != 0
        {
            return None;
        }
        let mut out = Vec::with_capacity(count as usize);
        for i in 0..count as usize {
            // SAFETY: PDH wrote `count` items into `buf`, which stays alive for this loop.
            let item = unsafe { &*items.add(i) };
            if !matches!(
                item.FmtValue.CStatus,
                PDH_CSTATUS_VALID_DATA | PDH_CSTATUS_NEW_DATA
            ) {
                continue;
            }
            let mut len = 0usize;
            // SAFETY: szName is a NUL-terminated wide string inside `buf`.
            let name = unsafe {
                while *item.szName.add(len) != 0 && len < 512 {
                    len += 1;
                }
                String::from_utf16_lossy(std::slice::from_raw_parts(item.szName, len))
            };
            // SAFETY: PDH_FMT_DOUBLE selects the doubleValue union member.
            out.push((name, unsafe { item.FmtValue.Anonymous.doubleValue }));
        }
        Some(out)
    }
}

#[cfg(not(windows))]
mod pdh {
    pub(super) struct PerfCounters;
    impl PerfCounters {
        pub(super) fn open() -> Option<Self> {
            None
        }
        pub(super) fn sample(&mut self) -> (Option<f64>, Option<f64>) {
            (None, None)
        }
    }
}

#[cfg(test)]
mod gpu_engine_tests {
    use super::busiest_gpu_engine_percent;

    #[test]
    fn sums_processes_per_engine_and_reports_the_busiest_engine() {
        let samples = [
            ("pid_10_luid_0x0_0xD1A4_phys_0_eng_0_engtype_3D", 30.0),
            ("pid_20_luid_0x0_0xD1A4_phys_0_eng_0_engtype_3D", 25.0),
            (
                "pid_10_luid_0x0_0xD1A4_phys_0_eng_3_engtype_VideoDecode",
                40.0,
            ),
            ("pid_30_luid_0x0_0xD1A4_phys_0_eng_5_engtype_Copy", 90.0),
            ("pid_31_luid_0x0_0xD1A4_phys_0_eng_5_engtype_Copy", 40.0),
        ];
        assert_eq!(busiest_gpu_engine_percent(samples), Some(100.0));
        assert_eq!(
            busiest_gpu_engine_percent(samples[..3].iter().copied()),
            Some(55.0)
        );
        assert_eq!(busiest_gpu_engine_percent(std::iter::empty()), None);
    }
}
