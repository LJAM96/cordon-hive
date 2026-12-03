//! Read-only hardware inventory (Processor, Graphics, Memory, Disks, Network, System Board).
//!
//! Uses the registry, SMBIOS (`GetSystemFirmwareTable`), TBS and storage property queries only: no WMI, no
//! MSI product-class queries, and never reads from any disk. Storage properties are queried on zero-access volume handles
//! (no media I/O), fixed volumes only, and volumes on external buses (USB, 1394, SD/MMC: write-blocked evidence
//! media in a forensic lab) are skipped entirely. Thermal/SMART sensors are left unset.

use chrono::Utc;
use hive_protocol::dto::{
    CpuHardwareDto, GpuHardwareDto, HardwareObservationRequest, ManagedDiskDto, MemoryHardwareDto,
    NetworkAdapterDto, SystemBoardHardwareDto,
};
use uuid::Uuid;

pub const SENSOR_NOT_QUERIED_SAFELY: &str = "sensor_not_queried_safely";

#[derive(Debug, Default)]
pub struct WindowsHardwareCollector;

impl WindowsHardwareCollector {
    pub fn new() -> Self {
        Self
    }

    pub fn collect(&self, boot_id: Uuid, sequence: i64) -> HardwareObservationRequest {
        #[cfg(windows)]
        {
            win32::collect(boot_id, sequence)
        }
        #[cfg(not(windows))]
        {
            HardwareObservationRequest {
                boot_id,
                sequence,
                observed_at_utc: Utc::now(),
                cpu: None,
                gpus: Vec::new(),
                memory: None,
                managed_disks: Vec::new(),
                network_adapters: Vec::new(),
                system_board: None,
                displays: Vec::new(),
                source: "WindowsNativeReadOnly".into(),
                confidence: "Unknown".into(),
            }
        }
    }
}

// ---------------------------------------------------------------------------------------------------------
// SMBIOS parsing (platform independent, unit tested)
// ---------------------------------------------------------------------------------------------------------

#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct SmbiosSummary {
    pub system_manufacturer: Option<String>,
    pub system_product: Option<String>,
    pub system_serial: Option<String>,
    pub board_manufacturer: Option<String>,
    pub board_product: Option<String>,
    pub board_serial: Option<String>,
    pub memory_slots: i32,
    pub memory_populated_slots: i32,
    pub memory_speed_mts: Option<i32>,
}

/// Parses the `RSMB` firmware table (`RawSMBIOSData`: 8-byte header followed by the structure table).
pub fn parse_raw_smbios(raw: &[u8]) -> SmbiosSummary {
    let mut summary = SmbiosSummary::default();
    if raw.len() < 8 {
        return summary;
    }
    let declared = u32::from_le_bytes([raw[4], raw[5], raw[6], raw[7]]) as usize;
    let table = &raw[8..raw.len().min(8 + declared)];

    let mut pos = 0usize;
    while pos + 4 <= table.len() {
        let kind = table[pos];
        let len = table[pos + 1] as usize;
        if len < 4 || pos + len > table.len() {
            break;
        }
        let formatted = &table[pos..pos + len];

        // String set: NUL-terminated strings ending with an extra NUL.
        let mut strings: Vec<String> = Vec::new();
        let mut cursor = pos + len;
        loop {
            let Some(rel_end) = table[cursor..].iter().position(|&b| b == 0) else {
                cursor = table.len();
                break;
            };
            if rel_end == 0 {
                cursor += 1;
                if strings.is_empty() {
                    // Empty string set is terminated by a double NUL.
                    cursor += usize::from(table.get(cursor) == Some(&0));
                }
                break;
            }
            strings.push(String::from_utf8_lossy(&table[cursor..cursor + rel_end]).into_owned());
            cursor += rel_end + 1;
        }
        let string_at = |offset: usize| -> Option<String> {
            let idx = *formatted.get(offset)? as usize;
            clean_smbios_string(strings.get(idx.checked_sub(1)?)?)
        };
        let word_at = |offset: usize| -> Option<u16> {
            Some(u16::from_le_bytes([
                *formatted.get(offset)?,
                *formatted.get(offset + 1)?,
            ]))
        };

        match kind {
            1 => {
                summary.system_manufacturer = string_at(0x04);
                summary.system_product = string_at(0x05);
                summary.system_serial = string_at(0x07);
            }
            2 => {
                summary.board_manufacturer = string_at(0x04);
                summary.board_product = string_at(0x05);
                summary.board_serial = string_at(0x07);
            }
            17 => {
                summary.memory_slots += 1;
                let size = word_at(0x0C).unwrap_or(0);
                if size != 0 && size != 0xFFFF {
                    summary.memory_populated_slots += 1;
                    let configured = word_at(0x20).filter(|s| *s != 0 && *s != 0xFFFF);
                    let rated = word_at(0x15).filter(|s| *s != 0 && *s != 0xFFFF);
                    if let Some(speed) = configured.or(rated) {
                        let speed = i32::from(speed);
                        summary.memory_speed_mts =
                            Some(summary.memory_speed_mts.map_or(speed, |s| s.max(speed)));
                    }
                }
            }
            127 => break,
            _ => {}
        }
        pos = cursor;
    }
    summary
}

/// Drops OEM placeholder values ("To Be Filled By O.E.M.", "Default string", all-zero/blank serials).
fn clean_smbios_string(value: &str) -> Option<String> {
    let trimmed = value.trim();
    let lower = trimmed.to_ascii_lowercase();
    let placeholder = trimmed.is_empty()
        || lower.contains("to be filled")
        || lower == "default string"
        || lower == "system serial number"
        || lower == "system product name"
        || lower == "system manufacturer"
        || lower == "system version"
        || lower.contains("o.e.m.")
        || lower == "not specified"
        || lower == "none"
        || lower == "n/a"
        || trimmed.chars().all(|c| c == '0' || c == ' ' || c == '-');
    (!placeholder).then(|| trimmed.to_string())
}

/// Storage bus types for external media (STORAGE_BUS_TYPE): 1394, USB, SD, MMC.
pub fn is_external_bus(bus_type: u32) -> bool {
    matches!(bus_type, 0x4 | 0x7 | 0xC | 0xD)
}

pub fn bus_type_label(bus_type: u32) -> &'static str {
    match bus_type {
        0x1 => "SCSI",
        0x3 => "ATA",
        0x8 => "RAID",
        0xA => "SAS",
        0xB => "SATA",
        0x11 => "NVMe",
        0xE => "Virtual",
        0xF => "Virtual",
        0x10 => "Storage Spaces",
        _ => "Disk",
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct StorageDescriptor {
    pub vendor: Option<String>,
    pub product: Option<String>,
    pub revision: Option<String>,
    pub serial: Option<String>,
    pub bus_type: u32,
    pub removable: bool,
}

/// Parses a STORAGE_DEVICE_DESCRIPTOR.
pub fn parse_storage_device_descriptor(buf: &[u8]) -> Option<StorageDescriptor> {
    let u32_at =
        |o: usize| -> Option<u32> { Some(u32::from_le_bytes(buf.get(o..o + 4)?.try_into().ok()?)) };
    let size = (u32_at(4)? as usize).min(buf.len());
    if size < 32 {
        return None;
    }
    let removable = buf.get(10).copied().unwrap_or(0) != 0;
    let ascii_at = |offset_field: usize| -> Option<String> {
        let off = u32_at(offset_field)? as usize;
        if off == 0 || off >= size {
            return None;
        }
        let end = buf[off..size]
            .iter()
            .position(|&b| b == 0)
            .map_or(size, |p| off + p);
        let s = String::from_utf8_lossy(&buf[off..end]).trim().to_string();
        clean_smbios_string(&s)
    };
    Some(StorageDescriptor {
        vendor: ascii_at(12),
        product: ascii_at(16),
        revision: ascii_at(20),
        serial: ascii_at(24),
        bus_type: u32_at(28)?,
        removable,
    })
}

#[cfg(windows)]
mod win32 {
    use std::ptr;

    use super::*;
    use crate::inventory::{
        enum_subkeys, open_key_readonly, read_reg_bytes, read_reg_dword, read_reg_string,
    };
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

    pub(super) fn collect(boot_id: Uuid, sequence: i64) -> HardwareObservationRequest {
        let smbios = read_smbios()
            .map(|raw| parse_raw_smbios(&raw))
            .unwrap_or_default();
        let cpu = collect_cpu();
        let memory = collect_memory(&smbios);
        let confidence = if cpu.is_some() && memory.is_some() {
            "Partial"
        } else {
            "Unknown"
        };
        HardwareObservationRequest {
            boot_id,
            sequence,
            observed_at_utc: Utc::now(),
            cpu,
            gpus: collect_gpus(),
            memory,
            managed_disks: collect_fixed_disks(),
            network_adapters: collect_network_adapters(),
            system_board: Some(collect_system_board(&smbios)),
            // Display enumeration from the session-0 service sees no user desktop; left empty deliberately.
            displays: Vec::new(),
            source: "WindowsNativeReadOnly".into(),
            confidence: confidence.into(),
        }
    }

    fn read_smbios() -> Option<Vec<u8>> {
        use windows_sys::Win32::System::SystemInformation::GetSystemFirmwareTable;
        let rsmb = u32::from_be_bytes(*b"RSMB");
        // SAFETY: Size probe with a null buffer.
        let needed = unsafe { GetSystemFirmwareTable(rsmb, 0, ptr::null_mut(), 0) };
        if needed == 0 || needed > 1 << 20 {
            return None;
        }
        let mut buf = vec![0u8; needed as usize];
        // SAFETY: `buf` is `needed` bytes long.
        let got = unsafe { GetSystemFirmwareTable(rsmb, 0, buf.as_mut_ptr().cast(), needed) };
        (got != 0 && got <= needed).then(|| {
            buf.truncate(got as usize);
            buf
        })
    }

    fn collect_cpu() -> Option<CpuHardwareDto> {
        let key = open_key_readonly(
            HKEY_LOCAL_MACHINE,
            r"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        );
        let name = key
            .as_ref()
            .and_then(|k| read_reg_string(k.0, "ProcessorNameString"))
            .unwrap_or_else(|| "Unknown CPU".into());
        let mhz = key
            .as_ref()
            .and_then(|k| read_reg_dword(k.0, "~MHz"))
            .map(f64::from);
        let logical = std::thread::available_parallelism().map_or(1, |n| n.get() as i32);
        Some(CpuHardwareDto {
            name,
            logical_cores: logical,
            physical_cores: physical_core_count().unwrap_or(logical),
            max_clock_mhz: mhz,
            temperature_celsius: None,
            is_throttling: None,
            reason_if_unavailable: Some(SENSOR_NOT_QUERIED_SAFELY.into()),
        })
    }

    fn physical_core_count() -> Option<i32> {
        use windows_sys::Win32::System::SystemInformation::{
            GetLogicalProcessorInformationEx, RelationProcessorCore,
        };
        let mut len: u32 = 0;
        // SAFETY: Size probe.
        unsafe {
            GetLogicalProcessorInformationEx(RelationProcessorCore, ptr::null_mut(), &mut len)
        };
        if len == 0 {
            return None;
        }
        let mut buf = vec![0u8; len as usize];
        // SAFETY: `buf` is `len` bytes; records are parsed by their own Size field below.
        if unsafe {
            GetLogicalProcessorInformationEx(
                RelationProcessorCore,
                buf.as_mut_ptr().cast(),
                &mut len,
            )
        } == 0
        {
            return None;
        }
        let mut count = 0;
        let mut pos = 0usize;
        while pos + 8 <= len as usize {
            let size = u32::from_le_bytes(buf[pos + 4..pos + 8].try_into().ok()?) as usize;
            if size == 0 {
                break;
            }
            count += 1;
            pos += size;
        }
        (count > 0).then_some(count)
    }

    fn collect_gpus() -> Vec<GpuHardwareDto> {
        let Some(class) = open_key_readonly(
            HKEY_LOCAL_MACHINE,
            r"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}",
        ) else {
            return Vec::new();
        };
        let mut gpus = Vec::new();
        for sub in enum_subkeys(class.0) {
            if sub.len() != 4 || !sub.chars().all(|c| c.is_ascii_digit()) {
                continue;
            }
            let Some(adapter) = open_key_readonly(
                HKEY_LOCAL_MACHINE,
                &format!(
                    r"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{sub}"
                ),
            ) else {
                continue;
            };
            let Some(name) = read_reg_string(adapter.0, "DriverDesc") else {
                continue;
            };
            // Skip software adapters that are not real graphics hardware.
            if name.contains("Basic Render")
                || name.contains("Remote Display")
                || name.contains("Indirect Display")
            {
                continue;
            }
            let vram = read_reg_bytes(adapter.0, "HardwareInformation.qwMemorySize")
                .or_else(|| read_reg_bytes(adapter.0, "HardwareInformation.MemorySize"))
                .and_then(|b| match b.len() {
                    8 => Some(i64::from_le_bytes(b[..8].try_into().ok()?)),
                    4 => Some(i64::from(u32::from_le_bytes(b[..4].try_into().ok()?))),
                    _ => None,
                })
                .filter(|v| *v > 0);
            gpus.push(GpuHardwareDto {
                name,
                driver_version: read_reg_string(adapter.0, "DriverVersion"),
                dedicated_vram_bytes: vram,
                temperature_celsius: None,
                reason_if_unavailable: Some(SENSOR_NOT_QUERIED_SAFELY.into()),
            });
        }
        gpus
    }

    fn collect_memory(smbios: &SmbiosSummary) -> Option<MemoryHardwareDto> {
        use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
        // SAFETY: Plain C struct; dwLength set before the call.
        let mut status: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
        status.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
        // SAFETY: Valid, sized MEMORYSTATUSEX.
        if unsafe { GlobalMemoryStatusEx(&mut status) } == 0 || status.ullTotalPhys == 0 {
            return None;
        }
        let total = i64::try_from(status.ullTotalPhys).unwrap_or(i64::MAX);
        Some(MemoryHardwareDto {
            total_bytes: total,
            available_bytes: Some(i64::try_from(status.ullAvailPhys).unwrap_or(0).min(total)),
            configured_speed_mhz: smbios.memory_speed_mts,
            slot_count: (smbios.memory_slots > 0).then_some(smbios.memory_slots),
            reason_if_unavailable: None,
        })
    }

    struct Handle(HANDLE);
    impl Drop for Handle {
        fn drop(&mut self) {
            // SAFETY: Valid handle owned by this guard.
            unsafe { CloseHandle(self.0) };
        }
    }

    fn collect_fixed_disks() -> Vec<ManagedDiskDto> {
        use windows_sys::Win32::Storage::FileSystem::{
            GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDrives, GetVolumeInformationW,
        };
        const DRIVE_FIXED: u32 = 3;
        let mut disks = Vec::new();
        // SAFETY: No arguments.
        let mask = unsafe { GetLogicalDrives() };
        for i in 0..26u32 {
            if mask & (1 << i) == 0 {
                continue;
            }
            let letter = char::from(b'A' + i as u8);
            let root: Vec<u16> = format!("{letter}:\\").encode_utf16().chain([0]).collect();
            // SAFETY: NUL-terminated root path.
            if unsafe { GetDriveTypeW(root.as_ptr()) } != DRIVE_FIXED {
                continue;
            }
            let descriptor = query_storage_descriptor(letter);
            if let Some(d) = &descriptor
                && (d.removable || is_external_bus(d.bus_type))
            {
                continue;
            }

            let mut total: u64 = 0;
            // SAFETY: Root path + out param; other outputs optional.
            let capacity = (unsafe {
                GetDiskFreeSpaceExW(root.as_ptr(), ptr::null_mut(), &mut total, ptr::null_mut())
            } != 0)
                .then(|| i64::try_from(total).unwrap_or(i64::MAX));
            let mut fs = [0u16; 32];
            // SAFETY: Fixed-size output buffers.
            let fs_name = (unsafe {
                GetVolumeInformationW(
                    root.as_ptr(),
                    ptr::null_mut(),
                    0,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    fs.as_mut_ptr(),
                    fs.len() as u32,
                )
            } != 0)
                .then(|| {
                    String::from_utf16_lossy(&fs[..fs.iter().position(|&c| c == 0).unwrap_or(0)])
                });

            let d = descriptor.unwrap_or_default();
            let (vendor, product, revision, serial) = (d.vendor, d.product, d.revision, d.serial);
            let bus = (d.bus_type != 0).then_some(d.bus_type);
            let mut model = match (vendor, product) {
                (Some(v), Some(p)) if !p.starts_with(&v) => format!("{v} {p}"),
                (_, Some(p)) => p,
                (Some(v), None) => v,
                (None, None) => "Fixed disk".into(),
            };
            let mut detail = Vec::new();
            if let Some(b) = bus {
                detail.push(bus_type_label(b).to_string());
            }
            if let Some(fs) = fs_name.filter(|f| !f.is_empty()) {
                detail.push(fs);
            }
            if !detail.is_empty() {
                model = format!("{model} ({})", detail.join(", "));
            }
            disks.push(ManagedDiskDto {
                disk_key: format!("{letter}:"),
                model,
                firmware_version: revision,
                serial_number: serial,
                capacity_bytes: capacity,
                temperature_celsius: None,
                wear_percent_remaining: None,
                health_status: "Unknown".into(),
                reason_if_unavailable: Some(SENSOR_NOT_QUERIED_SAFELY.into()),
            });
        }
        disks
    }

    /// IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceProperty) on a zero-access volume handle: no media I/O.
    fn query_storage_descriptor(letter: char) -> Option<StorageDescriptor> {
        use windows_sys::Win32::Storage::FileSystem::{
            CreateFileW, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
        };
        use windows_sys::Win32::System::IO::DeviceIoControl;
        const IOCTL_STORAGE_QUERY_PROPERTY: u32 = 0x002D_1400;

        let path: Vec<u16> = format!(r"\\.\{letter}:")
            .encode_utf16()
            .chain([0])
            .collect();
        // SAFETY: NUL-terminated device path; zero desired access (attribute/IOCTL query only).
        let h = unsafe {
            CreateFileW(
                path.as_ptr(),
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                ptr::null(),
                OPEN_EXISTING,
                0,
                ptr::null_mut(),
            )
        };
        if h == INVALID_HANDLE_VALUE || h.is_null() {
            return None;
        }
        let _guard = Handle(h);
        // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0) }.
        let query = [0u8; 12];
        let mut out = vec![0u8; 1024];
        let mut returned: u32 = 0;
        // SAFETY: Valid handle and buffers sized as passed.
        let ok = unsafe {
            DeviceIoControl(
                h,
                IOCTL_STORAGE_QUERY_PROPERTY,
                query.as_ptr().cast(),
                query.len() as u32,
                out.as_mut_ptr().cast(),
                out.len() as u32,
                &mut returned,
                ptr::null_mut(),
            )
        };
        if ok == 0 {
            return None;
        }
        out.truncate(returned as usize);
        parse_storage_device_descriptor(&out)
    }

    fn collect_network_adapters() -> Vec<NetworkAdapterDto> {
        use windows_sys::Win32::NetworkManagement::IpHelper::{
            GAA_FLAG_SKIP_ANYCAST, GAA_FLAG_SKIP_DNS_SERVER, GAA_FLAG_SKIP_MULTICAST,
            GetAdaptersAddresses, IP_ADAPTER_ADDRESSES_LH,
        };
        const AF_UNSPEC: u32 = 0;
        const IF_TYPE_SOFTWARE_LOOPBACK: u32 = 24;
        const IF_TYPE_TUNNEL: u32 = 131;
        let flags = GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER;

        let mut size: u32 = 16 * 1024;
        let mut buf: Vec<u64> = Vec::new();
        for _ in 0..3 {
            buf = vec![0u64; (size as usize).div_ceil(8)];
            // SAFETY: Buffer of `size` bytes (u64-aligned for the adapter structs).
            let rc = unsafe {
                GetAdaptersAddresses(
                    AF_UNSPEC,
                    flags,
                    ptr::null(),
                    buf.as_mut_ptr().cast(),
                    &mut size,
                )
            };
            if rc == 0 {
                break;
            }
            if rc != 111 {
                // Anything but ERROR_BUFFER_OVERFLOW.
                return Vec::new();
            }
        }

        let mut adapters = Vec::new();
        let mut cur = buf.as_ptr().cast::<IP_ADAPTER_ADDRESSES_LH>();
        while !cur.is_null() {
            // SAFETY: Linked list produced by GetAdaptersAddresses inside `buf`, which outlives this loop.
            let a = unsafe { &*cur };
            cur = a.Next;
            if a.IfType == IF_TYPE_SOFTWARE_LOOPBACK || a.IfType == IF_TYPE_TUNNEL {
                continue;
            }
            let description = wide_ptr_to_string(a.Description).unwrap_or_default();
            if description.is_empty() {
                continue;
            }
            let mac_len = (a.PhysicalAddressLength as usize).min(a.PhysicalAddress.len());
            let mac = (mac_len > 0).then(|| {
                a.PhysicalAddress[..mac_len]
                    .iter()
                    .map(|b| format!("{b:02X}"))
                    .collect::<Vec<_>>()
                    .join(":")
            });
            // SAFETY: AdapterName is a NUL-terminated ANSI GUID string owned by `buf`.
            let key =
                unsafe { ansi_ptr_to_string(a.AdapterName) }.unwrap_or_else(|| description.clone());
            adapters.push(NetworkAdapterDto {
                adapter_key: key,
                description,
                mac_address: mac,
                link_speed_bits_per_sec: i64::try_from(a.TransmitLinkSpeed)
                    .ok()
                    .filter(|s| *s > 0 && *s != i64::MAX),
                is_up: a.OperStatus == 1,
            });
        }
        adapters
    }

    fn wide_ptr_to_string(p: *const u16) -> Option<String> {
        if p.is_null() {
            return None;
        }
        let mut len = 0usize;
        // SAFETY: NUL-terminated UTF-16 string from GetAdaptersAddresses.
        unsafe {
            while *p.add(len) != 0 && len < 512 {
                len += 1;
            }
            Some(
                String::from_utf16_lossy(std::slice::from_raw_parts(p, len))
                    .trim()
                    .to_string(),
            )
        }
    }

    unsafe fn ansi_ptr_to_string(p: *const u8) -> Option<String> {
        if p.is_null() {
            return None;
        }
        // SAFETY: Caller guarantees a NUL-terminated string.
        let s = unsafe { std::ffi::CStr::from_ptr(p.cast()) };
        Some(s.to_string_lossy().into_owned())
    }

    fn collect_system_board(smbios: &SmbiosSummary) -> SystemBoardHardwareDto {
        let bios = open_key_readonly(HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\BIOS");
        let reg = |name: &str| {
            bios.as_ref()
                .and_then(|k| read_reg_string(k.0, name))
                .and_then(|s| clean_smbios_string(&s))
        };

        let manufacturer = reg("SystemManufacturer")
            .or_else(|| smbios.system_manufacturer.clone())
            .or_else(|| reg("BaseBoardManufacturer"))
            .or_else(|| smbios.board_manufacturer.clone());
        let model = reg("SystemProductName")
            .or_else(|| smbios.system_product.clone())
            .or_else(|| reg("BaseBoardProduct"))
            .or_else(|| smbios.board_product.clone());
        let bios_version = match (reg("BIOSVersion"), reg("BIOSReleaseDate")) {
            (Some(v), Some(d)) => Some(format!("{v} ({d})")),
            (v, _) => v,
        };

        let secure_boot = open_key_readonly(
            HKEY_LOCAL_MACHINE,
            r"SYSTEM\CurrentControlSet\Control\SecureBoot\State",
        )
        .and_then(|k| read_reg_dword(k.0, "UEFISecureBootEnabled"))
        .map(|v| v == 1);

        let (tpm_present, tpm_ready) = tpm_state();
        SystemBoardHardwareDto {
            manufacturer,
            model,
            serial_number: smbios
                .system_serial
                .clone()
                .or_else(|| smbios.board_serial.clone()),
            bios_version,
            tpm_present,
            tpm_ready,
            secure_boot_enabled: secure_boot,
        }
    }

    /// TBS device info: present when TBS reports a TPM; "ready" means a TPM 2.0 the OS can use.
    fn tpm_state() -> (Option<bool>, Option<bool>) {
        use windows_sys::Win32::System::TpmBaseServices::{TPM_DEVICE_INFO, Tbsi_GetDeviceInfo};
        const TBS_SUCCESS: u32 = 0;
        const TBS_E_TPM_NOT_FOUND: u32 = 0x8028_400F;
        // SAFETY: Plain C struct sized by the call.
        let mut info: TPM_DEVICE_INFO = unsafe { std::mem::zeroed() };
        // SAFETY: Valid out struct of the stated size.
        let rc = unsafe {
            Tbsi_GetDeviceInfo(
                std::mem::size_of::<TPM_DEVICE_INFO>() as u32,
                (&mut info as *mut TPM_DEVICE_INFO).cast(),
            )
        };
        match rc {
            TBS_SUCCESS => (Some(true), Some(info.tpmVersion == 2)),
            TBS_E_TPM_NOT_FOUND => (Some(false), Some(false)),
            _ => (None, None),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn structure(kind: u8, formatted_tail: &[u8], strings: &[&str]) -> Vec<u8> {
        let mut s = vec![kind, (4 + formatted_tail.len()) as u8, 0, 0];
        s.extend_from_slice(formatted_tail);
        if strings.is_empty() {
            s.extend_from_slice(&[0, 0]);
        } else {
            for st in strings {
                s.extend_from_slice(st.as_bytes());
                s.push(0);
            }
            s.push(0);
        }
        s
    }

    fn raw(table: &[u8]) -> Vec<u8> {
        let mut r = vec![0, 3, 4, 0];
        r.extend_from_slice(&(table.len() as u32).to_le_bytes());
        r.extend_from_slice(table);
        r
    }

    fn memory_device(size_mb: u16, speed: u16, configured: u16) -> Vec<u8> {
        // Formatted area up to 0x22 bytes; offsets relative to the structure start.
        let mut f = vec![0u8; 0x22 - 4];
        f[0x0C - 4..0x0E - 4].copy_from_slice(&size_mb.to_le_bytes());
        f[0x15 - 4..0x17 - 4].copy_from_slice(&speed.to_le_bytes());
        f[0x20 - 4..0x22 - 4].copy_from_slice(&configured.to_le_bytes());
        structure(17, &f, &[])
    }

    #[test]
    fn parses_system_board_and_memory_slots() {
        let mut table = Vec::new();
        // Type 1: manufacturer=1, product=2, version=0, serial=3.
        table.extend(structure(
            1,
            &[1, 2, 0, 3],
            &["Dell Inc.", "Precision 3660", "ABC1234"],
        ));
        // Type 2 with OEM placeholder serial.
        table.extend(structure(
            2,
            &[1, 2, 0, 3],
            &["Dell Inc.", "0PRJ2K", "To Be Filled By O.E.M."],
        ));
        table.extend(memory_device(16384, 4800, 4400));
        table.extend(memory_device(0, 0, 0));
        table.extend(memory_device(16384, 4800, 4400));
        table.extend(memory_device(0, 0, 0));
        table.extend(structure(127, &[], &[]));

        let s = parse_raw_smbios(&raw(&table));

        assert_eq!(s.system_manufacturer.as_deref(), Some("Dell Inc."));
        assert_eq!(s.system_product.as_deref(), Some("Precision 3660"));
        assert_eq!(s.system_serial.as_deref(), Some("ABC1234"));
        assert_eq!(s.board_product.as_deref(), Some("0PRJ2K"));
        assert_eq!(s.board_serial, None);
        assert_eq!(s.memory_slots, 4);
        assert_eq!(s.memory_populated_slots, 2);
        assert_eq!(s.memory_speed_mts, Some(4400));
    }

    #[test]
    fn truncated_or_empty_tables_do_not_panic() {
        assert_eq!(parse_raw_smbios(&[]), SmbiosSummary::default());
        assert_eq!(
            parse_raw_smbios(&[0, 3, 4, 0, 200, 0, 0, 0, 1, 50]),
            SmbiosSummary::default()
        );
    }

    #[test]
    fn parses_storage_descriptor_and_classifies_external_buses() {
        let mut buf = vec![0u8; 64];
        buf[4..8].copy_from_slice(&64u32.to_le_bytes());
        buf[16..20].copy_from_slice(&40u32.to_le_bytes()); // product offset
        buf[24..28].copy_from_slice(&52u32.to_le_bytes()); // serial offset
        buf[28..32].copy_from_slice(&0x11u32.to_le_bytes()); // NVMe
        buf[40..50].copy_from_slice(b"Samsung 98");
        buf[52..58].copy_from_slice(b"S1234X");

        let d = parse_storage_device_descriptor(&buf).unwrap();
        let (vendor, product, serial, bus, removable) =
            (d.vendor, d.product, d.serial, d.bus_type, d.removable);
        assert_eq!(vendor, None);
        assert_eq!(product.as_deref(), Some("Samsung 98"));
        assert_eq!(serial.as_deref(), Some("S1234X"));
        assert_eq!(bus_type_label(bus), "NVMe");
        assert!(!removable);
        assert!(is_external_bus(0x7));
        assert!(!is_external_bus(0x11));
    }

    #[cfg(windows)]
    #[test]
    fn live_collection_reports_cpu_memory_and_board() {
        let hw = WindowsHardwareCollector::new().collect(Uuid::new_v4(), 1);
        let cpu = hw.cpu.expect("cpu");
        assert!(cpu.logical_cores >= 1 && cpu.physical_cores >= 1);
        assert!(hw.memory.expect("memory").total_bytes > 0);
        assert!(hw.system_board.is_some());
    }
}
