//! A ZIP directory length is a second ceiling, never an allocation request.

use crate::{common::crc32, Error, Result};
use flate2::{Decompress, FlushDecompress, Status};

pub fn inflate_raw_deflate(
    compressed: &[u8],
    max_output_bytes: usize,
    expected_output_bytes: Option<usize>,
    expected_crc32: Option<u32>,
) -> Result<Vec<u8>> {
    let limit = expected_output_bytes.unwrap_or(max_output_bytes);
    if limit > max_output_bytes {
        return Err(Error::Limit("declared ZIP size"));
    }
    let mut decoder = Decompress::new(false);
    let mut output = Vec::new();
    let mut chunk = [0; 65536];
    loop {
        let start = decoder.total_in() as usize;
        let remaining = limit - output.len();
        let allowed = remaining.saturating_add(1).min(chunk.len());
        let status = decoder
            .decompress(
                &compressed[start..],
                &mut chunk[..allowed],
                FlushDecompress::None,
            )
            .map_err(|_| Error::Invalid("Deflate stream"))?;
        let written = decoder.total_out() as usize - output.len();
        if written > remaining {
            return Err(Error::Limit("inflated ZIP size"));
        }
        output.extend_from_slice(&chunk[..written]);
        if status == Status::StreamEnd {
            break;
        }
        if start == decoder.total_in() as usize && written == 0 {
            return Err(Error::Invalid("truncated Deflate stream"));
        }
    }
    if expected_output_bytes.is_some_and(|size| size != output.len()) {
        return Err(Error::Invalid("ZIP length"));
    }
    if expected_crc32.is_some_and(|expected| crc32(&output) != expected) {
        return Err(Error::Crc);
    }
    Ok(output)
}
