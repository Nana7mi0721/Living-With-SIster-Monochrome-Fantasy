//! Retail WOLF RPG `.sav` decoding for file versions 140, 141, and 142.

use crate::contracts::MAX_SAVE_BYTES;
use crate::model::*;
use encoding_rs::SHIFT_JIS;

pub const MAX_DB_CELLS: usize = 500_000;
pub(super) const CRYPT_START: usize = 0x14;
const START_BYTE: u8 = 0x19;
const END_BYTE: u8 = 0x19;
const MAX_COUNT: usize = 1_000_000;
const MAX_BITMAP_WORDS: usize = 65_536;
const MAX_PICTURES: usize = 0x7fff;

pub(crate) fn decrypt(raw: &[u8]) -> crate::Result<Vec<u8>> {
    if raw.len() <= CRYPT_START {
        return Err(crate::Error::Invalid("WOLF payload too small"));
    }
    let mut buffer = raw.to_vec();
    let seeds = [buffer[0], buffer[3], buffer[9]];
    for (seed, step) in seeds.into_iter().zip([1usize, 2, 5]) {
        let mut state = seed as u32;
        let mut offset = CRYPT_START;
        while offset < buffer.len() {
            state = state.wrapping_mul(214013).wrapping_add(2531011);
            buffer[offset] ^= (((state >> 16) & 0x7fff) >> 12) as u8;
            offset += step;
        }
    }
    Ok(buffer)
}

struct Reader<'a> {
    bytes: &'a [u8],
    position: usize,
    utf8: bool,
}

impl<'a> Reader<'a> {
    fn new(bytes: &'a [u8], position: usize, utf8: bool) -> Self {
        Self {
            bytes,
            position,
            utf8,
        }
    }

    fn take(&mut self, length: usize) -> crate::Result<&'a [u8]> {
        let end = self
            .position
            .checked_add(length)
            .ok_or(crate::Error::Bounds("WOLF field"))?;
        let value = self
            .bytes
            .get(self.position..end)
            .ok_or(crate::Error::Invalid("truncated WOLF field"))?;
        self.position = end;
        Ok(value)
    }

    fn u8(&mut self) -> crate::Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn u16(&mut self) -> crate::Result<u16> {
        Ok(u16::from_le_bytes(
            self.take(2)?.try_into().expect("checked"),
        ))
    }
    fn u32(&mut self) -> crate::Result<u32> {
        Ok(u32::from_le_bytes(
            self.take(4)?.try_into().expect("checked"),
        ))
    }
    fn i32(&mut self) -> crate::Result<i32> {
        Ok(self.u32()? as i32)
    }
    fn remaining(&self) -> usize {
        self.bytes.len().saturating_sub(self.position)
    }

    fn mem_data(&mut self, width: usize) -> crate::Result<Vec<u8>> {
        let length = match width {
            2 => self.u16()? as usize,
            4 => self.u32()? as usize,
            _ => return Err(crate::Error::Invalid("WOLF memdata width")),
        };
        if length > MAX_SAVE_BYTES || length > self.remaining() {
            return Err(crate::Error::Bounds("WOLF memdata"));
        }
        Ok(self.take(length)?.to_vec())
    }

    fn string(&mut self, width: usize) -> crate::Result<String> {
        let mut bytes = self.mem_data(width)?;
        if bytes.last() == Some(&0) {
            bytes.pop();
        }
        if self.utf8 {
            Ok(String::from_utf8_lossy(&bytes).into_owned())
        } else {
            Ok(SHIFT_JIS.decode(&bytes).0.into_owned())
        }
    }
}

fn count(reader: &mut Reader<'_>, max: usize, minimum_bytes: usize) -> crate::Result<usize> {
    let raw = reader.u32()?;
    let value = if raw as i32 > 0 { raw as usize } else { 0 };
    if value > max || value > reader.remaining() / minimum_bytes.max(1) {
        return Err(crate::Error::Bounds("WOLF collection"));
    }
    Ok(value)
}

fn skip_object(reader: &mut Reader<'_>) -> crate::Result<()> {
    for _ in 0..4 {
        reader.u32()?;
    }
    reader.u8()?;
    reader.u32()?;
    reader.mem_data(2)?;
    for _ in 0..4 {
        reader.u16()?;
    }
    reader.u8()?;
    reader.u8()?;
    for _ in 0..2 {
        for _ in 0..6 {
            reader.u8()?;
        }
        let sub_count = count(reader, 100_000, 3)?;
        for _ in 0..sub_count {
            reader.u8()?;
            let u32_count = reader.u8()? as usize;
            if u32_count > reader.remaining() / 4 {
                return Err(crate::Error::Bounds("WOLF object"));
            }
            for _ in 0..u32_count {
                reader.u32()?;
            }
            let u8_count = reader.u8()? as usize;
            if u8_count > reader.remaining() {
                return Err(crate::Error::Bounds("WOLF object"));
            }
            for _ in 0..u8_count {
                reader.u8()?;
            }
        }
    }
    for _ in 0..6 {
        reader.u16()?;
    }
    for _ in 0..3 {
        reader.u8()?;
    }
    let c1 = reader.u32()?;
    if c1 < 0x8000_0000 {
        let c1 = c1 as usize;
        if c1 > MAX_COUNT || c1 > reader.remaining() / 4 {
            return Err(crate::Error::Bounds("WOLF object"));
        }
        for _ in 0..c1 {
            reader.u32()?;
        }
    }
    reader.u8()?;
    reader.u8()?;
    for _ in 0..4 {
        reader.u32()?;
    }
    reader.u32()?;
    for _ in 0..3 {
        reader.u32()?;
    }
    let string_count = reader.u16()? as usize & 0x7fff;
    if string_count > MAX_COUNT || string_count > reader.remaining() / 2 {
        return Err(crate::Error::Bounds("WOLF object"));
    }
    for _ in 0..string_count {
        reader.mem_data(2)?;
    }
    reader.u32()?;
    reader.u8()?;
    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    Ok(())
}

fn picture_text(bytes: &[u8], utf8: bool) -> String {
    let bytes = bytes.split(|byte| *byte == 0).next().unwrap_or(bytes);
    if utf8 {
        String::from_utf8_lossy(bytes).into_owned()
    } else {
        SHIFT_JIS.decode(bytes).0.into_owned()
    }
}

fn is_safe_asset_path(path: &str) -> bool {
    if path.is_empty()
        || path.chars().any(char::is_control)
        || path.starts_with('/')
        || path.starts_with('\\')
        || path.contains(':')
    {
        return false;
    }
    path.split(['/', '\\'])
        .all(|segment| {
            segment != ".."
                && (segment.is_empty()
                    || segment == "."
                    || (!segment.ends_with(' ') && !segment.ends_with('.')))
        })
}

pub fn import_bytes(
    raw: &[u8],
    _slot: i32,
    reject_bad_checksum: bool,
) -> crate::Result<(SaveState, u16, bool)> {
    if raw.len() <= CRYPT_START {
        return Err(crate::Error::Invalid("WOLF payload too small"));
    }
    if raw.len() > MAX_SAVE_BYTES {
        return Err(crate::Error::Limit(MAX_SAVE_BYTES));
    }
    let decrypted = decrypt(raw)?;
    if decrypted[CRYPT_START] != START_BYTE {
        return Err(crate::Error::Invalid("WOLF start marker"));
    }
    let stored_checksum = raw[2];
    let computed_checksum = decrypted[CRYPT_START..]
        .iter()
        .fold(0u8, |sum, byte| sum.wrapping_add(*byte));
    let checksum_ok = stored_checksum == computed_checksum;
    if reject_bad_checksum && !checksum_ok {
        return Err(crate::Error::Checksum);
    }

    let mut reader = Reader::new(&decrypted, CRYPT_START + 1, raw[6] == 0x55);
    let _save_name = reader.string(2)?;
    let version = reader.u16()?;
    if !(0x8c..=0x8e).contains(&version) {
        return Err(crate::Error::Invalid("WOLF version"));
    }

    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    let map_width = reader.u32()?;
    let map_height = reader.u32()?;
    let sentinel = reader.u32()?;
    if sentinel != u32::MAX {
        reader.position = reader.position.saturating_sub(4);
        let cells = (map_width as u64)
            .checked_mul(map_height as u64)
            .and_then(|value| value.checked_mul(3))
            .ok_or(crate::Error::Bounds("WOLF map cells"))?;
        if cells > reader.remaining() as u64 / 4 || cells > MAX_COUNT as u64 {
            return Err(crate::Error::Bounds("WOLF map cells"));
        }
        for _ in 0..cells {
            reader.u32()?;
        }
    }
    let _chip_image = reader.string(4)?;
    for _ in 0..31 {
        reader.mem_data(4)?;
    }
    let bitmap_count = count(&mut reader, MAX_BITMAP_WORDS, 4)?;
    let mut bitmap_words = Vec::with_capacity(bitmap_count);
    for _ in 0..bitmap_count {
        bitmap_words.push(reader.u32()?);
    }
    let object_count = count(&mut reader, 100_000, 64)?;
    for _ in 0..object_count {
        skip_object(&mut reader)?;
    }
    for _ in 0..11 {
        reader.u32()?;
    }
    let vars3_count = count(&mut reader, MAX_COUNT, 4)?;
    for _ in 0..vars3_count {
        reader.u32()?;
    }

    reader.u8()?;
    reader.u8()?;
    let mut part2_vars = [0u32; 19];
    for value in &mut part2_vars {
        *value = reader.u32()?;
    }
    let play_frames = (part2_vars[0] as u64)
        .saturating_mul(60)
        .min(i64::MAX as u64) as i64;
    let sys_vars = part2_vars[6..19]
        .iter()
        .map(|value| *value as i32)
        .collect::<Vec<_>>();
    for _ in 0..3 {
        reader.u16()?;
    }
    reader.u32()?;
    for _ in 0..3 {
        reader.u16()?;
    }
    for _ in 0..9 {
        reader.u32()?;
    }
    reader.u8()?;
    reader.u16()?;
    reader.u32()?;
    reader.u32()?;
    for _ in 0..4 {
        reader.u16()?;
    }
    for _ in 0..3 {
        reader.u32()?;
    }
    reader.u8()?;
    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    reader.u32()?;
    reader.u8()?;
    let c1 = count(&mut reader, 100_000, 1)?;
    for _ in 0..c1 {
        reader.mem_data(4)?;
    }
    let c2 = count(&mut reader, 100_000, 4)?;
    for _ in 0..c2 {
        reader.u32()?;
    }
    for _ in 0..5 {
        reader.u32()?;
    }
    for _ in 0..6 {
        reader.u32()?;
    }
    reader.u16()?;
    reader.mem_data(2)?;
    reader.mem_data(2)?;
    reader.u32()?;
    for _ in 0..3 {
        reader.u32()?;
    }
    let bgm_file = reader.string(2)?;
    if !bgm_file.is_empty() && !is_safe_asset_path(&bgm_file) {
        return Err(crate::Error::Invalid("unsafe WOLF BGM path"));
    }
    let bgm_volume = (reader.i32()?).clamp(0, 100);
    let mut bgm_tempo = reader.i32()?;
    let bgm_loop = reader.i32()?.max(0);
    if bgm_tempo <= 0 {
        bgm_tempo = 100;
    }
    let bgs_file = reader.string(2)?;
    if !bgs_file.is_empty() && !is_safe_asset_path(&bgs_file) {
        return Err(crate::Error::Invalid("unsafe WOLF BGS path"));
    }
    let bgs_volume = reader.i32()?.clamp(0, 100);
    let mut bgs_tempo = reader.i32()?;
    let bgs_loop = reader.i32()?.max(0);
    if bgs_tempo <= 0 {
        bgs_tempo = 100;
    }
    reader.mem_data(2)?;
    reader.mem_data(2)?;
    reader.u8()?;
    reader.u8()?;
    for _ in 0..3 {
        reader.mem_data(2)?;
    }
    for _ in 0..5 {
        reader.u32()?;
    }
    for _ in 0..2 {
        reader.u32()?;
    }
    for _ in 0..2 {
        reader.u32()?;
    }
    for _ in 0..4 {
        reader.u32()?;
    }
    reader.u8()?;
    reader.u8()?;
    for _ in 0..4 {
        reader.u32()?;
    }
    for _ in 0..24 {
        reader.u32()?;
    }
    for _ in 0..4 {
        reader.u32()?;
    }
    reader.mem_data(4)?;
    let mds2_count = count(&mut reader, 100_000, 4)?;
    for _ in 0..mds2_count {
        reader.mem_data(4)?;
    }

    let part2_trailer = if version >= 0x8d {
        Some(
            reader
                .take(if version >= 0x8e { 276 } else { 272 })?
                .to_vec(),
        )
    } else {
        None
    };

    reader.u32()?;
    let group_count = count(&mut reader, 100_000, 1)?;
    let mut self_vars = Vec::new();
    for group in 0..group_count {
        let event_count = count(&mut reader, 100_000, 1)?;
        for event in 0..event_count {
            let per = reader.u8()? as usize;
            if per > reader.remaining() / 4 {
                return Err(crate::Error::Bounds("WOLF self variables"));
            }
            let mut nums = vec![0; per];
            let mut any = false;
            for value in &mut nums {
                *value = reader.i32()?;
                any |= *value != 0;
            }
            if any {
                self_vars.push(EventSelfVars {
                    id: (group * 100_000 + event) as i32,
                    nums,
                    ..Default::default()
                });
            }
        }
    }
    let row_count = count(&mut reader, 100_000, 4)?;
    let mut vars = vec![0i32; 800];
    for row in 0..row_count {
        let columns = count(&mut reader, MAX_COUNT, 4)?;
        for column in 0..columns {
            let value = reader.i32()?;
            if row == 0 && column < vars.len() {
                vars[column] = value;
            }
        }
    }
    let string_count = count(&mut reader, 800, 4)?;
    let mut str_vars = Vec::with_capacity(string_count);
    for _ in 0..string_count {
        str_vars.push(reader.string(4)?);
    }
    let common_num_count = count(&mut reader, 100_000, 1)?;
    for _ in 0..common_num_count {
        let length = reader.u8()? as usize;
        if length > reader.remaining() / 4 {
            return Err(crate::Error::Bounds("WOLF common self"));
        }
        for _ in 0..length {
            reader.i32()?;
        }
    }
    let common_string_count = count(&mut reader, 100_000, 1)?;
    for _ in 0..common_string_count {
        let length = reader.u8()? as usize;
        if length > reader.remaining() / 4 {
            return Err(crate::Error::Bounds("WOLF common self"));
        }
        for _ in 0..length {
            reader.mem_data(4)?;
        }
    }

    skip_object(&mut reader)?;
    let p4_count = count(&mut reader, 100_000, 64)?;
    for _ in 0..p4_count {
        skip_object(&mut reader)?;
    }
    reader.u8()?;
    reader.u8()?;
    let p4_vars2 = count(&mut reader, MAX_COUNT, 4)?;
    for _ in 0..p4_vars2 {
        reader.u32()?;
    }
    let p4_vars3 = count(&mut reader, MAX_COUNT, 8)?;
    for _ in 0..p4_vars3 {
        reader.take(8)?;
    }

    let picture_count = reader.u16()? as usize;
    if picture_count > MAX_PICTURES {
        return Err(crate::Error::Bounds("WOLF pictures"));
    }
    let mut pictures = Vec::with_capacity(picture_count);
    for _ in 0..picture_count {
        let number = reader.u32()? as i32;
        reader.u8()?;
        reader.u8()?;
        let anchor = reader.u16()? as i32;
        let is_text = reader.u8()? == 1;
        let is_window = reader.u8()? == 1;
        let raw_name = reader.mem_data(2)?;
        let name = picture_text(&raw_name, reader.utf8);
        if !is_text && !name.is_empty() && !is_safe_asset_path(&name) {
            return Err(crate::Error::Invalid("unsafe WOLF picture path"));
        }
        let mut values = [0i32; 12];
        for value in &mut values {
            *value = reader.i32()?;
        }
        let tone_r = reader.i32()?;
        let tone_g = reader.i32()?;
        let tone_b = reader.i32()?;
        for _ in 0..3 {
            reader.u32()?;
        }
        for _ in 0..18 {
            reader.u32()?;
        }
        for _ in 0..3 {
            reader.u8()?;
        }
        for _ in 0..4 {
            reader.u32()?;
        }
        for _ in 0..4 {
            reader.u32()?;
        }
        for _ in 0..4 {
            reader.u32()?;
        }
        for _ in 0..5 {
            reader.u32()?;
        }
        for _ in 0..6 {
            reader.u32()?;
        }
        for _ in 0..6 {
            reader.u32()?;
        }
        for _ in 0..3 {
            reader.u32()?;
        }
        for _ in 0..21 {
            reader.u32()?;
        }
        for _ in 0..5 {
            reader.u32()?;
        }
        let sub_count = count(&mut reader, 100_000, 4)?;
        for _ in 0..sub_count {
            let sub_len = count(&mut reader, 100_000, 4)?;
            for _ in 0..sub_len {
                reader.u32()?;
            }
        }
        for _ in 0..7 {
            reader.u32()?;
        }
        let scale_x = values[9];
        let scale_y = values[10];
        let mut args = vec![
            0, values[2], values[3], values[4], values[5], values[0], values[1], scale_x, 0,
        ];
        if scale_y != 0 && scale_y != scale_x || tone_r != 0 || tone_g != 0 || tone_b != 0 {
            let tone = |value: i32| {
                (100.0 + value as f64 * 100.0 / 255.0)
                    .round()
                    .clamp(0.0, 200.0) as i32
            };
            args = vec![
                0,
                values[2],
                values[3],
                values[4],
                values[5],
                values[0],
                values[1],
                scale_x,
                0,
                0,
                if tone_r != 0 || tone_g != 0 || tone_b != 0 {
                    0x0200_0000
                } else {
                    0
                },
                0,
                0,
                tone(tone_r),
                tone(tone_g),
                tone(tone_b),
                if scale_y != 0 { scale_y } else { scale_x },
            ];
        }
        pictures.push(SavedPicture {
            number,
            kind: if is_text {
                2
            } else if is_window {
                4
            } else {
                0
            },
            action: 0,
            file: if is_text { String::new() } else { name.clone() },
            text: if is_text {
                picture_text(&raw_name, reader.utf8)
            } else {
                String::new()
            },
            args,
            anchor,
            ..Default::default()
        });
    }

    reader.u8()?;
    let type_count = count(&mut reader, 100_000, 8)?;
    let mut overlays = SavedDbOverlays::default();
    let mut total_db_cells = 0usize;
    for table in 0..type_count {
        let unknown = reader.i32()?;
        let field_count = if unknown <= -1 {
            if unknown <= -2 {
                reader.i32()?;
            }
            reader.u32()? as usize
        } else {
            unknown.max(0) as usize
        };
        if field_count > MAX_COUNT || field_count > reader.remaining() / 4 {
            return Err(crate::Error::Bounds("WOLF database fields"));
        }
        let mut config = Vec::with_capacity(field_count);
        for _ in 0..field_count {
            config.push(reader.u32()?);
        }
        let row_count = reader.u32()? as usize;
        if row_count > 100_000
            || field_count > 0
                && row_count > reader.remaining() / field_count.saturating_mul(4).max(1)
        {
            return Err(crate::Error::Bounds("WOLF database rows"));
        }
        let table_cells = row_count
            .checked_mul(field_count)
            .ok_or(crate::Error::Bounds("WOLF database cells"))?;
        total_db_cells = total_db_cells
            .checked_add(table_cells)
            .ok_or(crate::Error::Bounds("WOLF database cells"))?;
        if total_db_cells > MAX_DB_CELLS {
            return Err(crate::Error::Bounds("WOLF database cells"));
        }
        overlays.row_counts.push(SavedDbRowCount {
            c: 0,
            t: table as i32,
            n: row_count as i32,
        });
        for row in 0..row_count {
            for (column, kind) in config.iter().enumerate() {
                if *kind < 2000 {
                    overlays.nums.push(SavedDbNumCell {
                        c: 0,
                        t: table as i32,
                        r: row as i32,
                        k: column as i32,
                        v: reader.i32()?,
                    });
                }
            }
            for (column, kind) in config.iter().enumerate() {
                if *kind >= 2000 {
                    overlays.texts.push(SavedDbTextCell {
                        c: 0,
                        t: table as i32,
                        r: row as i32,
                        k: column as i32,
                        v: reader.string(4)?,
                    });
                }
            }
        }
    }
    if overlays.row_counts.iter().all(|row| row.n == 0)
        && overlays.nums.is_empty()
        && overlays.texts.is_empty()
    {
        overlays = SavedDbOverlays::default();
    }

    let p7 = reader.u8()?;
    if p7 == 1 {
        let p7_count = count(&mut reader, 100_000, 2)?;
        for _ in 0..p7_count {
            let tag = reader.u8()?;
            if tag < 0xfa {
                reader.u8()?;
            } else {
                reader.u32()?;
            }
        }
    }
    if reader.u8()? != END_BYTE || reader.remaining() != 0 {
        return Err(crate::Error::Invalid("WOLF trailing data"));
    }

    let mut audio = Vec::new();
    if !bgm_file.is_empty() {
        audio.push(SavedAudio {
            channel: 0,
            file: bgm_file,
            volume: if bgm_volume == 0 { 100 } else { bgm_volume },
            loop_: true,
            loop_point: bgm_loop,
            tempo: bgm_tempo,
            ..Default::default()
        });
    }
    if !bgs_file.is_empty() {
        audio.push(SavedAudio {
            channel: 1,
            file: bgs_file,
            volume: if bgs_volume == 0 { 100 } else { bgs_volume },
            loop_: true,
            loop_point: bgs_loop,
            tempo: bgs_tempo,
            ..Default::default()
        });
    }
    let mut state = SaveState {
        play_frames,
        vars,
        str_vars,
        sys_vars,
        self_vars,
        audio,
        pictures,
        part1_bitmap_words: (!bitmap_words.is_empty()).then_some(bitmap_words),
        part2_trailer_base64: part2_trailer.map(|bytes| base64_encode(&bytes)),
        ..SaveState::default()
    };
    state.map_id = 0;
    state.db_overlays = (!overlays.row_counts.is_empty()
        || !overlays.nums.is_empty()
        || !overlays.texts.is_empty())
    .then_some(overlays);
    Ok((state, version, checksum_ok))
}

fn base64_encode(bytes: &[u8]) -> String {
    const CHARS: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut output = String::new();
    for chunk in bytes.chunks(3) {
        let value = (chunk[0] as u32) << 16
            | (chunk.get(1).copied().unwrap_or(0) as u32) << 8
            | chunk.get(2).copied().unwrap_or(0) as u32;
        output.push(CHARS[(value >> 18 & 63) as usize] as char);
        output.push(CHARS[(value >> 12 & 63) as usize] as char);
        output.push(if chunk.len() > 1 {
            CHARS[(value >> 6 & 63) as usize] as char
        } else {
            '='
        });
        output.push(if chunk.len() > 2 {
            CHARS[(value & 63) as usize] as char
        } else {
            '='
        });
    }
    output
}
