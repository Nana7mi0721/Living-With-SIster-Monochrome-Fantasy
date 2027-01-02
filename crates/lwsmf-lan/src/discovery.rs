//! Discovery is unauthenticated. Trust the datagram source only, bound both packet and registry
//! sizes, and never let unverified announcements displace a verified peer.

use crate::auth::random_hex;
use crate::network::{allowed, broadcast, ipv4};
use crate::{LanError, Result};
use lwsmf_format::common::redact;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::ErrorKind;
use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::time::{Duration, Instant};

pub const DISCOVERY_PORT: u16 = 48721;
pub const PROTOCOL: &str = "lwsmf-lan-v1";
pub const MAX_PACKET_BYTES: usize = 1024;
pub const PEER_TTL_MS: u64 = 6000;
pub const MAX_PEERS: usize = 32;
pub const MAX_PER_IP: usize = 4;

pub fn platform(value: &str) -> &'static str {
    match value.trim().to_ascii_lowercase().as_str() {
        "windows" | "win" | "win32" | "win64" => "windows",
        "ios" | "iphone" | "ipad" => "ios",
        "macos" | "osx" | "darwin" => "macos",
        "linux" => "linux",
        "android" => "android",
        _ => "desktop",
    }
}

pub fn label(value: &str, max: usize) -> String {
    let mut units = 0;
    let text: String = value
        .trim()
        .chars()
        .filter(|letter| !letter.is_control())
        .take_while(|letter| {
            units += letter.len_utf16();
            units <= max
        })
        .collect();
    let text = text.trim();
    if let Some(tag) = text.strip_prefix("iPhone / iPad") {
        if tag.is_empty()
            || tag
                .strip_prefix(" #")
                .is_some_and(|value| value.len() <= 4 && clean_id(value) == value)
        {
            return text.to_owned();
        }
    }
    redact(text).to_owned()
}

fn clean_id(raw: &str) -> String {
    raw.chars()
        .filter(|letter| letter.is_ascii_alphanumeric() || matches!(letter, '-' | '_'))
        .take(32)
        .map(|letter| letter.to_ascii_lowercase())
        .collect()
}

pub(crate) fn device_name(value: &str, system: &str, id: &str) -> String {
    let name = label(value, 48);
    if !name.is_empty() {
        return name;
    }
    let mut prefix = match platform(system) {
        "windows" => "Windows 设备",
        "android" => "Android 设备",
        "ios" => "iPhone / iPad",
        "macos" => "macOS 设备",
        "linux" => "Linux 设备",
        _ => "LWSMF 设备",
    }
    .to_owned();
    if !id.is_empty() {
        prefix.push_str(" #");
        prefix.extend(id.chars().take(4));
    }
    prefix
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Beacon {
    pub proto: String,
    pub kind: String,
    pub device_id: String,
    #[serde(default)]
    pub device_name: String,
    #[serde(default)]
    pub platform: String,
    pub http_port: u16,
    #[serde(default)]
    pub save_count: i32,
    #[serde(default)]
    pub mod_count: i32,
    #[serde(rename = "ver", default)]
    pub version: String,
}

impl Beacon {
    pub fn new(http_port: u16, name: &str, system: &str, version: &str) -> Result<Self> {
        Self {
            proto: PROTOCOL.into(),
            kind: "announce".into(),
            device_id: random_hex::<6>()?,
            device_name: name.into(),
            platform: system.into(),
            http_port,
            save_count: 0,
            mod_count: 0,
            version: version.into(),
        }
        .normalize()
    }

    fn normalize(mut self) -> Result<Self> {
        self.kind = self.kind.trim().to_ascii_lowercase();
        self.device_id = clean_id(&self.device_id);
        if self.proto != PROTOCOL
            || !matches!(self.kind.as_str(), "announce" | "probe" | "reply")
            || self.device_id.is_empty()
            || self.http_port == 0
            || self.save_count < 0
            || self.mod_count < 0
        {
            return Err(LanError::Invalid);
        }
        self.platform = platform(&self.platform).into();
        self.device_name = device_name(&self.device_name, &self.platform, &self.device_id);
        self.version = label(&self.version, 24);
        Ok(self)
    }

    pub fn encode(&self) -> Result<Vec<u8>> {
        let mut clean = self.clone();
        clean.mod_count = clean.mod_count.max(0);
        clean.save_count = clean.save_count.max(0);
        let bytes = serde_json::to_vec(&clean.normalize()?).map_err(|_| LanError::Invalid)?;
        if bytes.len() > MAX_PACKET_BYTES {
            return Err(LanError::TooLarge);
        }
        Ok(bytes)
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() > MAX_PACKET_BYTES {
            return Err(LanError::TooLarge);
        }
        serde_json::from_slice::<Self>(bytes)
            .map_err(|_| LanError::Invalid)?
            .normalize()
    }
}

#[derive(Clone)]
pub struct Peer {
    pub ip: Ipv4Addr,
    pub beacon: Beacon,
    pub last_seen_ms: u64,
    pub verified: bool,
}

pub struct PeerRegistry {
    own_id: String,
    allow_loopback: bool,
    peers: Vec<Peer>,
}

impl PeerRegistry {
    pub fn new(own_id: &str, allow_loopback: bool) -> Self {
        Self {
            own_id: clean_id(own_id),
            allow_loopback,
            peers: Vec::new(),
        }
    }

    fn expire(&mut self, now: u64) {
        self.peers
            .retain(|peer| now.saturating_sub(peer.last_seen_ms) <= PEER_TTL_MS);
    }

    pub fn upsert(
        &mut self,
        ip: Ipv4Addr,
        beacon: Beacon,
        now: u64,
        verified: bool,
    ) -> Result<bool> {
        let beacon = beacon.normalize()?;
        if !allowed(ip, self.allow_loopback) || beacon.device_id == self.own_id {
            return Ok(false);
        }
        self.expire(now);
        let mut next = Peer {
            ip,
            beacon,
            last_seen_ms: now,
            verified,
        };
        if let Some(old) = self
            .peers
            .iter_mut()
            .find(|peer| peer.ip == ip && peer.beacon.device_id == next.beacon.device_id)
        {
            next.verified |= old.verified;
            *old = next;
            return Ok(true);
        }
        let ip_full = self.peers.iter().filter(|peer| peer.ip == ip).count() >= MAX_PER_IP;
        if ip_full || self.peers.len() >= MAX_PEERS {
            let victim = self
                .peers
                .iter()
                .enumerate()
                .filter(|(_, peer)| (!ip_full || peer.ip == ip) && (!peer.verified || verified))
                .min_by_key(|(_, peer)| (peer.verified, peer.last_seen_ms));
            let Some((index, _)) = victim else {
                return Ok(false);
            };
            self.peers.remove(index);
        }
        self.peers.push(next);
        Ok(true)
    }

    pub fn mark_verified(&mut self, ip: Ipv4Addr, id: &str) -> bool {
        let id = clean_id(id);
        let mut found = false;
        for peer in &mut self.peers {
            if peer.ip == ip && (id.is_empty() || peer.beacon.device_id == id) {
                peer.verified = true;
                found = true;
            }
        }
        found
    }

    pub fn active(&mut self, now: u64) -> &[Peer] {
        self.expire(now);
        self.peers.sort_by_cached_key(|peer| {
            (
                peer.beacon.device_name.to_lowercase(),
                peer.ip.to_string(),
                peer.beacon.device_id.clone(),
            )
        });
        &self.peers
    }
}

/// The host pumps `poll` while discovery is visible. Dropping this value closes the only socket.
pub struct PeerDiscovery {
    socket: UdpSocket,
    local: SocketAddrV4,
    beacon: Beacon,
    target_port: u16,
    registry: PeerRegistry,
    start: Instant,
    next_wave: u64,
    window: u64,
    inbound: usize,
    replies: usize,
    last_reply: HashMap<Ipv4Addr, u64>,
    packet: Vec<u8>,
}

impl PeerDiscovery {
    pub fn bind(addr: SocketAddrV4, beacon: Beacon) -> Result<Self> {
        if !allowed(*addr.ip(), true) {
            return Err(LanError::Forbidden);
        }
        let beacon = beacon.normalize()?;
        let socket = match UdpSocket::bind(addr) {
            Err(error) if error.kind() == ErrorKind::AddrInUse => UdpSocket::bind((*addr.ip(), 0))?,
            result => result?,
        };
        socket.set_broadcast(true)?;
        let local = ipv4(socket.local_addr()?)?;
        let registry = PeerRegistry::new(&beacon.device_id, local.ip().is_loopback());
        Ok(Self {
            socket,
            local,
            beacon,
            registry,
            start: Instant::now(),
            next_wave: 0,
            target_port: if addr.port() == 0 {
                DISCOVERY_PORT
            } else {
                addr.port()
            },
            window: 0,
            inbound: 0,
            replies: 0,
            last_reply: HashMap::new(),
            packet: vec![0; 65535],
        })
    }

    pub fn local_addr(&self) -> SocketAddrV4 {
        self.local
    }

    pub fn set_counts(&mut self, saves: i32, mods: i32) {
        self.beacon.save_count = saves.max(0);
        self.beacon.mod_count = mods.max(0);
    }

    fn now(&self) -> u64 {
        self.start.elapsed().as_millis() as u64
    }

    pub fn peers(&mut self) -> &[Peer] {
        self.registry.active(self.now())
    }

    pub fn mark_verified(&mut self, ip: Ipv4Addr, id: &str) -> bool {
        self.registry.mark_verified(ip, id)
    }

    fn send(&self, addr: SocketAddrV4, kind: &str) -> Result<()> {
        if !allowed(*addr.ip(), self.local.ip().is_loopback()) || addr.port() == 0 {
            return Err(LanError::Forbidden);
        }
        let mut beacon = self.beacon.clone();
        beacon.kind = kind.into();
        let payload = beacon.encode()?;
        if self.socket.send_to(&payload, addr)? != payload.len() {
            return Err(LanError::Io(ErrorKind::WriteZero));
        }
        Ok(())
    }

    pub fn probe(&self, addr: SocketAddrV4) -> Result<()> {
        self.send(addr, "probe")
    }

    pub fn announce(&self, mask: Option<Ipv4Addr>) -> Result<()> {
        self.send(
            SocketAddrV4::new(broadcast(*self.local.ip(), mask)?, self.target_port),
            "announce",
        )
    }

    pub fn poll(&mut self, timeout: Duration) -> Result<bool> {
        let now = self.now();
        if now >= self.next_wave && !self.local.ip().is_loopback() {
            self.announce(None)?;
            self.next_wave = now
                + if self.beacon.platform == "ios" {
                    4500
                } else {
                    1500
                };
        }
        self.socket
            .set_read_timeout(Some(timeout.max(Duration::from_millis(1))))?;
        let (size, sender) = match self.socket.recv_from(&mut self.packet) {
            Err(error) if matches!(error.kind(), ErrorKind::TimedOut | ErrorKind::WouldBlock) => {
                return Ok(false)
            }
            result => result?,
        };
        let now = self.now();
        if now - self.window >= 1000 {
            self.window = now;
            self.inbound = 0;
            self.replies = 0;
        }
        if self.inbound >= 120 {
            return Ok(false);
        }
        self.inbound += 1;
        let addr = ipv4(sender)?;
        let ip = *addr.ip();
        if !allowed(ip, self.local.ip().is_loopback()) {
            return Ok(false);
        }
        let beacon = Beacon::decode(&self.packet[..size])?;
        let reply = beacon.kind != "reply";
        let accepted = self.registry.upsert(ip, beacon, now, false)?;
        if accepted
            && reply
            && self.replies < 20
            && self
                .last_reply
                .get(&ip)
                .is_none_or(|prev| now - prev >= 500)
        {
            self.last_reply.retain(|_, time| now - *time < 500);
            self.last_reply.insert(ip, now);
            self.replies += 1;
            self.send(addr, "reply")?;
        }
        Ok(accepted)
    }
}
