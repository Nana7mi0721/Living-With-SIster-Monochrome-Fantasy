//! One request per connection. Headers, framing and the final delimiter are validated before
//! publication; ambiguous lengths and implicit EOF framing are never accepted.

use crate::protection::{check_origin, decode, encode, sanitize_filename, token_matches};
use crate::storage::UploadResponse;
use crate::{LanError, Result};
use std::collections::HashMap;
use std::io::{self, BufRead, Read, Write};
use std::net::{SocketAddrV4, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

pub const MAX_HEADER_BYTES: usize = 16 * 1024;
pub const IO_TIMEOUT: Duration = Duration::from_secs(15);
pub(crate) const META_LIMIT: u64 = 64 << 10;
pub(crate) const LIST_LIMIT: u64 = 256 << 10;
pub(crate) const ERROR_LIMIT: u64 = 16 << 10;
pub(crate) const JSON: &str = "application/json; charset=utf-8";
type Headers = HashMap<String, String>;

pub(crate) struct TimedStream<'a> {
    pub socket: &'a TcpStream,
    pub deadline: Instant,
    pub cancelled: Option<&'a AtomicBool>,
}

impl TimedStream<'_> {
    fn timeout(&self) -> io::Result<Duration> {
        if self
            .cancelled
            .is_some_and(|flag| flag.load(Ordering::Acquire))
        {
            return Err(io::ErrorKind::ConnectionAborted.into());
        }
        self.deadline
            .checked_duration_since(Instant::now())
            .filter(|left| !left.is_zero())
            .map(|left| left.min(IO_TIMEOUT))
            .ok_or(io::ErrorKind::TimedOut.into())
    }
}

/// Windows may leave a pending recv blocked after shutdown on a duplicate socket. Short
/// cancellation polls share the same idle deadline and never extend the transfer deadline.
impl Read for TimedStream<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let idle = Instant::now() + IO_TIMEOUT;
        loop {
            let mut timeout = self
                .timeout()?
                .min(idle.saturating_duration_since(Instant::now()));
            if timeout.is_zero() {
                return Err(io::ErrorKind::TimedOut.into());
            }
            if self.cancelled.is_some() {
                timeout = timeout.min(Duration::from_millis(200));
            }
            self.socket.set_read_timeout(Some(timeout))?;
            match self.socket.read(buf) {
                Err(error)
                    if matches!(
                        error.kind(),
                        io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut
                    ) =>
                {
                    continue
                }
                result => {
                    self.timeout()?;
                    return result;
                }
            }
        }
    }
}

impl Write for TimedStream<'_> {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        self.socket.set_write_timeout(Some(self.timeout()?))?;
        self.socket.write(buf)
    }
    fn flush(&mut self) -> io::Result<()> {
        self.socket.flush()
    }
}

pub(crate) fn line(input: &mut dyn BufRead, budget: &mut usize) -> Result<String> {
    let mut bytes = Vec::new();
    let count = (&mut *input)
        .take(*budget as u64)
        .read_until(b'\n', &mut bytes)?;
    *budget -= count;
    if !bytes.ends_with(b"\r\n") {
        return Err(if *budget == 0 {
            LanError::HeaderTooLarge
        } else {
            LanError::Invalid
        });
    }
    bytes.truncate(count - 2);
    let text = String::from_utf8(bytes).map_err(|_| LanError::Invalid)?;
    if text
        .chars()
        .any(|character| character.is_control() && character != '\t')
    {
        return Err(LanError::Invalid);
    }
    Ok(text)
}

fn token(text: &str) -> bool {
    !text.is_empty()
        && text
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&byte))
}

pub(crate) fn fields(input: &mut dyn BufRead, mut budget: usize, max: usize) -> Result<Headers> {
    let mut headers = Headers::new();
    loop {
        let field = line(input, &mut budget)?;
        if field.is_empty() {
            return Ok(headers);
        }
        let (name, value) = field.split_once(':').ok_or(LanError::Invalid)?;
        if headers.len() >= max
            || !token(name)
            || headers
                .insert(
                    name.to_ascii_lowercase(),
                    value.trim_matches([' ', '\t']).to_owned(),
                )
                .is_some()
        {
            return Err(LanError::Invalid);
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Framing {
    None,
    Length(u64),
    Chunked,
}

impl Framing {
    pub fn length(self) -> Option<u64> {
        if let Self::Length(length) = self {
            Some(length)
        } else {
            None
        }
    }

    fn parse(headers: &Headers, limit: u64) -> Result<Self> {
        match (
            headers.get("content-length"),
            headers.get("transfer-encoding"),
        ) {
            (None, None) => Ok(Self::None),
            (None, Some(value)) if value.eq_ignore_ascii_case("chunked") => Ok(Self::Chunked),
            (Some(value), None) if value.bytes().all(|byte| byte.is_ascii_digit()) => {
                let length = value.parse().map_err(|_| LanError::Invalid)?;
                if length > limit {
                    Err(LanError::TooLarge)
                } else {
                    Ok(Self::Length(length))
                }
            }
            _ => Err(LanError::Invalid),
        }
    }
}

pub struct Request {
    pub method: String,
    pub path: String,
    pub framing: Framing,
    pub name: Option<String>,
    query_token: Option<String>,
    headers: Headers,
}

impl Request {
    pub fn header(&self, key: &str) -> Option<&str> {
        self.headers
            .get(&key.to_ascii_lowercase())
            .map(String::as_str)
    }

    pub fn check_origin(&self, local: SocketAddrV4) -> Result<()> {
        check_origin(
            local,
            self.header("host").ok_or(LanError::Invalid)?,
            self.header("origin"),
            self.header("sec-fetch-site"),
        )
    }

    pub fn authenticated(&self, expected: &str) -> bool {
        let header = self
            .header("x-upload-token")
            .filter(|value| !value.is_empty())
            .or_else(|| self.header("x-pairing-pin"));
        let provided = if self.path == "/" {
            self.query_token
                .as_deref()
                .filter(|value| !value.is_empty())
                .or(header)
        } else {
            header
        };
        provided.is_some_and(|value| token_matches(expected, value))
    }
}

pub fn read_request(input: &mut dyn BufRead, limit: u64) -> Result<Request> {
    let mut budget = MAX_HEADER_BYTES;
    let first = line(input, &mut budget)?;
    let mut parts = first.split(' ');
    let method = parts.next().ok_or(LanError::Invalid)?;
    let target = parts.next().ok_or(LanError::Invalid)?;
    if !token(method)
        || !target.starts_with('/')
        || !target.bytes().all(|byte| byte.is_ascii_graphic())
        || target.contains('#')
        || parts.next() != Some("HTTP/1.1")
        || parts.next().is_some()
    {
        return Err(LanError::Invalid);
    }
    let (path, query) = target.split_once('?').unwrap_or((target, ""));
    if path.contains(['%', '\\'])
        || path.contains("//")
        || path.split('/').any(|segment| matches!(segment, "." | ".."))
    {
        return Err(LanError::Invalid);
    }
    let mut name = None;
    let mut query_token = None;
    for pair in query.split('&').filter(|pair| !pair.is_empty()) {
        let (key, value) = pair.split_once('=').unwrap_or((pair, ""));
        let slot = match decode(key, true)?.as_str() {
            "token" => &mut query_token,
            "name" => &mut name,
            _ => continue,
        };
        if slot.replace(decode(value, true)?).is_some() {
            return Err(LanError::Invalid);
        }
    }
    let headers = fields(input, budget, 64)?;
    let framing = Framing::parse(&headers, limit)?;
    if headers.get("host").is_none_or(String::is_empty)
        || headers.contains_key("upgrade")
        || headers.contains_key("content-encoding")
        || headers.contains_key("trailer")
        || (matches!(method, "GET" | "HEAD")
            && !matches!(framing, Framing::None | Framing::Length(0)))
    {
        return Err(LanError::Invalid);
    }
    if let (Some(upload), Some(pin)) = (headers.get("x-upload-token"), headers.get("x-pairing-pin"))
    {
        if !upload.is_empty() && !token_matches(upload, pin) {
            return Err(LanError::Invalid);
        }
    }
    Ok(Request {
        method: method.to_owned(),
        path: path.to_owned(),
        framing,
        headers,
        query_token,
        name,
    })
}

pub struct Response {
    pub status: u16,
    pub framing: Framing,
    pub retry_after: Option<u64>,
}

pub fn read_response(input: &mut dyn BufRead, limit: u64) -> Result<Response> {
    let mut budget = MAX_HEADER_BYTES;
    let first = line(input, &mut budget)?;
    let (code, _) = first
        .strip_prefix("HTTP/1.1 ")
        .and_then(|rest| rest.split_once(' '))
        .ok_or(LanError::Invalid)?;
    let status = code.parse::<u16>().map_err(|_| LanError::Invalid)?;
    if code.len() != 3 || !(200..600).contains(&status) {
        return Err(LanError::Invalid);
    }
    let headers = fields(input, budget, 64)?;
    if headers.contains_key("content-encoding") || headers.contains_key("trailer") {
        return Err(LanError::Invalid);
    }
    let framing = Framing::parse(&headers, if status == 200 { limit } else { ERROR_LIMIT })?;
    if (framing == Framing::None && status != 204) || (status == 204 && framing != Framing::None) {
        return Err(LanError::Invalid);
    }
    let retry_after = headers
        .get("retry-after")
        .map(|value| value.parse().map_err(|_| LanError::Invalid))
        .transpose()?;
    Ok(Response {
        status,
        framing,
        retry_after,
    })
}

pub struct Body<'a> {
    input: &'a mut dyn BufRead,
    chunked: bool,
    need_crlf: bool,
    remaining: u64,
    budget: u64,
    window: Instant,
    progress: Option<&'a dyn Fn()>,
    bytes: u64,
}

impl<'a> Body<'a> {
    pub fn new(input: &'a mut dyn BufRead, framing: Framing, limit: u64) -> Result<Self> {
        if framing == Framing::None {
            return Err(LanError::LengthRequired);
        }
        let remaining = framing.length().unwrap_or(0);
        if remaining > limit {
            return Err(LanError::TooLarge);
        }
        Ok(Self {
            input,
            chunked: framing == Framing::Chunked,
            need_crlf: false,
            remaining,
            budget: limit,
            window: Instant::now(),
            progress: None,
            bytes: 0,
        })
    }

    pub(crate) fn watch_upload(&mut self, progress: &'a dyn Fn()) {
        self.progress = Some(progress);
    }

    fn chunk(&mut self) -> io::Result<()> {
        let invalid = io::ErrorKind::InvalidData;
        if self.need_crlf {
            let mut crlf = [0; 2];
            self.input.read_exact(&mut crlf)?;
            if crlf != *b"\r\n" {
                return Err(invalid.into());
            }
        }
        let mut size = Vec::new();
        self.input.take(130).read_until(b'\n', &mut size)?;
        let digits = size.strip_suffix(b"\r\n").ok_or(invalid)?;
        if !digits.iter().all(u8::is_ascii_hexdigit) {
            return Err(invalid.into());
        }
        self.remaining = u64::from_str_radix(std::str::from_utf8(digits).map_err(|_| invalid)?, 16)
            .map_err(|_| invalid)?;
        if self.remaining > self.budget {
            return Err(io::ErrorKind::FileTooLarge.into());
        }
        self.need_crlf = true;
        if self.remaining == 0 {
            let mut end = [0; 2];
            self.input.read_exact(&mut end)?;
            if end != *b"\r\n" {
                return Err(invalid.into());
            }
            self.chunked = false;
        }
        Ok(())
    }
}

impl Read for Body<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        if buffer.is_empty() {
            return Ok(0);
        }
        if self.chunked && self.remaining == 0 {
            self.chunk()?;
        }
        if self.remaining == 0 {
            return Ok(0);
        }
        let size = self.remaining.min(buffer.len() as u64) as usize;
        let read = self.input.read(&mut buffer[..size])?;
        if read == 0 {
            return Err(io::ErrorKind::UnexpectedEof.into());
        }
        self.remaining -= read as u64;
        self.budget -= read as u64;
        if let Some(progress) = self.progress {
            self.bytes += read as u64;
            if self.window.elapsed() >= IO_TIMEOUT {
                if self.bytes < 64 << 10 {
                    return Err(io::ErrorKind::TimedOut.into());
                }
                progress();
                self.window = Instant::now();
                self.bytes = 0;
            }
        }
        Ok(read)
    }
}

fn reason(status: u16) -> &'static str {
    match status {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Content Too Large",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        503 => "Service Unavailable",
        507 => "Insufficient Storage",
        _ => "Internal Server Error",
    }
}

pub(crate) fn head(status: u16, mime: &str, length: u64, extra: &str) -> String {
    let content = if status == 204 {
        String::new()
    } else {
        format!("Content-Type: {mime}\r\nContent-Length: {length}\r\n")
    };
    format!("HTTP/1.1 {status} {}\r\n{content}Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n{extra}Connection: close\r\n\r\n", reason(status))
}

pub fn binary_headers(filename: &str, length: u64) -> Result<String> {
    let name = sanitize_filename(filename)?;
    let ascii: String = name
        .chars()
        .map(|letter| {
            if letter.is_ascii() && letter != ';' {
                letter
            } else {
                '_'
            }
        })
        .collect();
    let disposition = format!(
        "Content-Disposition: attachment; filename=\"{ascii}\"; filename*=UTF-8''{}\r\n",
        encode(&name)
    );
    Ok(head(200, "application/octet-stream", length, &disposition))
}

pub(crate) fn respond(
    out: &mut dyn Write,
    status: u16,
    mime: &str,
    body: &[u8],
    extra: &str,
) -> Result<()> {
    out.write_all(head(status, mime, body.len() as u64, extra).as_bytes())?;
    out.write_all(body)?;
    out.flush()?;
    Ok(())
}

pub(crate) fn reject(out: &mut dyn Write, error: LanError, api: bool) -> Result<()> {
    let status = error.status();
    let extra = match error {
        LanError::Locked(ms) => format!("Retry-After: {}\r\n", ms.div_ceil(1000).max(1)),
        _ => String::new(),
    };
    if api {
        let dto = UploadResponse {
            error: reason(status).to_owned(),
            ..Default::default()
        };
        let body = serde_json::to_vec(&dto).map_err(|_| LanError::Invalid)?;
        respond(out, status, JSON, &body, &extra)
    } else {
        respond(
            out,
            status,
            "text/plain; charset=utf-8",
            reason(status).as_bytes(),
            &extra,
        )
    }
}
