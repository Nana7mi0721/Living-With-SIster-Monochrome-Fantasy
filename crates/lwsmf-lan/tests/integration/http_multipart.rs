use super::Staging;
use lwsmf_lan::http::{
    binary_headers, read_request, read_response, Body, Framing, MAX_HEADER_BYTES,
};
use lwsmf_lan::multipart::{boundary, parse, MAX_FIELD_BYTES};
use lwsmf_lan::storage::{FileInfo, UploadBatch, REGULAR_LIMIT};
use lwsmf_lan::{LanError, Result, TransferMode};
use std::io::{self, Read, Write};

const TYPE: &str = "multipart/form-data; boundary=parts";
const PART: &str =
    "--parts\r\nContent-Disposition: form-data; name=\"files\"; filename=\"a.sav\"\r\n\r\n";

#[test]
fn request_limits_and_header_only_api_credentials() {
    let page = b"GET /?token=sample%2Dtoken HTTP/1.1\r\nHost: local\r\n\r\n";
    assert!(read_request(&mut &page[..], 0)
        .unwrap()
        .authenticated("sample-token"));
    let api =
        b"GET /api/meta?token=sample-token HTTP/1.1\r\nHost: local\r\nCookie: sample-token\r\n\r\n";
    assert!(!read_request(&mut &api[..], 0)
        .unwrap()
        .authenticated("sample-token"));
    let header = b"GET /api/meta HTTP/1.1\r\nHost: local\r\nX-Pairing-Pin: sample-token\r\n\r\n";
    assert!(read_request(&mut &header[..], 0)
        .unwrap()
        .authenticated("sample-token"));
    let long = format!(
        "GET / HTTP/1.1\r\nHost: {}\r\n\r\n",
        "a".repeat(MAX_HEADER_BYTES)
    );
    assert!(matches!(
        read_request(&mut long.as_bytes(), 0),
        Err(LanError::HeaderTooLarge)
    ));
    let huge = b"POST /upload HTTP/1.1\r\nHost: local\r\nContent-Length: 1025\r\n\r\n";
    assert!(matches!(
        read_request(&mut &huge[..], 1024),
        Err(LanError::TooLarge)
    ));
    let mut many = "GET / HTTP/1.1\r\nHost: local\r\n".to_owned();
    for index in 0..64 {
        many.push_str(&format!("key{index}: value\r\n"));
    }
    many.push_str("\r\n");
    assert!(read_request(&mut many.as_bytes(), 0).is_err());
}

#[test]
fn ambiguous_framing_folding_and_malformed_targets_fail_closed() {
    for field in [
        "Content-Length: +1",
        "Content-Length: -1",
        "Content-Length: 1,1",
        "Content-Length : 2",
        "Content-Length: 1\r\ncontent-length: 1",
        "Transfer-Encoding: chunked\r\nContent-Length: 1",
        "Transfer-Encoding: gzip, chunked",
        "Transfer-Encoding: notchunked",
        "Host: extra",
        "Name: value\r\n folded: more",
        "X-Upload-Token: first\r\nx-upload-token: second",
        "Origin: one\r\nOrigin: two",
        "Foo: bar\nX: y",
    ] {
        let request = format!("POST /upload HTTP/1.1\r\nHost: local\r\n{field}\r\n\r\n");
        assert!(read_request(&mut request.as_bytes(), 32).is_err());
    }
    for target in [
        "//host",
        "/../api",
        "/%2f",
        "/?token=a&%74oken=b",
        "/?token=%ZZ",
        "http://host/",
        "/ name",
    ] {
        let request = format!("GET {target} HTTP/1.1\r\nHost: local\r\n\r\n");
        assert!(read_request(&mut request.as_bytes(), 0).is_err());
    }
    for response in [
        "HTTP/1.1 200 OK\r\n\r\n",
        "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n",
        "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n",
    ] {
        assert!(read_response(&mut response.as_bytes(), 5).is_err());
    }
    assert!(binary_headers("bad\r\nname", 0).is_err());
    assert!(binary_headers("名.zip", 12)
        .unwrap()
        .contains("filename*=UTF-8''%E5%90%8D.zip"));
}

#[test]
fn bounded_body_requires_exact_length_and_complete_chunk_terminator() {
    let mut input = &b"abcdiscard"[..];
    let mut bytes = Vec::new();
    Body::new(&mut input, Framing::Length(3), 3)
        .unwrap()
        .read_to_end(&mut bytes)
        .unwrap();
    assert_eq!(bytes, b"abc");
    assert_eq!(input, b"discard");
    assert!(Body::new(&mut input, Framing::Length(10), 10)
        .unwrap()
        .read_to_end(&mut bytes)
        .is_err());
    let mut chunks = &b"1\r\na\r\n2\r\nbc\r\n0\r\n\r\n"[..];
    bytes.clear();
    Body::new(&mut chunks, Framing::Chunked, 3)
        .unwrap()
        .read_to_end(&mut bytes)
        .unwrap();
    assert_eq!(bytes, b"abc");
    for bad in [
        "+1\r\nx\r\n0\r\n\r\n",
        "0\r\nHost: bad\r\n\r\n",
        "1\nx\n0\n\n",
        "1\r\nx\r\n",
        "4\r\nxxxx\r\n0\r\n\r\n",
    ] {
        assert!(Body::new(&mut bad.as_bytes(), Framing::Chunked, 3)
            .unwrap()
            .read_to_end(&mut bytes)
            .is_err());
    }
}

struct ShortReads<'a>(&'a [u8], usize);

impl Read for ShortReads<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        let size = self.1.min(buffer.len());
        self.0.read(&mut buffer[..size])
    }
}

#[test]
fn multipart_preserves_binary_bytes_and_split_delimiter_prefixes() {
    let payload = "PK\x03\x04\r\n--part\r\n--partsX\0\r\r\n---";
    let body = format!("--parts\r\nContent-Disposition: form-data; name=field\r\n\r\nvalue\r\n{PART}{payload}\r\n--parts\r\nContent-Disposition: form-data; filename=\"fallback\"; filename*=UTF-8''%E5%90%8D.zip\r\n\r\nsecond\r\n--parts--\r\n");
    for size in 1..=body.len() {
        let mut batch = Staging::default();
        assert_eq!(
            parse(
                &mut ShortReads(body.as_bytes(), size),
                TYPE,
                TransferMode::Save,
                &mut batch
            ),
            Ok(2)
        );
        assert_eq!(batch.files[0].1, payload.as_bytes());
        assert_eq!(batch.files[1], ("名.zip".into(), b"second".to_vec()));
    }
    assert_eq!(boundary("multipart/form-data; boundary=\"a;b\""), Ok("a;b"));
    assert!(boundary("multipart/form-data; boundary=a; Boundary=b").is_err());
    assert!(boundary(&format!(
        "multipart/form-data; boundary={}",
        "a".repeat(129)
    ))
    .is_err());
}

#[test]
fn malformed_parts_and_unsafe_names_never_commit() {
    for param in [
        "filename=../bad",
        "filename*=UTF-8''..%2Fbad",
        "filename=\"a\\b\"",
        "filename=\"unfinished",
        "filename=one; filename=two",
        "filename=one\r\nContent-Disposition: form-data; filename=two",
    ] {
        let body =
            format!("--parts\r\nContent-Disposition: form-data; {param}\r\n\r\nx\r\n--parts--");
        assert!(parse(
            &mut body.as_bytes(),
            TYPE,
            TransferMode::Save,
            &mut Staging::default()
        )
        .is_err());
    }
    for raw in [format!("{PART}truncated"),format!("{PART}x\r\n--parts--extra"),format!("{}--parts--",format!("{PART}x\r\n").repeat(21)),
        format!("--parts\r\nContent-Disposition: form-data; name=field\r\n\r\n{}\r\n{PART}x\r\n--parts--", "a".repeat(MAX_FIELD_BYTES + 1))] {
        assert!(parse(&mut raw.as_bytes(), TYPE, TransferMode::Save, &mut Staging::default()).is_err());
    }
    let bad_mod = format!("{}fake\r\n--parts--", PART.replace("a.sav", "a.zip"));
    assert!(parse(
        &mut bad_mod.as_bytes(),
        TYPE,
        TransferMode::Mod,
        &mut Staging::default()
    )
    .is_err());
}

struct Sink;

impl UploadBatch for Sink {
    fn open_file(&mut self, _: FileInfo<'_>) -> Result<Box<dyn Write + '_>> {
        Ok(Box::new(io::sink()))
    }
    fn commit(self: Box<Self>) -> Result<()> {
        panic!("invalid uploads must not commit")
    }
}

#[test]
fn oversized_non_zip_stops_after_one_buffer_of_lookahead() {
    let prefix = PART.replace("a.sav", "a.zip");
    let mut body = prefix
        .as_bytes()
        .chain(io::repeat(0).take(REGULAR_LIMIT * 3));
    assert_eq!(
        parse(&mut body, TYPE, TransferMode::Save, &mut Sink),
        Err(LanError::TooLarge)
    );
    let consumed = REGULAR_LIMIT * 3 - body.get_ref().1.limit();
    assert!((REGULAR_LIMIT + 1..=REGULAR_LIMIT + 65536).contains(&consumed));
}
