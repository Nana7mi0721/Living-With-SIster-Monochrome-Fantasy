//! Prefer native Wi-Fi hints. Never widen a failed private bind to a wildcard address.

use crate::{LanError, Result};
use std::io::ErrorKind;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};

pub fn allowed(ip: Ipv4Addr, allow_loopback: bool) -> bool {
    ip.is_private() || (allow_loopback && ip == Ipv4Addr::LOCALHOST)
}

pub(crate) fn ipv4(addr: SocketAddr) -> Result<SocketAddrV4> {
    match addr {
        SocketAddr::V4(addr) => Ok(addr),
        SocketAddr::V6(_) => Err(LanError::Forbidden),
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Source {
    Wifi,
    Hotspot,
    Native,
    Fallback,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Candidate {
    pub ip: Ipv4Addr,
    pub source: Source,
}

#[derive(Default)]
pub struct Interfaces {
    external: Vec<Candidate>,
}

impl Interfaces {
    pub fn with_wifi(ip: Ipv4Addr) -> Result<Self> {
        if !ip.is_private() {
            return Err(LanError::Forbidden);
        }
        Ok(Self {
            external: vec![Candidate {
                ip,
                source: Source::Wifi,
            }],
        })
    }

    pub fn from_json(json: &str) -> Result<Self> {
        use serde_json::Value;
        if json.len() > 16 * 1024 {
            return Err(LanError::TooLarge);
        }
        if json.trim().is_empty() {
            return Ok(Self::default());
        }
        let mut external = Vec::<Candidate>::new();
        let mut add = |value: &Value, source| {
            if let Some(ip) = value
                .as_str()
                .and_then(|text| text.trim().parse::<Ipv4Addr>().ok())
            {
                if ip.is_private() && !external.iter().any(|candidate| candidate.ip == ip) {
                    external.push(Candidate { ip, source });
                }
            }
        };
        match serde_json::from_str(json).map_err(|_| LanError::Invalid)? {
            Value::Array(values) => {
                for value in values {
                    add(&value, Source::Native);
                }
            }
            Value::Object(values) => {
                for (key, source) in [("wifi", Source::Wifi), ("hotspot", Source::Hotspot)] {
                    if let Some(value) = values.get(key) {
                        add(value, source);
                    }
                }
                for value in values.values() {
                    add(value, Source::Native);
                }
            }
            _ => return Err(LanError::Invalid),
        }
        Ok(Self { external })
    }

    pub fn candidates(&self, adapters: &[Adapter<'_>], platform: &str) -> Vec<Candidate> {
        if !self.external.is_empty() {
            return self.external.clone();
        }
        let mut scored = Vec::new();
        for nic in adapters {
            if !nic.up
                || nic.tunnel
                || !nic.ip.is_private()
                || virtual_adapter(nic.name)
                || virtual_adapter(nic.description)
            {
                continue;
            }
            let name = nic.name.to_ascii_lowercase();
            let (bonus, source) = match platform {
                "android" if name.starts_with("wlan") || name.starts_with("eth") => {
                    (50, Source::Wifi)
                }
                "android"
                    if ["ap", "softap", "swlan"]
                        .iter()
                        .any(|prefix| name.starts_with(prefix)) =>
                {
                    (25, Source::Hotspot)
                }
                "ios" if name.starts_with("en") => (50, Source::Wifi),
                "ios" if name.starts_with("bridge") => (25, Source::Hotspot),
                _ if nic.wireless => (40, Source::Wifi),
                _ if nic.ethernet => (35, Source::Fallback),
                _ => (0, Source::Fallback),
            };
            let score = bonus
                + if nic.gateway { 100 } else { 0 }
                + match nic.ip.octets()[0] {
                    192 => 30,
                    10 => 20,
                    _ => 15,
                };
            scored.push((-score, nic.ip.to_string(), Candidate { ip: nic.ip, source }));
        }
        scored.sort_by(|left, right| left.0.cmp(&right.0).then(left.1.cmp(&right.1)));
        let mut result = Vec::new();
        for (_, _, candidate) in scored {
            if !result
                .iter()
                .any(|prior: &Candidate| prior.ip == candidate.ip)
            {
                result.push(candidate);
            }
        }
        result
    }

    /// Without native adapter metadata, ask the kernel for a private route without sending data.
    pub fn preferred(&self) -> Result<Ipv4Addr> {
        if let Some(first) = self.external.first() {
            return Ok(first.ip);
        }
        for target in [
            Ipv4Addr::new(192, 168, 0, 1),
            Ipv4Addr::new(10, 0, 0, 1),
            Ipv4Addr::new(172, 16, 0, 1),
        ] {
            let route = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).and_then(|socket| {
                socket.connect((target, 9))?;
                socket.local_addr()
            });
            match route {
                Ok(addr) => {
                    let ip = *ipv4(addr)?.ip();
                    if ip.is_private() {
                        return Ok(ip);
                    }
                }
                Err(error) => match error.kind() {
                    ErrorKind::NetworkUnreachable
                    | ErrorKind::HostUnreachable
                    | ErrorKind::AddrNotAvailable => continue,
                    _ => return Err(error.into()),
                },
            }
        }
        Ok(Ipv4Addr::LOCALHOST)
    }
}

pub struct Adapter<'a> {
    pub name: &'a str,
    pub description: &'a str,
    pub ip: Ipv4Addr,
    pub up: bool,
    pub tunnel: bool,
    pub wireless: bool,
    pub ethernet: bool,
    pub gateway: bool,
}

fn virtual_adapter(text: &str) -> bool {
    let lower = text.to_ascii_lowercase();
    [
        "vethernet",
        "vmware",
        "virtualbox",
        "vbox",
        "wsl",
        "hyper-v",
        "docker",
        "br-",
        "veth",
        "tailscale",
        "zerotier",
        "utun",
        "wintun",
        "hamachi",
        "loopback",
        "teredo",
        "isatap",
        "pseudo",
        "rmnet",
        "ccmni",
        "pdp_ip",
        "awdl",
        "llw",
        "anpi",
        "ipsec",
        "clash",
        "mihomo",
        "sing-box",
        "wireguard",
        "openvpn",
        "anyconnect",
    ]
    .iter()
    .any(|keyword| lower.contains(keyword))
        || ["tun", "tap", "ppp", "ap1"].iter().any(|token| {
            lower.match_indices(token).any(|(index, matched)| {
                let before = lower[..index].chars().next_back();
                let after = lower[index + matched.len()..].chars().next();
                !before.is_some_and(char::is_alphabetic)
                    && !after.is_some_and(|letter| {
                        letter.is_alphabetic() || (*token == "ap1" && letter.is_ascii_digit())
                    })
            })
        })
}

pub fn broadcast(ip: Ipv4Addr, mask: Option<Ipv4Addr>) -> Result<Ipv4Addr> {
    if !ip.is_private() {
        return Err(LanError::Forbidden);
    }
    let fallback = Ipv4Addr::from(u32::from(ip) | 255);
    Ok(mask
        .map(|value| Ipv4Addr::from(u32::from(ip) | !u32::from(value)))
        .filter(Ipv4Addr::is_private)
        .unwrap_or(fallback))
}
