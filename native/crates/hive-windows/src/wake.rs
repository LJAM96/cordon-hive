use std::collections::HashSet;
use std::net::{Ipv4Addr, UdpSocket};
use std::sync::Mutex;

use chrono::{DateTime, Utc};
use hive_protocol::dto::WakeRelayPermitDto;
use hive_protocol::signing::verify_wake_permit;
use uuid::Uuid;

pub const MAGIC_PACKET_LEN: usize = 102;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WakeRelayExecutionResult {
    pub sent: bool,
    pub reason_code: String,
    pub message: String,
    pub bytes_sent: usize,
}

pub trait UdpBroadcastTransport: Send + Sync {
    fn send_packet(
        &self,
        packet: &[u8; MAGIC_PACKET_LEN],
        broadcast_ip: Ipv4Addr,
        port: u16,
    ) -> Result<(), String>;
}

#[derive(Debug, Default)]
pub struct StdUdpBroadcastTransport;

impl UdpBroadcastTransport for StdUdpBroadcastTransport {
    fn send_packet(
        &self,
        packet: &[u8; MAGIC_PACKET_LEN],
        broadcast_ip: Ipv4Addr,
        port: u16,
    ) -> Result<(), String> {
        if !is_rfc1918_private_directed_broadcast(broadcast_ip) {
            return Err("Broadcast address must be an RFC1918 private directed broadcast.".into());
        }
        let socket = UdpSocket::bind("0.0.0.0:0").map_err(|e| e.to_string())?;
        socket.set_broadcast(true).map_err(|e| e.to_string())?;
        socket
            .send_to(packet, (broadcast_ip, port))
            .map_err(|e| e.to_string())?;
        Ok(())
    }
}

pub fn parse_unicast_mac(raw: &str) -> Result<[u8; 6], &'static str> {
    let hex_only: String = raw
        .chars()
        .filter(|c| !matches!(c, ':' | '-' | '.' | ' '))
        .collect();
    if hex_only.len() != 12 || !hex_only.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err("permit_mac_invalid");
    }
    let bytes = hex::decode(&hex_only).map_err(|_| "permit_mac_invalid")?;
    let mut mac = [0u8; 6];
    mac.copy_from_slice(&bytes);

    if mac == [0u8; 6] || mac == [0xFF; 6] || (mac[0] & 0x01) != 0 {
        return Err("permit_mac_invalid");
    }
    Ok(mac)
}

pub fn build_magic_packet(mac: [u8; 6]) -> [u8; MAGIC_PACKET_LEN] {
    let mut pkt = [0xFFu8; MAGIC_PACKET_LEN];
    for i in 0..16 {
        let offset = 6 + i * 6;
        pkt[offset..offset + 6].copy_from_slice(&mac);
    }
    pkt
}

pub fn is_rfc1918_private_ipv4(ip: Ipv4Addr) -> bool {
    let [a, b, _, _] = ip.octets();
    a == 10 || (a == 172 && (16..=31).contains(&b)) || (a == 192 && b == 168)
}

pub fn is_rfc1918_private_directed_broadcast(ip: Ipv4Addr) -> bool {
    if ip == Ipv4Addr::BROADCAST {
        return false;
    }
    is_rfc1918_private_ipv4(ip)
}

pub fn validate_private_subnet_and_broadcast(
    subnet_cidr: &str,
    broadcast_ip: &str,
) -> Result<Ipv4Addr, &'static str> {
    let (net_str, prefix_str) = subnet_cidr
        .trim()
        .split_once('/')
        .ok_or("permit_subnet_invalid")?;
    let net_ip: Ipv4Addr = net_str.parse().map_err(|_| "permit_subnet_invalid")?;
    let prefix: u32 = prefix_str.parse().map_err(|_| "permit_subnet_invalid")?;
    if !(8..=30).contains(&prefix) || !is_rfc1918_private_ipv4(net_ip) {
        return Err("permit_subnet_invalid");
    }

    let bcast: Ipv4Addr = broadcast_ip
        .trim()
        .parse()
        .map_err(|_| "permit_broadcast_invalid")?;
    if !is_rfc1918_private_directed_broadcast(bcast) {
        return Err("permit_broadcast_invalid");
    }

    let mask = u32::MAX.checked_shl(32 - prefix).unwrap_or(0);
    let net_u32 = u32::from(net_ip) & mask;
    let expected_bcast = Ipv4Addr::from(net_u32 | !mask);
    if bcast != expected_bcast {
        return Err("permit_broadcast_mismatch");
    }

    Ok(bcast)
}

/// Verifies signed one-target Wake-on-LAN permits, prevents replay, enforces RFC1918
/// private directed broadcast + subnet allowlist, and sends exact 102-byte magic packets.
pub struct WakeOnLanRelayExecutor<T: UdpBroadcastTransport> {
    transport: T,
    executed_permits: Mutex<HashSet<Uuid>>,
}

impl<T: UdpBroadcastTransport> WakeOnLanRelayExecutor<T> {
    pub fn new(transport: T) -> Self {
        Self {
            transport,
            executed_permits: Mutex::new(HashSet::new()),
        }
    }

    pub fn execute(
        &self,
        relay_enabled: bool,
        allowed_subnets: &[String],
        local_relay_device_id: Uuid,
        permit: &WakeRelayPermitDto,
        signing_public_key_pem: &str,
        utc_now: DateTime<Utc>,
    ) -> WakeRelayExecutionResult {
        if !relay_enabled {
            return WakeRelayExecutionResult {
                sent: false,
                reason_code: "wake_relay_disabled".into(),
                message: "Wake relay is disabled by local agent configuration.".into(),
                bytes_sent: 0,
            };
        }

        if let Err(code) = verify_wake_permit(
            permit,
            signing_public_key_pem,
            local_relay_device_id,
            utc_now,
        ) {
            return WakeRelayExecutionResult {
                sent: false,
                reason_code: code.into(),
                message: format!("Wake permit rejected ({code})."),
                bytes_sent: 0,
            };
        }

        let mac = match parse_unicast_mac(&permit.target_mac_address) {
            Ok(m) => m,
            Err(code) => {
                return WakeRelayExecutionResult {
                    sent: false,
                    reason_code: code.into(),
                    message: "Invalid or non-unicast target MAC address.".into(),
                    bytes_sent: 0,
                };
            }
        };

        let broadcast_ip = match validate_private_subnet_and_broadcast(
            &permit.approved_subnet_cidr,
            &permit.approved_broadcast_address,
        ) {
            Ok(ip) => ip,
            Err(code) => {
                return WakeRelayExecutionResult {
                    sent: false,
                    reason_code: code.into(),
                    message: format!("Network guard rejected permit ({code})."),
                    bytes_sent: 0,
                };
            }
        };

        let subnet_allowed = allowed_subnets.iter().any(|s| {
            s.trim()
                .eq_ignore_ascii_case(permit.approved_subnet_cidr.trim())
        });
        if !subnet_allowed {
            return WakeRelayExecutionResult {
                sent: false,
                reason_code: "permit_subnet_not_allowlisted".into(),
                message: "Target subnet is not in local AllowedWakeRelaySubnets.".into(),
                bytes_sent: 0,
            };
        }

        {
            let mut executed = self.executed_permits.lock().unwrap();
            if !executed.insert(permit.permit_id) {
                return WakeRelayExecutionResult {
                    sent: false,
                    reason_code: "permit_replayed".into(),
                    message: "Wake permit was already executed on this relay.".into(),
                    bytes_sent: 0,
                };
            }
        }

        let packet = build_magic_packet(mac);
        let port = permit.udp_port as u16;
        match self.transport.send_packet(&packet, broadcast_ip, port) {
            Ok(()) => WakeRelayExecutionResult {
                sent: true,
                reason_code: "wake_packet_sent".into(),
                message: format!("Magic packet sent ({MAGIC_PACKET_LEN} bytes)."),
                bytes_sent: MAGIC_PACKET_LEN,
            },
            Err(err) => WakeRelayExecutionResult {
                sent: false,
                reason_code: "wake_udp_send_failed".into(),
                message: err,
                bytes_sent: 0,
            },
        }
    }
}

#[cfg(test)]
mod tests {
    use std::path::PathBuf;

    use chrono::TimeDelta;
    use serde::Deserialize;

    use super::*;

    #[derive(Default)]
    struct FakeUdp {
        sent: Mutex<Vec<(Ipv4Addr, u16, [u8; MAGIC_PACKET_LEN])>>,
    }

    impl UdpBroadcastTransport for FakeUdp {
        fn send_packet(
            &self,
            packet: &[u8; MAGIC_PACKET_LEN],
            broadcast_ip: Ipv4Addr,
            port: u16,
        ) -> Result<(), String> {
            self.sent
                .lock()
                .unwrap()
                .push((broadcast_ip, port, *packet));
            Ok(())
        }
    }

    #[test]
    fn wake_executor_enforces_disabled_replay_network_and_sends_102_byte_packet() {
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WakeVector {
            public_key_pem: String,
            signed_permit: WakeRelayPermitDto,
        }

        let vec_path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("..")
            .join("protocol")
            .join("agent-v1")
            .join("signing")
            .join("wake-permit-vector.json");
        let wake: WakeVector =
            serde_json::from_str(&std::fs::read_to_string(vec_path).unwrap()).unwrap();
        let permit = wake.signed_permit;
        let now = permit.issued_at_utc + TimeDelta::seconds(30);
        let allowed = vec![permit.approved_subnet_cidr.clone()];

        let exec = WakeOnLanRelayExecutor::new(FakeUdp::default());

        // Disabled -> rejects with zero packets sent.
        let r_disabled = exec.execute(
            false,
            &allowed,
            permit.relay_device_id,
            &permit,
            &wake.public_key_pem,
            now,
        );
        assert!(!r_disabled.sent);
        assert_eq!(r_disabled.reason_code, "wake_relay_disabled");
        assert!(exec.transport.sent.lock().unwrap().is_empty());

        // Global broadcast check (via helper).
        assert!(!is_rfc1918_private_directed_broadcast(Ipv4Addr::BROADCAST));
        assert!(validate_private_subnet_and_broadcast("8.8.8.0/24", "8.8.8.255").is_err());
        assert!(parse_unicast_mac("01:00:5e:00:00:01").is_err());

        // Unallowed subnet -> rejects.
        let r_unallowed = exec.execute(
            true,
            &["10.99.0.0/24".into()],
            permit.relay_device_id,
            &permit,
            &wake.public_key_pem,
            now,
        );
        assert!(!r_unallowed.sent);
        assert_eq!(r_unallowed.reason_code, "permit_subnet_not_allowlisted");

        // Valid permit -> sends exact 102-byte magic packet.
        let r_ok = exec.execute(
            true,
            &allowed,
            permit.relay_device_id,
            &permit,
            &wake.public_key_pem,
            now,
        );
        assert!(r_ok.sent);
        assert_eq!(r_ok.bytes_sent, 102);
        let packets = exec.transport.sent.lock().unwrap();
        assert_eq!(packets.len(), 1);
        assert_eq!(&packets[0].2[..6], &[0xFF; 6]);
        assert_eq!(&packets[0].2[6..12], &[0x02, 0, 0, 0, 0, 2]);
        drop(packets);

        // Replay -> blocked.
        let r_replay = exec.execute(
            true,
            &allowed,
            permit.relay_device_id,
            &permit,
            &wake.public_key_pem,
            now,
        );
        assert!(!r_replay.sent);
        assert_eq!(r_replay.reason_code, "permit_replayed");
    }
}
