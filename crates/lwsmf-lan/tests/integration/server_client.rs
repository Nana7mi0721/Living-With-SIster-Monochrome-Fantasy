use super::{Files, Staging};
use lwsmf_format::common::crc32;
use lwsmf_lan::http::{read_response, Body, Framing, Response};
use lwsmf_lan::storage::{Download, ModItem, UploadBatch};
use lwsmf_lan::{
    LanError, LanPeerClient, LanSaveUploadServer, Result, ServerConfig, TransferMode,
    TransferStorage,
};
use lwsmf_vfs::zip_reader::ZipReader;
use sha2::{Digest, Sha256};
use std::io::{BufReader, Cursor, Read, Write};
use std::net::{Ipv4Addr, SocketAddrV4, TcpStream};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const LOCAL: SocketAddrV4 = SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0);
const MOD_NAME: &str = "蓝 + 茶.zip";

fn archive(name: &str) -> Vec<u8> {
    let data = b"{}";
    let mut entry = vec![20, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    entry.extend(crc32(data).to_le_bytes());
    entry.extend((data.len() as u32).to_le_bytes());
    entry.extend((data.len() as u32).to_le_bytes());
    entry.extend((name.len() as u16).to_le_bytes());
    entry.extend([0; 2]);
    let mut bytes = b"PK\x03\x04".to_vec();
    bytes.extend(&entry);
    bytes.extend(name.as_bytes());
    bytes.extend(data);
    let start = bytes.len() as u32;
    bytes.extend(b"PK\x01\x02\x14\0");
    bytes.extend(entry);
    bytes.extend([0; 14]);
    bytes.extend(name.as_bytes());
    let length = bytes.len() as u32 - start;
    bytes.extend(b"PK\x05\x06\0\0\0\0\x01\0\x01\0");
    bytes.extend(length.to_le_bytes());
    bytes.extend(start.to_le_bytes());
    bytes.extend([0; 2]);
    bytes
}

#[derive(Default)]
struct Store {
    files: Mutex<Files>,
}

impl Store {
    fn server(self: &Arc<Self>, mode: TransferMode) -> LanSaveUploadServer {
        let config = ServerConfig {
            mode,
            device_name: "test device".into(),
            ..Default::default()
        };
        LanSaveUploadServer::bind(LOCAL, config, self.clone()).unwrap()
    }
}

impl TransferStorage for Store {
    fn begin_upload(
        &self,
        _: &str,
        _: TransferMode,
        _: Option<u64>,
    ) -> Result<Box<dyn UploadBatch + '_>> {
        Ok(Box::new(Staging {
            files: Vec::new(),
            destination: Some(&self.files),
        }))
    }

    fn save_files(&self) -> Result<Vec<String>> {
        Ok(vec![
            "save_01.json".into(),
            "system.json".into(),
            "private/path".into(),
        ])
    }

    fn export_saves(&self) -> Result<Download<'_>> {
        let files = self.files.lock().unwrap();
        let (_, bytes) = files.first().ok_or(LanError::NotFound)?;
        Ok(Download {
            length: bytes.len() as u64,
            reader: Box::new(Cursor::new(bytes.clone())),
        })
    }

    fn mods(&self) -> Result<Vec<ModItem>> {
        Ok(self
            .files
            .lock()
            .unwrap()
            .iter()
            .map(|(name, bytes)| ModItem {
                name: name.clone(),
                size_bytes: bytes.len() as u64,
                sha256: format!("{:x}", Sha256::digest(bytes)),
                has_scripts: false,
            })
            .collect())
    }

    fn export_mod(&self, name: &str) -> Result<Download<'_>> {
        if name != MOD_NAME {
            return Err(LanError::NotFound);
        }
        self.export_saves()
    }
}

fn client(server: &LanSaveUploadServer) -> LanPeerClient {
    LanPeerClient::for_loopback(server.local_addr().port(), &server.pairing_pin().unwrap()).unwrap()
}

fn raw(addr: SocketAddrV4, message: &str) -> (Response, Vec<u8>) {
    let mut socket = TcpStream::connect(addr).unwrap();
    socket
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    socket.write_all(message.as_bytes()).unwrap();
    let mut input = BufReader::new(socket);
    let response = read_response(&mut input, 65536).unwrap();
    let mut data = Vec::new();
    if response.framing != Framing::None {
        Body::new(&mut input, response.framing, 65536)
            .unwrap()
            .read_to_end(&mut data)
            .unwrap();
    }
    (response, data)
}

#[test]
fn ephemeral_pairing_upload_and_verified_zip_download_to_new_batch() {
    let host = Arc::new(Store::default());
    let mut server = host.server(TransferMode::Save);
    let addr = server.local_addr();
    assert!(LanPeerClient::new(addr, "000000").is_err());
    assert!(LanPeerClient::for_loopback(addr.port(), "test-pin-1234").is_err());
    let client = client(&server);
    let meta = client.metadata().unwrap();
    assert_eq!(meta.save_count, 1);
    assert_eq!(meta.files.len(), 2);
    assert_eq!(meta.device_name, "test device");
    let destination = Store::default();
    assert!(matches!(
        client.download_saves(&destination),
        Err(LanError::Remote { status: 404, .. })
    ));
    let zip = archive("save_01.json");
    let receipt = client
        .upload(
            "存档.zip",
            &mut zip.as_slice(),
            zip.len() as u64,
            TransferMode::Save,
        )
        .unwrap();
    assert!(receipt.ok && receipt.file_count == 1);
    assert_eq!(host.files.lock().unwrap()[0].0, "存档.zip");
    let id = client.download_saves(&destination).unwrap();
    assert_ne!(id, receipt.batch_id);
    let batch = destination.files.lock().unwrap();
    assert_eq!(batch[0].1, zip);
    let mut file = tempfile::NamedTempFile::new_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    file.write_all(&batch[0].1).unwrap();
    let reader = ZipReader::open(file.path()).unwrap();
    assert_eq!(reader.entries()[0].name, "save_01.json");
    assert_eq!(reader.read(0).unwrap(), b"{}");
    assert!(matches!(
        client.mods(),
        Err(LanError::Remote { status: 403, .. })
    ));
    server.shutdown().unwrap();
    server.shutdown().unwrap();
    assert!(!server.is_running());
    assert_eq!(server.take_error().unwrap(), None);
    assert!(TcpStream::connect_timeout(&addr.into(), Duration::from_millis(100)).is_err());
    assert_eq!(Arc::strong_count(&host), 2);
    drop(server);
    assert_eq!(Arc::strong_count(&host), 1);
}

#[test]
fn mod_mode_requires_zip_and_verifies_digest_before_publication() {
    let host = Arc::new(Store::default());
    let server = host.server(TransferMode::Mod);
    let client = client(&server);
    assert!(matches!(
        client.upload(MOD_NAME, &mut &b"junk"[..], 4, TransferMode::Mod),
        Err(LanError::Remote { status: 400, .. })
    ));
    assert!(host.files.lock().unwrap().is_empty());
    let zip = archive("mod.json");
    client
        .upload(
            MOD_NAME,
            &mut zip.as_slice(),
            zip.len() as u64,
            TransferMode::Mod,
        )
        .unwrap();
    let mut item = client.mods().unwrap().remove(0);
    assert_eq!(item.name, MOD_NAME);
    let destination = Store::default();
    assert!(matches!(
        client.download_saves(&destination),
        Err(LanError::Remote { status: 403, .. })
    ));
    let original = item.sha256.clone();
    item.sha256 = format!("{:x}", Sha256::digest(b"different"));
    assert!(matches!(
        client.download_mod(&item, &destination),
        Err(LanError::Invalid)
    ));
    assert!(destination.files.lock().unwrap().is_empty());
    item.sha256 = original;
    client.download_mod(&item, &destination).unwrap();
    assert_eq!(destination.files.lock().unwrap()[0].1, zip);
}

#[test]
fn errors_lockout_rotation_and_success_reset_use_client_ip() {
    let server = Arc::new(Store::default()).server(TransferMode::Save);
    let pin = server.pairing_pin().unwrap();
    let wrong = if pin == "000000" { "111111" } else { "000000" };
    let bad = LanPeerClient::for_loopback(server.local_addr().port(), wrong).unwrap();
    let good = client(&server);
    assert!(matches!(
        bad.metadata(),
        Err(LanError::Remote { status: 403, .. })
    ));
    assert!(good.metadata().is_ok());
    for _ in 0..9 {
        assert!(matches!(
            bad.metadata(),
            Err(LanError::Remote { status: 403, .. })
        ));
    }
    assert!(matches!(
        bad.metadata(),
        Err(LanError::Remote {
            status: 429,
            retry_after: Some(60)
        })
    ));
    assert!(matches!(
        good.metadata(),
        Err(LanError::Remote {
            status: 429,
            retry_after: Some(1..=60)
        })
    ));
    assert!(server.pairing_pin().unwrap() != pin);
}

#[test]
fn qr_only_authorizes_page_without_reflecting_secret_or_allowing_cross_origin() {
    let server = Arc::new(Store::default()).server(TransferMode::Save);
    let addr = server.local_addr();
    let pin = server.pairing_pin().unwrap();
    let request =
        |path: &str, extra: &str| format!("GET {path} HTTP/1.1\r\nHost: {addr}\r\n{extra}\r\n");
    let (response, page) = raw(addr, &request(&format!("/?token={pin}"), ""));
    assert_eq!(response.status, 200);
    let html = std::str::from_utf8(&page).unwrap();
    assert!(html.contains("X-Upload-Token"));
    assert!(!html.contains(&format!("token={pin}")) && !html.contains(&format!("\"{pin}\"")));
    assert_eq!(
        raw(addr, &request(&format!("/api/meta?token={pin}"), ""))
            .0
            .status,
        403
    );
    let auth = format!("X-Pairing-Pin: {pin}\r\n");
    for (path, status) in [
        ("/api/peer/meta", 200),
        ("/unknown", 404),
        ("/upload", 405),
        ("/favicon.ico", 204),
    ] {
        assert_eq!(raw(addr, &request(path, &auth)).0.status, status);
    }
    assert_eq!(
        raw(
            addr,
            &request(
                "/api/meta",
                &format!("{auth}Origin: http://other.invalid\r\n")
            )
        )
        .0
        .status,
        403
    );
    let post = format!("POST /upload HTTP/1.1\r\nHost: {addr}\r\n{auth}Content-Type: multipart/form-data; boundary=parts\r\n");
    for (framing, status) in [
        ("", 411),
        ("Content-Length: 999999999\r\n", 413),
        ("Content-Length: 1\r\nTransfer-Encoding: chunked\r\n", 400),
    ] {
        assert_eq!(raw(addr, &format!("{post}{framing}\r\n")).0.status, status);
    }
}

#[test]
fn chunked_upload_requires_final_chunk_even_after_multipart_close() {
    let host = Arc::new(Store::default());
    let server = host.server(TransferMode::Save);
    let addr = server.local_addr();
    let pin = server.pairing_pin().unwrap();
    let body =
        "--form\r\nContent-Disposition: form-data; filename=a.json\r\n\r\n{}\r\n--form--\r\n";
    let post = format!("POST /upload HTTP/1.1\r\nHost: {addr}\r\nX-Upload-Token: {pin}\r\nContent-Type: multipart/form-data; boundary=form\r\nTransfer-Encoding: chunked\r\n\r\n{:x}\r\n{body}\r\n", body.len());
    assert_eq!(raw(addr, &format!("{post}0\r\nXY")).0.status, 400);
    assert!(host.files.lock().unwrap().is_empty());
    assert_eq!(raw(addr, &format!("{post}0\r\n\r\n")).0.status, 200);
    assert_eq!(host.files.lock().unwrap()[0].1, b"{}");
}

#[test]
fn stalled_clients_cannot_block_shutdown_or_exhaust_worker_capacity() {
    let host = Arc::new(Store::default());
    let mut server = host.server(TransferMode::Save);
    let addr = server.local_addr();
    let mut sockets = Vec::new();
    for _ in 0..3 {
        let mut socket = TcpStream::connect(addr).unwrap();
        socket.write_all(b"GET / HTTP/1.1\r\n").unwrap();
        sockets.push(socket);
    }
    assert_eq!(
        raw(addr, &format!("GET / HTTP/1.1\r\nHost: {addr}\r\n\r\n"))
            .0
            .status,
        503
    );
    let start = Instant::now();
    server.shutdown().unwrap();
    assert!(start.elapsed() < Duration::from_secs(2));
    drop(server);
    assert_eq!(Arc::strong_count(&host), 1);
    for mut socket in sockets {
        socket
            .set_read_timeout(Some(Duration::from_secs(1)))
            .unwrap();
        match socket.read(&mut [0; 1]) {
            Ok(count) => assert_eq!(count, 0),
            Err(error) => assert!(matches!(
                error.kind(),
                std::io::ErrorKind::ConnectionReset | std::io::ErrorKind::ConnectionAborted
            )),
        }
    }
}

#[test]
fn absolute_header_deadline_and_idle_timeout_release_listener() {
    let config = ServerConfig {
        header_timeout: Duration::from_millis(70),
        idle_timeout: Duration::from_secs(1),
        ..Default::default()
    };
    let mut server = LanSaveUploadServer::bind(LOCAL, config, Arc::new(Store::default())).unwrap();
    assert_eq!(raw(server.local_addr(), "GET / HTTP/1.1\r\n").0.status, 408);
    let start = Instant::now();
    while server.is_running() && start.elapsed() < Duration::from_secs(3) {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(!server.is_running());
    server.shutdown().unwrap();
}
