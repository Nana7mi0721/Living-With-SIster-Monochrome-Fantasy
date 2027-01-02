//! Each accepted socket belongs to one bounded, joinable worker. Shutdown interrupts active
//! socket I/O. Preparing a response is separate from writing it so errors cannot append a status.

use crate::auth::{new_pin, random_hex, AuthFailureTracker, TOKEN_TTL_MS};
use crate::discovery::{device_name, label, platform};
use crate::http::{self, Body, Request, TimedStream, IO_TIMEOUT, JSON, LIST_LIMIT, META_LIMIT};
use crate::network::{allowed, ipv4, Candidate};
use crate::protection::{native_save, safe_mod_name};
use crate::storage::{Download, ModItem, ModList, PeerMeta, UploadResponse, MAX_MODS, SAVE_BUNDLE};
use crate::{multipart, template, LanError, Result, TransferMode, TransferStorage};
use std::io::{self, BufReader, ErrorKind, Read, Write};
use std::net::{Ipv4Addr, Shutdown, SocketAddrV4, TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

pub struct ServerConfig {
    pub mode: TransferMode,
    pub device_name: String,
    pub platform: String,
    pub version: String,
    pub idle_timeout: Duration,
    pub header_timeout: Duration,
}

impl Default for ServerConfig {
    fn default() -> Self {
        Self {
            mode: TransferMode::Save,
            device_name: String::new(),
            platform: std::env::consts::OS.into(),
            version: crate::version().into(),
            idle_timeout: Duration::from_secs(300),
            header_timeout: IO_TIMEOUT,
        }
    }
}

struct Pairing {
    pin: String,
    issued: Instant,
    consecutive: u32,
    failures: AuthFailureTracker,
}

impl Pairing {
    fn expired(&self) -> bool {
        self.issued.elapsed() >= Duration::from_millis(TOKEN_TTL_MS)
    }

    fn authenticate(&mut self, ip: Ipv4Addr, request: &Request) -> Result<()> {
        let retry = self.failures.remaining_lockout_ms(ip);
        if retry != 0 {
            return Err(LanError::Locked(retry));
        }
        if !self.expired() {
            if request.authenticated(&self.pin) {
                self.failures.reset(ip);
                self.consecutive = 0;
                return Ok(());
            }
            self.consecutive += 1;
            if self.consecutive >= 10 {
                let previous = std::mem::take(&mut self.pin);
                loop {
                    let next = new_pin()?;
                    if next != previous {
                        self.pin = next;
                        break;
                    }
                }
                self.issued = Instant::now();
                self.consecutive = 0;
            }
        }
        let failure = self.failures.register_failure(ip);
        Err(if failure.retry_after_ms == 0 {
            LanError::Pairing
        } else {
            LanError::Locked(failure.retry_after_ms)
        })
    }
}

struct Shared {
    config: ServerConfig,
    storage: Arc<dyn TransferStorage>,
    pairing: Mutex<Pairing>,
    stopping: AtomicBool,
    pulls: AtomicUsize,
    start: Instant,
    activity_ms: AtomicU64,
    last_error: Mutex<Option<LanError>>,
}

struct PullSlot<'a>(&'a AtomicUsize);

impl Drop for PullSlot<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Release);
    }
}

impl Shared {
    fn pairing(&self) -> Result<MutexGuard<'_, Pairing>> {
        self.pairing.lock().map_err(|_| LanError::Worker)
    }

    fn pull_slot(&self) -> Result<PullSlot<'_>> {
        if self.pulls.fetch_add(1, Ordering::Acquire) >= 2 {
            self.pulls.fetch_sub(1, Ordering::Release);
            return Err(LanError::Busy);
        }
        Ok(PullSlot(&self.pulls))
    }

    fn now(&self) -> u64 {
        self.start.elapsed().as_millis() as u64
    }

    fn touch(&self) {
        self.activity_ms.fetch_max(self.now(), Ordering::Relaxed);
    }

    fn stopping(&self) -> bool {
        self.stopping.load(Ordering::Acquire)
    }

    fn record(&self, error: LanError) -> Result<()> {
        *self.last_error.lock().map_err(|_| LanError::Worker)? = Some(error);
        Ok(())
    }

    fn mods(&self) -> Result<Vec<ModItem>> {
        let mut items = self.storage.mods()?;
        items.retain(ModItem::valid);
        items.truncate(MAX_MODS);
        items.sort_by_cached_key(|item| item.name.to_lowercase());
        Ok(items)
    }

    fn metadata(&self) -> Result<PeerMeta> {
        let mut files = Vec::new();
        let mut mod_count = 0;
        if self.config.mode == TransferMode::Mod {
            let _slot = self.pull_slot()?;
            mod_count = self.mods()?.len() as u32;
        } else {
            files = self.storage.save_files()?;
            files.retain(|name| native_save(name));
            files.sort_by_cached_key(|name| name.to_ascii_lowercase());
            files.dedup_by(|left, right| left.eq_ignore_ascii_case(right));
        }
        let slots = files
            .iter()
            .filter(|name| {
                let lower = name.to_ascii_lowercase();
                lower == "quicksave.json" || lower.starts_with("save_")
            })
            .count();
        Ok(PeerMeta {
            ok: true,
            device_name: self.config.device_name.clone(),
            platform: self.config.platform.clone(),
            save_count: if slots == 0 { files.len() } else { slots } as u32,
            mod_count,
            files,
            version: self.config.version.clone(),
        })
    }

    fn upload(
        &self,
        request: &Request,
        input: &mut BufReader<TimedStream<'_>>,
    ) -> Result<UploadResponse> {
        let mime = request.header("content-type").ok_or(LanError::Invalid)?;
        multipart::boundary(mime)?;
        let mode = self.config.mode;
        input.get_mut().deadline = Instant::now() + mode.timeout();
        let progress = || self.touch();
        let mut body = Body::new(input, request.framing, mode.request_limit())?;
        body.watch_upload(&progress);
        let batch_id = random_hex::<16>()?;
        let mut batch = self
            .storage
            .begin_upload(&batch_id, mode, request.framing.length())?;
        let file_count = multipart::parse(&mut body, mime, mode, batch.as_mut())?;
        if self.stopping() {
            return Err(LanError::Busy);
        }
        batch.commit()?;
        self.touch();
        Ok(UploadResponse {
            ok: true,
            batch_id,
            file_count,
            ..Default::default()
        })
    }

    fn prepare<'a>(
        &'a self,
        input: &mut BufReader<TimedStream<'_>>,
        ip: Ipv4Addr,
        api: &mut bool,
    ) -> Result<Reply<'a>> {
        let mode = self.config.mode;
        let request = http::read_request(input, mode.request_limit())?;
        let method = request.method.as_str();
        let path = request.path.as_str();
        *api = path == "/upload" || path.starts_with("/api/");
        request.check_origin(ipv4(input.get_ref().socket.local_addr()?)?)?;
        if matches!(method, "GET" | "HEAD")
            && (path == "/favicon.ico" || path.starts_with("/apple-touch-icon"))
        {
            return Ok(Reply::Empty);
        }
        self.pairing()?.authenticate(ip, &request)?;
        self.touch();
        match (method, path) {
            ("GET", "/") => Ok(Reply::Page(template::render(
                mode,
                &self.config.device_name,
            )?)),
            ("POST", "/upload") => Reply::json(
                serde_json::to_vec(&self.upload(&request, input)?),
                META_LIMIT,
            ),
            ("GET", "/api/meta" | "/api/peer/meta") => {
                Reply::json(serde_json::to_vec(&self.metadata()?), META_LIMIT)
            }
            ("GET", "/api/pull/saves.zip" | "/api/pull-saves") => {
                if mode != TransferMode::Save {
                    return Err(LanError::Forbidden);
                }
                let slot = self.pull_slot()?;
                Reply::download(
                    slot,
                    SAVE_BUNDLE,
                    self.storage.export_saves()?.checked(mode)?,
                )
            }
            ("GET", "/api/peer/mods") => {
                if mode != TransferMode::Mod {
                    return Err(LanError::Forbidden);
                }
                let _slot = self.pull_slot()?;
                let list = ModList {
                    ok: true,
                    device_name: self.config.device_name.clone(),
                    platform: self.config.platform.clone(),
                    mods: self.mods()?,
                    error: String::new(),
                };
                Reply::json(serde_json::to_vec(&list), LIST_LIMIT)
            }
            ("GET", "/api/peer/mods/download") => {
                if mode != TransferMode::Mod {
                    return Err(LanError::Forbidden);
                }
                let name = request
                    .name
                    .as_deref()
                    .filter(|name| safe_mod_name(name))
                    .ok_or(LanError::Invalid)?;
                let slot = self.pull_slot()?;
                Reply::download(slot, name, self.storage.export_mod(name)?.checked(mode)?)
            }
            (
                _,
                "/"
                | "/upload"
                | "/api/meta"
                | "/api/peer/meta"
                | "/api/pull/saves.zip"
                | "/api/pull-saves"
                | "/api/peer/mods"
                | "/api/peer/mods/download",
            ) => Err(LanError::Method),
            _ => Err(LanError::NotFound),
        }
    }

    fn handle(&self, mut socket: &TcpStream, ip: Ipv4Addr) -> Result<()> {
        socket.set_write_timeout(Some(IO_TIMEOUT))?;
        socket.set_nodelay(true)?;
        let mut input = BufReader::new(TimedStream {
            socket,
            deadline: Instant::now() + self.config.header_timeout,
            cancelled: Some(&self.stopping),
        });
        let mut api = false;
        match self.prepare(&mut input, ip, &mut api) {
            Ok(reply) => reply.write(socket, self),
            Err(error) if !self.stopping() => {
                if error == LanError::Pairing && !ip.is_loopback() {
                    thread::sleep(Duration::from_millis(500));
                }
                if error.status() >= 500 {
                    self.record(error)?;
                }
                http::reject(&mut socket, error, api)?;
                drain(socket, 250)
            }
            Err(error) => Err(error),
        }
    }
}

enum Reply<'a> {
    Empty,
    Page(template::Page),
    Json(Vec<u8>),
    Download {
        headers: String,
        file: Download<'a>,
        _slot: PullSlot<'a>,
    },
}

impl<'a> Reply<'a> {
    fn json(data: serde_json::Result<Vec<u8>>, limit: u64) -> Result<Self> {
        let bytes = data.map_err(|_| LanError::Invalid)?;
        if bytes.len() as u64 > limit {
            return Err(LanError::TooLarge);
        }
        Ok(Self::Json(bytes))
    }

    fn download(slot: PullSlot<'a>, name: &str, file: Download<'a>) -> Result<Self> {
        let headers = http::binary_headers(name, file.length)?;
        Ok(Self::Download {
            headers,
            file,
            _slot: slot,
        })
    }

    fn write(self, mut socket: &TcpStream, shared: &Shared) -> Result<()> {
        match self {
            Self::Empty => http::respond(&mut socket, 204, "", &[], ""),
            Self::Page(page) => http::respond(
                &mut socket,
                200,
                "text/html; charset=utf-8",
                page.html.as_bytes(),
                &page.csp,
            ),
            Self::Json(data) => http::respond(&mut socket, 200, JSON, &data, ""),
            Self::Download {
                headers,
                file,
                _slot,
            } => {
                let mut out = TimedStream {
                    socket,
                    deadline: Instant::now() + shared.config.mode.timeout(),
                    cancelled: Some(&shared.stopping),
                };
                out.write_all(headers.as_bytes())?;
                let mut reader = file.reader.take(file.length);
                let mut buffer = [0; 65536];
                while reader.limit() > 0 {
                    let read = reader.read(&mut buffer)?;
                    if read == 0 {
                        return Err(LanError::Invalid);
                    }
                    out.write_all(&buffer[..read])?;
                    shared.touch();
                }
                out.flush()?;
                Ok(())
            }
        }
    }
}

fn drain(socket: &TcpStream, millis: u64) -> Result<()> {
    socket.shutdown(Shutdown::Write)?;
    let stream = TimedStream {
        socket,
        deadline: Instant::now() + Duration::from_millis(millis),
        cancelled: None,
    };
    match io::copy(&mut stream.take(4 << 20), &mut io::sink()) {
        Ok(_) => Ok(()),
        Err(error)
            if matches!(
                error.kind(),
                ErrorKind::TimedOut | ErrorKind::WouldBlock | ErrorKind::ConnectionReset
            ) =>
        {
            Ok(())
        }
        Err(error) => Err(error.into()),
    }
}

pub struct LanSaveUploadServer {
    addr: SocketAddrV4,
    shared: Arc<Shared>,
    supervisor: Option<JoinHandle<Result<()>>>,
}

impl LanSaveUploadServer {
    pub fn bind(
        addr: SocketAddrV4,
        config: ServerConfig,
        storage: Arc<dyn TransferStorage>,
    ) -> Result<Self> {
        if !allowed(*addr.ip(), true) {
            return Err(LanError::Forbidden);
        }
        Self::start(TcpListener::bind(addr)?, config, storage)
    }

    pub fn bind_preferred(
        candidates: &[Candidate],
        config: ServerConfig,
        storage: Arc<dyn TransferStorage>,
    ) -> Result<Self> {
        for ip in candidates
            .iter()
            .map(|candidate| candidate.ip)
            .filter(Ipv4Addr::is_private)
            .chain([Ipv4Addr::LOCALHOST])
        {
            for port in (18080..=18120).chain([0]) {
                match TcpListener::bind((ip, port)) {
                    Ok(listener) => return Self::start(listener, config, storage),
                    Err(error) if error.kind() == ErrorKind::AddrInUse => continue,
                    Err(error) if error.kind() == ErrorKind::AddrNotAvailable => break,
                    Err(error) => return Err(error.into()),
                }
            }
        }
        Err(LanError::Io(ErrorKind::AddrNotAvailable))
    }

    fn start(
        listener: TcpListener,
        mut config: ServerConfig,
        storage: Arc<dyn TransferStorage>,
    ) -> Result<Self> {
        listener.set_nonblocking(true)?;
        let addr = ipv4(listener.local_addr()?)?;
        config.header_timeout = config
            .header_timeout
            .clamp(Duration::from_millis(10), IO_TIMEOUT);
        config.idle_timeout = config.idle_timeout.max(Duration::from_secs(1));
        config.platform = platform(&config.platform).into();
        config.device_name = device_name(&config.device_name, &config.platform, "");
        config.version = label(&config.version, 24);
        let pairing = Pairing {
            pin: new_pin()?,
            issued: Instant::now(),
            consecutive: 0,
            failures: AuthFailureTracker::default(),
        };
        let shared = Arc::new(Shared {
            config,
            storage,
            pairing: Mutex::new(pairing),
            stopping: AtomicBool::new(false),
            pulls: AtomicUsize::new(0),
            start: Instant::now(),
            activity_ms: AtomicU64::new(0),
            last_error: Mutex::new(None),
        });
        let state = shared.clone();
        let supervisor = thread::Builder::new()
            .name("lan-accept".into())
            .spawn(move || serve(listener, state))?;
        Ok(Self {
            addr,
            shared,
            supervisor: Some(supervisor),
        })
    }

    pub fn local_addr(&self) -> SocketAddrV4 {
        self.addr
    }

    pub fn is_running(&self) -> bool {
        !self.shared.stopping()
            && self
                .supervisor
                .as_ref()
                .is_some_and(|worker| !worker.is_finished())
    }

    pub fn pairing_pin(&self) -> Result<String> {
        let state = self.shared.pairing()?;
        if !self.is_running() || state.expired() || state.pin.is_empty() {
            return Err(LanError::Pairing);
        }
        Ok(state.pin.clone())
    }

    pub fn take_error(&self) -> Result<Option<LanError>> {
        Ok(self
            .shared
            .last_error
            .lock()
            .map_err(|_| LanError::Worker)?
            .take())
    }

    pub fn shutdown(&mut self) -> Result<()> {
        self.shared.stopping.store(true, Ordering::Release);
        if let Some(worker) = self.supervisor.take() {
            worker.thread().unpark();
            worker.join().map_err(|_| LanError::Worker)??;
        }
        Ok(())
    }
}

impl Drop for LanSaveUploadServer {
    fn drop(&mut self) {
        if let Err(error) = self.shutdown() {
            eprintln!("LAN shutdown: {error}");
        }
    }
}

struct Worker {
    ip: Ipv4Addr,
    socket: TcpStream,
    task: JoinHandle<Result<()>>,
}

fn serve(listener: TcpListener, shared: Arc<Shared>) -> Result<()> {
    let mut workers = Vec::<Worker>::new();
    let outcome = accept_loop(&listener, &shared, &mut workers);
    shared.stopping.store(true, Ordering::Release);
    drop(listener);
    let mut result = outcome;
    for worker in &workers {
        if let Err(error) = worker.socket.shutdown(Shutdown::Both) {
            if error.kind() != ErrorKind::NotConnected {
                result = Err(error.into());
            }
        }
    }
    for worker in workers {
        match worker.task.join() {
            Ok(Ok(())) => {}
            Ok(Err(
                LanError::Io(
                    ErrorKind::NotConnected
                    | ErrorKind::BrokenPipe
                    | ErrorKind::ConnectionAborted
                    | ErrorKind::ConnectionReset,
                )
                | LanError::Invalid
                | LanError::Busy
                | LanError::Timeout,
            )) => {}
            Ok(Err(error)) => result = Err(error),
            Err(_) => result = Err(LanError::Worker),
        }
    }
    result
}

fn accept_loop(
    listener: &TcpListener,
    shared: &Arc<Shared>,
    workers: &mut Vec<Worker>,
) -> Result<()> {
    while !shared.stopping() {
        let idle = shared
            .now()
            .saturating_sub(shared.activity_ms.load(Ordering::Relaxed));
        if Duration::from_millis(idle) >= shared.config.idle_timeout {
            break;
        }
        for index in (0..workers.len()).rev() {
            if workers[index].task.is_finished() {
                let worker = workers.swap_remove(index);
                if let Err(error) = worker.task.join().map_err(|_| LanError::Worker)? {
                    shared.record(error)?;
                }
            }
        }
        let (mut socket, remote) = match listener.accept() {
            Err(error) if error.kind() == ErrorKind::WouldBlock => {
                thread::park_timeout(Duration::from_millis(5));
                continue;
            }
            result => result?,
        };
        socket.set_nonblocking(false)?;
        let ip = *ipv4(remote)?.ip();
        let retry = shared.pairing()?.failures.remaining_lockout_ms(ip);
        let reject = if !allowed(ip, true) {
            Some(LanError::Forbidden)
        } else if retry > 0 {
            Some(LanError::Locked(retry))
        } else if workers.len() >= 8 || workers.iter().filter(|worker| worker.ip == ip).count() >= 3
        {
            Some(LanError::Busy)
        } else {
            None
        };
        if let Some(error) = reject {
            socket.set_write_timeout(Some(Duration::from_secs(1)))?;
            if let Err(failure) =
                http::reject(&mut socket, error, false).and_then(|()| drain(&socket, 50))
            {
                shared.record(failure)?;
            }
            continue;
        }
        let state = shared.clone();
        let control = socket.try_clone()?;
        let task = thread::Builder::new()
            .name("lan-transfer".into())
            .spawn(move || state.handle(&socket, ip))?;
        workers.push(Worker {
            ip,
            socket: control,
            task,
        });
    }
    Ok(())
}
