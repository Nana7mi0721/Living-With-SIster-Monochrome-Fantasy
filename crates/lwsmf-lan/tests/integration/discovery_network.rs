use lwsmf_lan::discovery::{
    Beacon, PeerDiscovery, PeerRegistry, MAX_PACKET_BYTES, MAX_PEERS, PEER_TTL_MS,
};
use lwsmf_lan::network::{allowed, broadcast, Adapter, Interfaces, Source};
use lwsmf_lan::LanError;
use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::time::Duration;

fn beacon(id: &str) -> Beacon {
    let mut message = Beacon::new(18080, "测试设备", "win64", "1").unwrap();
    message.device_id = id.into();
    message.save_count = 1;
    message
}

#[test]
fn wire_format_is_bounded_json_without_identity_or_pairing_secrets() {
    let data = beacon("TEST@@ID").encode().unwrap();
    let raw: serde_json::Value = serde_json::from_slice(&data).unwrap();
    assert_eq!(
        raw,
        serde_json::json!({"proto":"lwsmf-lan-v1", "kind":"announce", "device_id":"testid", "device_name":"测试设备", "platform":"windows", "http_port":18080, "save_count":1, "mod_count":0, "ver":"1"})
    );
    assert!(Beacon::decode(&data).unwrap() == beacon("testid"));
    let mut untrusted = beacon("test");
    untrusted.device_name = "private/place".into();
    untrusted.version = "sample-token".into();
    let encoded = String::from_utf8(untrusted.encode().unwrap()).unwrap();
    assert!(!encoded.contains("private") && !encoded.contains("sample"));
    let mut long = beacon("test");
    long.device_name = "🧭".repeat(60);
    assert_eq!(
        Beacon::decode(&long.encode().unwrap())
            .unwrap()
            .device_name
            .encode_utf16()
            .count(),
        48
    );
}

#[test]
fn invalid_packets_and_missing_magic_are_rejected_before_registration() {
    let data = beacon("test").encode().unwrap();
    for (key, bad) in [
        ("proto", "lwsmf-lan-v2".into()),
        ("kind", "unknown".into()),
        ("device_id", "@".into()),
        ("http_port", 0.into()),
        ("http_port", 65536.into()),
        ("mod_count", (-1).into()),
        ("save_count", serde_json::Value::Null),
    ] {
        let mut packet: serde_json::Value = serde_json::from_slice(&data).unwrap();
        packet[key] = bad;
        assert!(Beacon::decode(&serde_json::to_vec(&packet).unwrap()).is_err());
    }
    assert!(Beacon::decode(br#"{"kind":"probe","http_port":80,"device_id":"a"}"#).is_err());
    assert!(Beacon::decode(b"{").is_err());
    assert!(matches!(
        Beacon::decode(&[0; MAX_PACKET_BYTES + 1]),
        Err(LanError::TooLarge)
    ));
}

#[test]
fn verified_peers_survive_per_ip_and_global_churn_until_expiry() {
    let mut registry = PeerRegistry::new("self", false);
    let ip = Ipv4Addr::new(10, 0, 0, 1);
    assert!(!registry.upsert(ip, beacon("self"), 0, false).unwrap());
    assert!(!registry
        .upsert(Ipv4Addr::LOCALHOST, beacon("other"), 0, false)
        .unwrap());
    for index in 0..4 {
        assert!(registry
            .upsert(ip, beacon(&index.to_string()), 0, true)
            .unwrap());
    }
    assert!(!registry.upsert(ip, beacon("extra"), 1, false).unwrap());
    assert!(registry.upsert(ip, beacon("1"), 2, false).unwrap());
    for index in 2..50 {
        registry
            .upsert(Ipv4Addr::new(10, 0, 0, index), beacon("other"), 3, false)
            .unwrap();
    }
    assert_eq!(registry.active(3).len(), MAX_PEERS);
    assert_eq!(
        registry
            .active(PEER_TTL_MS)
            .iter()
            .filter(|entry| entry.verified)
            .count(),
        4
    );
    assert!(registry.active(PEER_TTL_MS + 4).is_empty());
}

#[test]
fn udp_probe_reply_rate_limit_and_oversize_rejection_on_loopback() {
    let local = SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0);
    let mut first = PeerDiscovery::bind(local, beacon("first")).unwrap();
    let mut second = PeerDiscovery::bind(local, beacon("second")).unwrap();
    let wait = Duration::from_secs(2);
    first.probe(second.local_addr()).unwrap();
    assert!(second.poll(wait).unwrap());
    assert!(first.poll(wait).unwrap());
    assert_eq!(first.peers()[0].beacon.kind, "reply");
    assert!(second.mark_verified(Ipv4Addr::LOCALHOST, "first"));
    first.probe(second.local_addr()).unwrap();
    assert!(second.poll(wait).unwrap());
    assert!(second.peers()[0].verified);
    assert!(!first.poll(Duration::from_millis(30)).unwrap());
    let sender = UdpSocket::bind(local).unwrap();
    sender
        .send_to(&[1; MAX_PACKET_BYTES + 1], second.local_addr())
        .unwrap();
    assert_eq!(second.poll(wait), Err(LanError::TooLarge));
    let addr = first.local_addr();
    drop(first);
    assert!(UdpSocket::bind(addr).is_ok());
}

#[test]
fn json_hints_prioritize_wifi_and_hotspot_and_keep_the_first_source_per_ip() {
    let hints = Interfaces::from_json(
        r#"{
            "adapter": "172.16.0.3",
            "duplicate": " 192.168.0.2 ",
            "hotspot": "10.0.0.2",
            "wifi": "192.168.0.2",
            "other": "10.0.0.2"
        }"#,
    )
    .unwrap();
    let candidates = hints.candidates(&[], "android");
    let ordered: Vec<_> = candidates
        .iter()
        .map(|item| (item.ip, item.source))
        .collect();
    assert_eq!(
        ordered,
        [
            (Ipv4Addr::new(192, 168, 0, 2), Source::Wifi),
            (Ipv4Addr::new(10, 0, 0, 2), Source::Hotspot),
            (Ipv4Addr::new(172, 16, 0, 3), Source::Native),
        ]
    );
    let shared = Interfaces::from_json(r#"{"hotspot":"10.0.0.2","wifi":"10.0.0.2"}"#).unwrap();
    let candidates = shared.candidates(&[], "ios");
    assert_eq!(candidates.len(), 1);
    assert_eq!(candidates[0].source, Source::Wifi);
}

#[test]
fn json_hints_enforce_byte_limit_before_trimming_or_parsing() {
    let at_limit = format!("[]{}", " ".repeat(16 * 1024 - 2));
    assert!(Interfaces::from_json(&at_limit).is_ok());
    for oversized in [at_limit + " ", " ".repeat(16 * 1024 + 1)] {
        assert!(matches!(
            Interfaces::from_json(&oversized),
            Err(LanError::TooLarge)
        ));
    }
    for invalid in ["{", "[1,]", "null"] {
        assert!(matches!(
            Interfaces::from_json(invalid),
            Err(LanError::Invalid)
        ));
    }
}

#[test]
fn mobile_hints_override_fallback_and_filter_virtual_or_nonprivate_addresses() {
    let wifi = Ipv4Addr::new(192, 168, 5, 2);
    let adapter = |name, ip| Adapter {
        name,
        ip,
        description: "",
        up: true,
        tunnel: false,
        wireless: false,
        ethernet: false,
        gateway: true,
    };
    let list = [
        adapter("awdl0", wifi),
        adapter("en0", Ipv4Addr::new(10, 1, 2, 3)),
        adapter("tun0", wifi),
        adapter("wlan0", Ipv4Addr::new(169, 254, 1, 1)),
        adapter("bridge0", Ipv4Addr::new(172, 16, 1, 2)),
    ];
    let fallback = Interfaces::default().candidates(&list, "ios");
    assert_eq!(fallback.len(), 2);
    assert_eq!(fallback[0].source, Source::Wifi);
    assert_eq!(fallback[1].source, Source::Hotspot);
    let hints = Interfaces::from_json(
        r#"{"hotspot":"10.1.2.3","wifi":"192.168.5.2","cell":"127.0.0.1","dup":"192.168.5.2"}"#,
    )
    .unwrap();
    assert_eq!(hints.preferred().unwrap(), wifi);
    assert_eq!(hints.candidates(&list, "android").len(), 2);
    assert_eq!(
        Interfaces::with_wifi(wifi)
            .unwrap()
            .candidates(&list, "ios")[0]
            .ip,
        wifi
    );
    assert!(Interfaces::from_json("bad").is_err());
    for ip in [
        Ipv4Addr::LOCALHOST,
        Ipv4Addr::UNSPECIFIED,
        Ipv4Addr::new(169, 254, 1, 1),
        Ipv4Addr::new(192, 0, 2, 1),
    ] {
        assert!(!allowed(ip, false));
        assert!(Interfaces::with_wifi(ip).is_err());
    }
    assert_eq!(
        broadcast(wifi, None).unwrap(),
        Ipv4Addr::new(192, 168, 5, 255)
    );
    assert_eq!(
        broadcast(wifi, Some(Ipv4Addr::new(255, 255, 255, 128))).unwrap(),
        Ipv4Addr::new(192, 168, 5, 127)
    );
}
