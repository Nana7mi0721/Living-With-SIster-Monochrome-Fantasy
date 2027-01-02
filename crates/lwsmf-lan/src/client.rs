//! Connect directly to a private IPv4 endpoint. No DNS, redirects, cookies or proxies.
//! A download stays staged until its framing, ZIP signature and any advertised digest agree.

use crate::auth::{hex, random_hex};
use crate::discovery::{label, platform};
use crate::http::{read_response, Body, Framing, TimedStream, ERROR_LIMIT, LIST_LIMIT, META_LIMIT};
use crate::network::allowed;
use crate::protection::{encode, native_save, sanitize_filename, valid_pin, zip_magic};
use crate::storage::{FileInfo, ModItem, ModList, PeerMeta, UploadResponse, MAX_FILES, MAX_MODS};
use crate::{LanError, Result, TransferMode, TransferStorage};
use sha2::{Digest, Sha256};
use std::io::{self, BufReader, Read, Write};
use std::net::{Ipv4Addr, SocketAddrV4, TcpStream};
use std::time::{Duration, Instant};

pub struct LanPeerClient {
    addr: SocketAddrV4,
    pin: String,
}

type Receiver<'a> = dyn FnMut(&mut dyn Read, Option<u64>) -> Result<()> + 'a;

struct Upload<'a> {
    prefix: String,
    source: &'a mut dyn Read,
    length: u64,
    suffix: String,
}

impl LanPeerClient {
    pub fn new(addr: SocketAddrV4, pin: &str) -> Result<Self> {
        Self::validated(addr, pin, false)
    }

    pub fn for_loopback(port: u16, pin: &str) -> Result<Self> {
        Self::validated(SocketAddrV4::new(Ipv4Addr::LOCALHOST, port), pin, true)
    }

    fn validated(addr: SocketAddrV4, pin: &str, loopback: bool) -> Result<Self> {
        if !allowed(*addr.ip(), loopback) || addr.port() == 0 || !valid_pin(pin.trim()) {
            return Err(LanError::Invalid);
        }
        Ok(Self {
            addr,
            pin: pin.trim().into(),
        })
    }

    fn exchange(
        &self,
        request: &str,
        upload: Option<Upload<'_>>,
        deadline: Instant,
        limit: u64,
        receive: &mut Receiver<'_>,
    ) -> Result<()> {
        let connect = deadline
            .checked_duration_since(Instant::now())
            .ok_or(LanError::Timeout)?;
        let socket =
            TcpStream::connect_timeout(&self.addr.into(), connect.min(Duration::from_secs(5)))?;
        socket.set_nodelay(true)?;
        let mut stream = TimedStream {
            socket: &socket,
            deadline,
            cancelled: None,
        };
        let headers = format!("{request}\r\nHost: {}\r\nX-Upload-Token: {}\r\nX-Pairing-Pin: {}\r\nConnection: close\r\n\r\n", self.addr, self.pin, self.pin);
        stream.write_all(headers.as_bytes())?;
        if let Some(upload) = upload {
            stream.write_all(upload.prefix.as_bytes())?;
            if io::copy(&mut upload.source.take(upload.length), &mut stream)? != upload.length {
                return Err(LanError::Invalid);
            }
            stream.write_all(upload.suffix.as_bytes())?;
        }
        stream.flush()?;
        stream.deadline = deadline.min(Instant::now() + Duration::from_secs(25));
        let mut input = BufReader::new(stream);
        let response = read_response(&mut input, limit)?;
        if response.status != 200 {
            if response.framing != Framing::None {
                let mut error_body = Body::new(&mut input, response.framing, ERROR_LIMIT)?;
                io::copy(&mut error_body, &mut io::sink())?;
            }
            return Err(LanError::Remote {
                status: response.status,
                retry_after: response.retry_after,
            });
        }
        input.get_mut().deadline = deadline;
        let mut body = Body::new(&mut input, response.framing, limit)?;
        receive(&mut body, response.framing.length())
    }

    fn json(
        &self,
        request: &str,
        upload: Option<Upload<'_>>,
        deadline: Instant,
        limit: u64,
    ) -> Result<Vec<u8>> {
        let mut bytes = Vec::new();
        self.exchange(request, upload, deadline, limit, &mut |body, _| {
            body.read_to_end(&mut bytes)?;
            Ok(())
        })?;
        Ok(bytes)
    }

    pub fn metadata(&self) -> Result<PeerMeta> {
        let bytes = self.json(
            "GET /api/meta HTTP/1.1",
            None,
            Instant::now() + Duration::from_secs(25),
            META_LIMIT,
        )?;
        let mut meta: PeerMeta = serde_json::from_slice(&bytes).map_err(|_| LanError::Invalid)?;
        if !meta.ok {
            return Err(LanError::Invalid);
        }
        meta.device_name = label(&meta.device_name, 48);
        meta.platform = platform(&meta.platform).into();
        meta.version = label(&meta.version, 24);
        meta.files.retain(|name| native_save(name));
        Ok(meta)
    }

    pub fn mods(&self) -> Result<Vec<ModItem>> {
        let bytes = self.json(
            "GET /api/peer/mods HTTP/1.1",
            None,
            Instant::now() + Duration::from_secs(25),
            LIST_LIMIT,
        )?;
        let mut list: ModList = serde_json::from_slice(&bytes).map_err(|_| LanError::Invalid)?;
        if !list.ok {
            return Err(LanError::Invalid);
        }
        list.mods.retain(ModItem::valid);
        list.mods.truncate(MAX_MODS);
        Ok(list.mods)
    }

    pub fn upload(
        &self,
        name: &str,
        source: &mut dyn Read,
        length: u64,
        mode: TransferMode,
    ) -> Result<UploadResponse> {
        let name = sanitize_filename(name)?;
        if length == 0
            || (mode == TransferMode::Mod && !name.to_ascii_lowercase().ends_with(".zip"))
        {
            return Err(LanError::Invalid);
        }
        if length > mode.zip_limit() {
            return Err(LanError::TooLarge);
        }
        let boundary = random_hex::<16>()?;
        let prefix = format!("--{boundary}\r\nContent-Disposition: form-data; name=\"files\"; filename*=UTF-8''{}\r\nContent-Type: application/octet-stream\r\n\r\n", encode(&name));
        let suffix = format!("\r\n--{boundary}--\r\n");
        let total = length + (prefix.len() + suffix.len()) as u64;
        let request = format!("POST /upload HTTP/1.1\r\nContent-Length: {total}\r\nContent-Type: multipart/form-data; boundary={boundary}");
        let upload = Upload {
            prefix,
            source,
            length,
            suffix,
        };
        let bytes = self.json(
            &request,
            Some(upload),
            Instant::now() + mode.timeout(),
            META_LIMIT,
        )?;
        let mut receipt: UploadResponse =
            serde_json::from_slice(&bytes).map_err(|_| LanError::Invalid)?;
        if !receipt.ok
            || !(1..=MAX_FILES).contains(&receipt.file_count)
            || receipt.batch_id.len() != 32
            || !receipt
                .batch_id
                .bytes()
                .all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(LanError::Invalid);
        }
        receipt.error.clear();
        receipt
            .warnings
            .iter_mut()
            .for_each(|warning| *warning = "unverified file format".into());
        Ok(receipt)
    }

    pub fn download_saves(&self, storage: &dyn TransferStorage) -> Result<String> {
        let deadline = Instant::now() + TransferMode::Save.timeout();
        self.metadata()?;
        self.download(storage, None, deadline)
    }

    pub fn download_mod(&self, item: &ModItem, storage: &dyn TransferStorage) -> Result<String> {
        if !item.valid() {
            return Err(LanError::Invalid);
        }
        self.download(
            storage,
            Some(item),
            Instant::now() + TransferMode::Mod.timeout(),
        )
    }

    fn download(
        &self,
        storage: &dyn TransferStorage,
        item: Option<&ModItem>,
        deadline: Instant,
    ) -> Result<String> {
        let (mode, name, request) = match item {
            Some(entry) => (
                TransferMode::Mod,
                entry.name.as_str(),
                format!(
                    "GET /api/peer/mods/download?name={} HTTP/1.1",
                    encode(&entry.name)
                ),
            ),
            None => (
                TransferMode::Save,
                "lwsmf_peer_saves.zip",
                "GET /api/pull/saves.zip HTTP/1.1".into(),
            ),
        };
        let id = random_hex::<16>()?;
        self.exchange(
            &request,
            None,
            deadline,
            mode.zip_limit(),
            &mut |body, declared| {
                if item.is_some_and(|entry| declared.is_some_and(|size| size != entry.size_bytes)) {
                    return Err(LanError::Invalid);
                }
                let mut magic = [0; 4];
                body.read_exact(&mut magic)?;
                if !zip_magic(&magic) {
                    return Err(LanError::Invalid);
                }
                let mut batch = storage.begin_upload(&id, mode, declared)?;
                let mut output = batch.open_file(FileInfo {
                    name,
                    content_type: "application/zip",
                })?;
                let mut input = io::Cursor::new(magic).chain(body);
                let mut buffer = [0; 65536];
                let mut sha = Sha256::new();
                let mut total = 0;
                loop {
                    let count = input.read(&mut buffer)?;
                    if count == 0 {
                        break;
                    }
                    total += count as u64;
                    if let Some(entry) = item {
                        if total > entry.size_bytes {
                            return Err(LanError::TooLarge);
                        }
                        sha.update(&buffer[..count]);
                    }
                    output.write_all(&buffer[..count])?;
                }
                if let Some(entry) = item {
                    if total != entry.size_bytes
                        || !hex(&sha.finalize()).eq_ignore_ascii_case(&entry.sha256)
                    {
                        return Err(LanError::Invalid);
                    }
                }
                output.flush()?;
                drop(output);
                batch.commit()
            },
        )?;
        Ok(id)
    }
}
