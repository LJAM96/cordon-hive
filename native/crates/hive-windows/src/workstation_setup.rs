//! Lab workstation configuration owned by the agent: Remote Desktop and Wake-on-LAN.
//!
//! Both are applied idempotently by the SYSTEM agent (so they self-heal after a user or update changes them)
//! through one Windows PowerShell run each. Nothing here restarts a network adapter: NIC wake settings are
//! written with `-NoRestart` and take effect at the adapter's next restart (normally the next reboot), so
//! running acquisitions never lose the network.

use std::net::Ipv4Addr;

use base64::Engine;
use hive_protocol::dto::ReportWakeCapabilityRequest;

use crate::wake::is_rfc1918_private_ipv4;

/// A local adapter as seen by the wake-capability selection.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WakeAdapterCandidate {
    pub interface_name: String,
    pub description: String,
    pub mac: [u8; 6],
    pub is_wired_ethernet: bool,
    pub is_up: bool,
    pub ipv4: Ipv4Addr,
    pub prefix_length: u8,
    pub has_gateway: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct PowerSupport {
    pub sleep: bool,
    pub hibernate: bool,
    pub hibernate_file_present: bool,
}

/// Network address and directed broadcast for `ip/prefix` (prefix 8..=30 only, as the server requires).
pub fn ipv4_subnet(ip: Ipv4Addr, prefix: u8) -> Option<(String, Ipv4Addr)> {
    if !(8..=30).contains(&prefix) {
        return None;
    }
    let mask = u32::MAX << (32 - u32::from(prefix));
    let network = Ipv4Addr::from(u32::from(ip) & mask);
    let broadcast = Ipv4Addr::from(u32::from(ip) | !mask);
    Some((format!("{network}/{prefix}"), broadcast))
}

const VIRTUAL_ADAPTER_MARKERS: &[&str] = &[
    "hyper-v",
    "virtual",
    "vmware",
    "virtualbox",
    "tap-",
    "wintun",
    "wireguard",
    "vpn",
    "loopback",
    "bluetooth",
];

fn looks_virtual(description: &str) -> bool {
    let lower = description.to_ascii_lowercase();
    VIRTUAL_ADAPTER_MARKERS.iter().any(|m| lower.contains(m))
}

/// The adapter a magic packet should target: physical, wired, up, on a private IPv4 subnet the server
/// accepts; the one carrying the default gateway wins.
pub fn choose_wake_adapter(candidates: &[WakeAdapterCandidate]) -> Option<&WakeAdapterCandidate> {
    candidates
        .iter()
        .filter(|c| {
            c.is_wired_ethernet
                && c.is_up
                && !looks_virtual(&c.description)
                && c.mac != [0; 6]
                && c.mac[0] & 1 == 0
                && is_rfc1918_private_ipv4(c.ipv4)
                && ipv4_subnet(c.ipv4, c.prefix_length).is_some()
        })
        .max_by_key(|c| c.has_gateway)
}

pub fn build_wake_capability(
    adapter: &WakeAdapterCandidate,
    power: PowerSupport,
) -> Option<ReportWakeCapabilityRequest> {
    let (subnet_cidr, broadcast) = ipv4_subnet(adapter.ipv4, adapter.prefix_length)?;
    let supported = |b: bool| if b { "Supported" } else { "Unsupported" }.to_string();
    Some(ReportWakeCapabilityRequest {
        interface_name: adapter.interface_name.clone(),
        mac_address: adapter
            .mac
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<Vec<_>>()
            .join(":"),
        subnet_cidr,
        broadcast_address: broadcast.to_string(),
        sleep_capability: supported(power.sleep),
        hibernate_capability: match (power.hibernate, power.hibernate_file_present) {
            (true, true) => "Supported".into(),
            (true, false) => "Disabled".into(),
            _ => "Unsupported".into(),
        },
        shutdown_capability: "Supported".into(),
        is_wired_ethernet: adapter.is_wired_ethernet,
    })
}

/// `S-1-<revision>-<authority>(-<sub authority>)*`: the only shape spliced into the Remote Desktop script.
pub fn is_valid_sid(sid: &str) -> bool {
    let Some(rest) = sid.strip_prefix("S-1-") else {
        return false;
    };
    let parts: Vec<&str> = rest.split('-').collect();
    (1..=16).contains(&parts.len())
        && parts
            .iter()
            .all(|p| !p.is_empty() && p.len() <= 10 && p.bytes().all(|b| b.is_ascii_digit()))
}

/// Firewall remote-address list: comma-separated IPv4 addresses/CIDRs/ranges or the LocalSubnet keyword.
pub fn parse_remote_addresses(list: &str) -> Option<Vec<String>> {
    let entries: Vec<String> = list
        .split(',')
        .map(|e| e.trim().to_string())
        .filter(|e| !e.is_empty())
        .collect();
    let valid = !entries.is_empty()
        && entries.iter().all(|e| {
            e.eq_ignore_ascii_case("LocalSubnet")
                || (e.len() <= 40 && e.bytes().all(|b| b.is_ascii_digit() || b"./-".contains(&b)))
        });
    valid.then_some(entries)
}

fn ps_quote_list(items: &[String]) -> String {
    // Inputs are validated to digits, '.', '/', '-', letters of "LocalSubnet" or "S-1-..." first.
    items
        .iter()
        .map(|i| format!("'{}'", i.replace('\'', "''")))
        .collect::<Vec<_>>()
        .join(",")
}

/// Enables Remote Desktop with NLA, scopes inbound 3389 to `addresses` on Domain/Private networks, and
/// adds `sids` to the local Remote Desktop Users group (S-1-5-32-555; works on any Windows language), and removes
/// `revoke` accounts (no longer listed by the lab package) from it. A SID in both lists is kept.
pub fn remote_desktop_script(sids: &[String], revoke: &[String], addresses: &[String]) -> String {
    let ps_list = |items: &[String]| {
        if items.is_empty() {
            "@()".to_string()
        } else {
            format!("@({})", ps_quote_list(items))
        }
    };
    let sid_list = ps_list(sids);
    let revoke: Vec<String> = revoke
        .iter()
        .filter(|r| !sids.iter().any(|s| s.eq_ignore_ascii_case(r)))
        .cloned()
        .collect();
    let revoke_list = ps_list(&revoke);
    format!(
        r#"$ErrorActionPreference = 'Stop'
$changes = New-Object System.Collections.Generic.List[string]
$ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
if ((Get-ItemProperty $ts -Name fDenyTSConnections -ErrorAction SilentlyContinue).fDenyTSConnections -ne 0) {{
  Set-ItemProperty $ts -Name fDenyTSConnections -Value 0 -Type DWord; $changes.Add('enabled Remote Desktop') }}
# The supported switch (what Settings uses) also notifies Remote Desktop Services; the registry value alone may
# only take effect after a restart.
try {{
  $tss = Get-CimInstance -Namespace root\cimv2\TerminalServices -ClassName Win32_TerminalServiceSetting
  if ($tss.AllowTSConnections -ne 1) {{
    Invoke-CimMethod -InputObject $tss -MethodName SetAllowTSConnections -Arguments @{{ AllowTSConnections = 1; ModifyFirewallException = 0 }} | Out-Null
  }}
}} catch {{ $changes.Add("warning: Win32_TerminalServiceSetting: $($_.Exception.Message)") }}
$tcp = "$ts\WinStations\RDP-Tcp"
if ((Get-ItemProperty $tcp -Name UserAuthentication -ErrorAction SilentlyContinue).UserAuthentication -ne 1) {{
  Set-ItemProperty $tcp -Name UserAuthentication -Value 1 -Type DWord; $changes.Add('required Network Level Authentication') }}
if ((Get-Service TermService).Status -ne 'Running') {{ Start-Service TermService; $changes.Add('started Remote Desktop Services') }}
$addresses = @({addresses})
foreach ($proto in 'TCP', 'UDP') {{
  $name = "CordonHive-RDP-$proto"
  if (-not (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)) {{
    New-NetFirewallRule -Name $name -DisplayName "Cordon Hive Remote Desktop ($proto-In)" -Group 'Cordon Hive' `
      -Direction Inbound -Action Allow -Protocol $proto -LocalPort 3389 -RemoteAddress $addresses `
      -Profile Domain, Private | Out-Null
    $changes.Add("added firewall rule $name")
  }} else {{
    Set-NetFirewallRule -Name $name -Enabled True -Action Allow -RemoteAddress $addresses -Profile Domain, Private
  }}
}}
$group = (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-555').Translate([System.Security.Principal.NTAccount]).Value.Split('\')[-1]
foreach ($sid in {sid_list}) {{
  try {{
    Add-LocalGroupMember -Group $group -Member $sid -ErrorAction Stop
    $changes.Add("added $sid to $group")
  }} catch [Microsoft.PowerShell.Commands.MemberExistsException] {{
  }} catch {{
    $changes.Add("warning: could not add $sid to ${{group}}: $($_.Exception.Message)")
  }}
}}
foreach ($sid in {revoke_list}) {{
  try {{
    Remove-LocalGroupMember -Group $group -Member $sid -ErrorAction Stop
    $changes.Add("removed $sid from $group")
  }} catch [Microsoft.PowerShell.Commands.MemberNotFoundException] {{
  }} catch [Microsoft.PowerShell.Commands.PrincipalNotFoundException] {{
  }} catch {{
    $changes.Add("warning: could not remove $sid from ${{group}}: $($_.Exception.Message)")
  }}
}}
if ($changes.Count -eq 0) {{ 'no changes' }} else {{ $changes -join '; ' }}
"#,
        addresses = ps_quote_list(addresses),
        sid_list = sid_list,
        revoke_list = revoke_list,
    )
}

/// Arms every physical, connected wired adapter for magic-packet wake (power management, the standard
/// `*WakeOnMagicPacket` keyword and the common vendor shutdown-wake keywords, all with -NoRestart), lets the
/// device wake the computer, and disables Fast Startup (wake from a full shutdown fails while it is on).
pub fn wake_on_lan_script() -> String {
    r#"$ErrorActionPreference = 'Stop'
$changes = New-Object System.Collections.Generic.List[string]
$armed = @(& "$env:SystemRoot\System32\powercfg.exe" /devicequery wake_armed 2>$null)
foreach ($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.MediaType -eq '802.3' -and $_.Status -eq 'Up' })) {
  try {
    $pm = Get-NetAdapterPowerManagement -Name $a.Name -ErrorAction SilentlyContinue
    if ($pm -and "$($pm.WakeOnMagicPacket)" -eq 'Disabled') {
      Set-NetAdapterPowerManagement -Name $a.Name -WakeOnMagicPacket Enabled -NoRestart
      $changes.Add("$($a.Name): enabled wake on magic packet")
    }
    foreach ($kw in '*WakeOnMagicPacket', 'S5WakeOnLan', 'EnablePME', 'WakeFromPowerOff') {
      $p = Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword $kw -ErrorAction SilentlyContinue
      if ($p -and "$($p.RegistryValue)" -ne '1' -and @($p.ValidRegistryValues) -contains '1') {
        Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword $kw -RegistryValue 1 -NoRestart
        $changes.Add("$($a.Name): set $kw")
      }
    }
    if ($armed -notcontains $a.InterfaceDescription) {
      & "$env:SystemRoot\System32\powercfg.exe" /deviceenablewake "$($a.InterfaceDescription)" 2>$null | Out-Null
      if ($LASTEXITCODE -eq 0) { $changes.Add("$($a.Name): allowed to wake the computer") }
    }
  } catch {
    $changes.Add("warning: $($a.Name): $($_.Exception.Message)")
  }
}
$pw = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power'
if ((Get-ItemProperty $pw -Name HiberbootEnabled -ErrorAction SilentlyContinue).HiberbootEnabled -ne 0) {
  Set-ItemProperty $pw -Name HiberbootEnabled -Value 0 -Type DWord; $changes.Add('disabled Fast Startup') }
if ($changes.Count -eq 0) { 'no changes' } else { $changes -join '; ' }
"#
    .to_string()
}

fn encode_powershell(script: &str) -> String {
    let utf16: Vec<u8> = script.encode_utf16().flat_map(u16::to_le_bytes).collect();
    base64::engine::general_purpose::STANDARD.encode(utf16)
}

/// Runs `script` in Windows PowerShell (-EncodedCommand: no quoting or temp files) with a deadline.
#[cfg(windows)]
pub fn run_powershell(script: &str, timeout: std::time::Duration) -> Result<String, String> {
    use std::io::Read;
    use std::os::windows::process::CommandExt;
    use std::process::{Command, Stdio};
    use std::time::Instant;

    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
    let powershell = format!(r"{system_root}\System32\WindowsPowerShell\v1.0\powershell.exe");
    let mut child = Command::new(powershell)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            &encode_powershell(script),
        ])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|e| format!("failed to start PowerShell: {e}"))?;

    let deadline = Instant::now() + timeout;
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) if Instant::now() < deadline => {
                std::thread::sleep(std::time::Duration::from_millis(100));
            }
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return Err("PowerShell timed out".into());
            }
        }
    };
    let mut stdout = String::new();
    let mut stderr = String::new();
    if let Some(mut out) = child.stdout.take() {
        let _ = out.read_to_string(&mut stdout);
    }
    if let Some(mut err) = child.stderr.take() {
        let _ = err.read_to_string(&mut stderr);
    }
    if status.success() {
        Ok(stdout.trim().to_string())
    } else {
        let detail = if stderr.trim().is_empty() {
            stdout
        } else {
            stderr
        };
        Err(detail.trim().chars().take(600).collect())
    }
}

#[cfg(not(windows))]
pub fn run_powershell(_script: &str, _timeout: std::time::Duration) -> Result<String, String> {
    Err("not supported on this platform".into())
}

const SETUP_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(120);

pub fn apply_remote_desktop(
    sids: &[String],
    revoke: &[String],
    allowed_addresses: &str,
) -> Result<String, String> {
    let addresses = parse_remote_addresses(allowed_addresses)
        .ok_or_else(|| format!("invalid RemoteDesktopAllowedAddresses '{allowed_addresses}'"))?;
    let (valid, invalid): (Vec<String>, Vec<String>) = sids
        .iter()
        .map(|s| s.trim().to_string())
        .partition(|s| is_valid_sid(s));
    let revoke: Vec<String> = revoke
        .iter()
        .map(|s| s.trim().to_string())
        .filter(|s| is_valid_sid(s))
        .collect();
    let mut result = run_powershell(
        &remote_desktop_script(&valid, &revoke, &addresses),
        SETUP_TIMEOUT,
    )?;
    if !invalid.is_empty() {
        result.push_str(&format!("; ignored invalid SIDs: {}", invalid.join(", ")));
    }
    Ok(result)
}

pub fn apply_wake_on_lan() -> Result<String, String> {
    run_powershell(&wake_on_lan_script(), SETUP_TIMEOUT)
}

/// The wake capability of this machine's primary wired adapter, or None (e.g. Wi-Fi only).
pub fn collect_wake_capability() -> Option<ReportWakeCapabilityRequest> {
    let candidates = win32::wake_adapter_candidates();
    let adapter = choose_wake_adapter(&candidates)?;
    build_wake_capability(adapter, win32::power_support())
}

/// Subnet of the adapter this machine would relay wake packets on.
pub fn local_wake_subnet() -> Option<String> {
    collect_wake_capability().map(|c| c.subnet_cidr)
}

#[cfg(windows)]
mod win32 {
    use std::net::Ipv4Addr;
    use std::ptr;

    use super::{PowerSupport, WakeAdapterCandidate};

    pub fn power_support() -> PowerSupport {
        use windows_sys::Win32::System::Power::{GetPwrCapabilities, SYSTEM_POWER_CAPABILITIES};
        // SAFETY: Plain-old-data out parameter.
        let mut caps: SYSTEM_POWER_CAPABILITIES = unsafe { std::mem::zeroed() };
        // SAFETY: Valid pointer to a SYSTEM_POWER_CAPABILITIES.
        if unsafe { GetPwrCapabilities(&mut caps) } == 0 {
            return PowerSupport::default();
        }
        PowerSupport {
            sleep: caps.SystemS3 != 0 || caps.AoAc != 0,
            hibernate: caps.SystemS4 != 0,
            hibernate_file_present: caps.HiberFilePresent != 0,
        }
    }

    pub fn wake_adapter_candidates() -> Vec<WakeAdapterCandidate> {
        use windows_sys::Win32::NetworkManagement::IpHelper::{
            GAA_FLAG_INCLUDE_GATEWAYS, GAA_FLAG_SKIP_ANYCAST, GAA_FLAG_SKIP_DNS_SERVER,
            GAA_FLAG_SKIP_MULTICAST, GetAdaptersAddresses, IP_ADAPTER_ADDRESSES_LH,
        };
        use windows_sys::Win32::Networking::WinSock::{AF_INET, SOCKADDR_IN};
        const IF_TYPE_ETHERNET_CSMACD: u32 = 6;
        const IF_OPER_STATUS_UP: i32 = 1;
        let flags = GAA_FLAG_SKIP_ANYCAST
            | GAA_FLAG_SKIP_MULTICAST
            | GAA_FLAG_SKIP_DNS_SERVER
            | GAA_FLAG_INCLUDE_GATEWAYS;

        let mut size: u32 = 16 * 1024;
        let mut buf: Vec<u64> = Vec::new();
        let mut ok = false;
        for _ in 0..3 {
            buf = vec![0u64; (size as usize).div_ceil(8)];
            // SAFETY: Buffer of `size` bytes, u64-aligned for the adapter structs.
            let rc = unsafe {
                GetAdaptersAddresses(
                    u32::from(AF_INET),
                    flags,
                    ptr::null(),
                    buf.as_mut_ptr().cast(),
                    &mut size,
                )
            };
            if rc == 0 {
                ok = true;
                break;
            }
            if rc != 111 {
                break;
            }
        }
        if !ok {
            return Vec::new();
        }

        let mut out = Vec::new();
        let mut cur = buf.as_ptr().cast::<IP_ADAPTER_ADDRESSES_LH>();
        while !cur.is_null() {
            // SAFETY: Linked list produced by GetAdaptersAddresses inside `buf`, which outlives this loop.
            let a = unsafe { &*cur };
            cur = a.Next;
            if a.PhysicalAddressLength != 6 {
                continue;
            }
            let mut mac = [0u8; 6];
            mac.copy_from_slice(&a.PhysicalAddress[..6]);
            let interface_name = wide(a.FriendlyName);
            let description = wide(a.Description);

            let mut unicast = a.FirstUnicastAddress;
            while !unicast.is_null() {
                // SAFETY: Unicast list owned by `buf`.
                let u = unsafe { &*unicast };
                unicast = u.Next;
                let sockaddr = u.Address.lpSockaddr;
                // SAFETY: lpSockaddr points at a SOCKADDR of the reported family.
                if sockaddr.is_null() || unsafe { (*sockaddr).sa_family } != AF_INET {
                    continue;
                }
                // SAFETY: Family is AF_INET, so this is a SOCKADDR_IN.
                let sin = unsafe { &*sockaddr.cast::<SOCKADDR_IN>() };
                // SAFETY: Reading the u32 view of the IN_ADDR union.
                let raw = unsafe { sin.sin_addr.S_un.S_addr };
                out.push(WakeAdapterCandidate {
                    interface_name: interface_name.clone(),
                    description: description.clone(),
                    mac,
                    is_wired_ethernet: a.IfType == IF_TYPE_ETHERNET_CSMACD,
                    is_up: a.OperStatus == IF_OPER_STATUS_UP,
                    ipv4: Ipv4Addr::from(raw.to_ne_bytes()),
                    prefix_length: u.OnLinkPrefixLength,
                    has_gateway: !a.FirstGatewayAddress.is_null(),
                });
            }
        }
        out
    }

    fn wide(p: *const u16) -> String {
        if p.is_null() {
            return String::new();
        }
        let mut len = 0usize;
        // SAFETY: NUL-terminated UTF-16 string owned by the adapter buffer.
        unsafe {
            while *p.add(len) != 0 && len < 512 {
                len += 1;
            }
            String::from_utf16_lossy(std::slice::from_raw_parts(p, len))
                .trim()
                .to_string()
        }
    }
}

#[cfg(not(windows))]
mod win32 {
    use super::{PowerSupport, WakeAdapterCandidate};

    pub fn power_support() -> PowerSupport {
        PowerSupport::default()
    }

    pub fn wake_adapter_candidates() -> Vec<WakeAdapterCandidate> {
        Vec::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wake::validate_private_subnet_and_broadcast;

    fn candidate(name: &str, ip: [u8; 4], prefix: u8) -> WakeAdapterCandidate {
        WakeAdapterCandidate {
            interface_name: name.into(),
            description: "Intel(R) Ethernet Connection I219-V".into(),
            mac: [0x00, 0x1B, 0x21, 0xAA, 0xBB, 0xCC],
            is_wired_ethernet: true,
            is_up: true,
            ipv4: Ipv4Addr::from(ip),
            prefix_length: prefix,
            has_gateway: false,
        }
    }

    #[test]
    fn subnet_and_broadcast_match_the_server_rules() {
        let (cidr, bcast) = ipv4_subnet(Ipv4Addr::new(10, 20, 30, 41), 23).unwrap();
        assert_eq!(cidr, "10.20.30.0/23");
        assert_eq!(bcast, Ipv4Addr::new(10, 20, 31, 255));
        assert!(validate_private_subnet_and_broadcast(&cidr, &bcast.to_string()).is_ok());
        assert!(ipv4_subnet(Ipv4Addr::new(10, 0, 0, 1), 31).is_none());
        assert!(ipv4_subnet(Ipv4Addr::new(10, 0, 0, 1), 7).is_none());
    }

    #[test]
    fn chooses_physical_wired_private_adapter_preferring_the_gateway() {
        let mut wifi = candidate("Wi-Fi", [192, 168, 1, 5], 24);
        wifi.is_wired_ethernet = false;
        wifi.has_gateway = true;
        let mut hyperv = candidate("vEthernet (Default Switch)", [172, 20, 0, 1], 20);
        hyperv.description = "Hyper-V Virtual Ethernet Adapter".into();
        let mut public = candidate("Public", [8, 8, 8, 8], 24);
        public.has_gateway = true;
        let secondary = candidate("Ethernet 2", [192, 168, 50, 2], 24);
        let mut primary = candidate("Ethernet", [10, 1, 2, 3], 24);
        primary.has_gateway = true;
        let mut down = candidate("Ethernet 3", [10, 9, 9, 9], 24);
        down.is_up = false;
        down.has_gateway = true;

        let all = vec![
            wifi.clone(),
            hyperv.clone(),
            public,
            secondary.clone(),
            primary.clone(),
            down,
        ];
        assert_eq!(choose_wake_adapter(&all), Some(&primary));
        assert_eq!(
            choose_wake_adapter(&[wifi.clone(), secondary.clone()]),
            Some(&secondary)
        );
        assert_eq!(choose_wake_adapter(&[wifi, hyperv]), None);
    }

    #[test]
    fn builds_the_report_the_server_validates() {
        let mut adapter = candidate("Ethernet", [192, 168, 10, 77], 24);
        adapter.has_gateway = true;
        let report = build_wake_capability(
            &adapter,
            PowerSupport {
                sleep: true,
                hibernate: true,
                hibernate_file_present: false,
            },
        )
        .unwrap();
        assert_eq!(report.mac_address, "00:1B:21:AA:BB:CC");
        assert_eq!(report.subnet_cidr, "192.168.10.0/24");
        assert_eq!(report.broadcast_address, "192.168.10.255");
        assert_eq!(report.sleep_capability, "Supported");
        assert_eq!(report.hibernate_capability, "Disabled");
        assert_eq!(report.shutdown_capability, "Supported");
        assert!(report.is_wired_ethernet);
    }

    #[test]
    fn only_well_formed_sids_and_addresses_reach_the_script() {
        assert!(is_valid_sid(
            "S-1-5-21-4095498211-4233020037-1402425180-1143"
        ));
        assert!(is_valid_sid("S-1-5-32-555"));
        assert!(!is_valid_sid("S-1-5-21-1'; Remove-Item C:\\ -Recurse; '"));
        assert!(!is_valid_sid("CCU\\CCU Admin"));
        assert!(!is_valid_sid("S-1-"));

        assert_eq!(
            parse_remote_addresses("10.0.0.0/8, 192.168.0.0/16,LocalSubnet").unwrap(),
            vec!["10.0.0.0/8", "192.168.0.0/16", "LocalSubnet"]
        );
        assert!(parse_remote_addresses("10.0.0.0/8; calc").is_none());
        assert!(parse_remote_addresses("Any").is_none());
        assert!(parse_remote_addresses("").is_none());

        let script = remote_desktop_script(
            &["S-1-5-21-1-2-3-1347".to_string()],
            &[
                "S-1-5-21-1-2-3-1143".to_string(),
                "S-1-5-21-1-2-3-1347".to_string(),
            ],
            &["10.0.0.0/8".to_string()],
        );
        assert!(script.contains("$addresses = @('10.0.0.0/8')"));
        assert!(script.contains("foreach ($sid in @('S-1-5-21-1-2-3-1347'))"));
        // Revoked accounts are removed, except one that is listed again.
        assert!(script.contains("foreach ($sid in @('S-1-5-21-1-2-3-1143'))"));
        assert!(script.contains("Remove-LocalGroupMember -Group $group -Member $sid"));
        assert!(script.contains("UserAuthentication -Value 1"));
        assert!(!wake_on_lan_script().contains("Restart-NetAdapter"));
        assert!(wake_on_lan_script().matches("-NoRestart").count() >= 2);
    }

    #[test]
    fn encoded_command_is_utf16le_base64() {
        assert_eq!(encode_powershell("ab"), "YQBiAA==");
    }
}
