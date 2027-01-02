//! Retail WOLF RPG `.sav` encoder.

use super::importer::CRYPT_START;
use crate::model::*;

const STEAM_VERSION: u16 = 0x8c;
const DLSITE_141: u16 = 0x8d;
const DLSITE_142: u16 = 0x8e;
const MAX_DB_CELLS: usize = 500_000;
const DEFAULT_TITLE_STEAM: &str = "妹相随～黑白世界的缤纷冒险～";
const DEFAULT_TITLE_DLSITE: &str = "妹！せいかつ　～ファンタジー～";
const RETAIL_EXTRA_BANKS: &[&[i32]] = &[
    &[0, 0, 0, 0],
    &[0, 0, 0, 0, 0, 0, 0],
    &[0, 0, 0, 0],
    &[0],
    &[0],
    &[0],
    &[512, 288, 512, 288, 24, 19],
    &[0],
    &[0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
];
const DEFAULT_SYS_VARS: &[i32] = &[1, 8, 2000, 512, 240, 0, 1, 2, 0, 0, 0, 0, 0];

const DEFAULT_BITMAP: &[u32] = &[
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x0000000F, 0x0000000F, 0x0000000F, 0x00000210,
    0x00000200, 0x00000200, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x0000000F, 0x0000000F,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000040, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F,
    0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000000, 0x00000300, 0x00000300,
    0x00000300, 0x00000300, 0x00000300, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000300, 0x00000300, 0x00000300, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x00000000,
    0x00000300, 0x0000000F, 0x00000300, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F,
    0x0000000A, 0x0000000F, 0x0000000C, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F,
    0x00000002, 0x00000000, 0x00000004, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000002, 0x00000000, 0x00000004, 0x00000002, 0x00000004, 0x00000000, 0x0000000E, 0x00000000,
    0x00000000, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x00000000, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
    0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000300, 0x00000300,
    0x00000300, 0x00000300, 0x00000300, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F, 0x0000000F,
    0x00000000, 0x0000000F, 0x00000000, 0x0000000F, 0x0000000F, 0x0000000F, 0x00000000, 0x00000000,
    0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000, 0x00000000,
];

pub fn export_bytes(state: &SaveState, version: u16, title: &str) -> crate::Result<Vec<u8>> {
    export_bytes_with_mode(state, version, title, false)
}

pub fn export_system_bytes(state: &SaveState, version: u16, title: &str) -> crate::Result<Vec<u8>> {
    export_bytes_with_mode(state, version, title, true)
}

fn export_bytes_with_mode(
    state: &SaveState,
    version: u16,
    title: &str,
    is_system: bool,
) -> crate::Result<Vec<u8>> {
    if !(STEAM_VERSION..=DLSITE_142).contains(&version) {
        return Err(crate::Error::Invalid("WOLF version"));
    }
    let mut output = vec![0u8; CRYPT_START];
    output[0] = 0x3a;
    output[3] = 0x71;
    output[6] = 0x55;
    output[9] = 0xc5;
    push_u8(&mut output, 0x19);
    write_string(
        &mut output,
        if title.is_empty() {
            if version >= DLSITE_141 {
                DEFAULT_TITLE_DLSITE
            } else {
                DEFAULT_TITLE_STEAM
            }
        } else {
            title
        },
        2,
    );
    push_u16(&mut output, version);
    write_part1(&mut output, state);
    write_part2(&mut output, state, version);
    write_part3(&mut output, state);
    write_part4(&mut output);
    if is_system {
        push_u16(&mut output, 0);
    } else {
        write_part5(&mut output, state);
    }
    write_var_db(&mut output, state.db_overlays.as_ref())?;
    push_u8(&mut output, 0);
    push_u8(&mut output, 0x19);
    let checksum = output[CRYPT_START..]
        .iter()
        .fold(0u8, |sum, byte| sum.wrapping_add(*byte));
    output[2] = checksum;
    encrypt(&mut output);
    Ok(output)
}

fn write_part1(out: &mut Vec<u8>, state: &SaveState) {
    push_u32(out, 1);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, 64);
    push_u32(out, 36);
    push_u32(out, u32::MAX);
    write_string(out, "MapChip/kiri_project.png", 4);
    for _ in 0..31 {
        write_string(out, "", 4);
    }
    let bitmap = state
        .part1_bitmap_words
        .as_deref()
        .unwrap_or(DEFAULT_BITMAP);
    push_u32(out, bitmap.len() as u32);
    for value in bitmap {
        push_u32(out, *value);
    }
    push_u32(out, 0);
    for value in [0, 0, 0, 0, 100, 100, 0, 0, 0, 0, 100] {
        push_u32(out, value);
    }
    push_u32(out, 0);
}

fn write_part2(out: &mut Vec<u8>, state: &SaveState, version: u16) {
    push_u8(out, 0);
    push_u8(out, 0);
    let seconds = (state.play_frames.max(0) as u64 / 60).min(u32::MAX as u64) as u32;
    let mut vars = [0u32; 19];
    vars[0] = seconds;
    vars[2] = u32::MAX - 2;
    vars[3] = u32::MAX - 2;
    vars[4] = 0x3f80_0000;
    for (index, value) in DEFAULT_SYS_VARS.iter().enumerate() {
        vars[6 + index] = *value as u32;
    }
    for (index, value) in state.sys_vars.iter().take(13).enumerate() {
        vars[6 + index] = *value as u32;
    }
    for value in vars {
        push_u32(out, value);
    }
    push_u16(out, 0);
    push_u16(out, u16::MAX);
    push_u16(out, u16::MAX);
    push_u32(out, 0);
    push_u16(out, 0);
    push_u16(out, u16::MAX);
    push_u16(out, u16::MAX);
    for value in [20, 2, 0, 0, u32::MAX, 0, 0, 0, 255] {
        push_u32(out, value);
    }
    push_u8(out, 0);
    push_u16(out, 2);
    push_u32(out, 14);
    push_u32(out, 8);
    for value in [160u16, 68, 75, 200] {
        push_u16(out, value);
    }
    for value in [120, 1_000_000, 6] {
        push_u32(out, value);
    }
    push_u8(out, 1);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, u32::MAX);
    push_u32(out, 10);
    push_u8(out, 1);
    push_u32(out, 0);
    push_u32(out, 5);
    for _ in 0..5 {
        push_u32(out, u32::MAX);
    }
    for value in [1, 1, 0, 0, 0, 144, 16, 145, 32, 146, 64] {
        push_u32(out, value);
    }
    push_u16(out, 2);
    write_string(out, "", 2);
    write_string(out, "", 2);
    push_u32(out, state.play_frames.max(0).min(u32::MAX as i64) as u32);
    push_u32(out, 60);
    push_u32(out, 60);
    push_u32(out, 60);
    write_audio(out, state.audio.iter().find(|audio| audio.channel == 0));
    write_audio(out, state.audio.iter().find(|audio| audio.channel == 1));
    write_string(out, "cg/bg_01_home_d.jpg", 2);
    write_string(out, "", 2);
    push_u8(out, 1);
    push_u8(out, 1);
    for _ in 0..3 {
        write_string(out, "", 2);
    }
    for value in [0, 1, 0, 12, 0, 0, 5, 0, 0, 100, 100, 0, 0] {
        push_u32(out, value);
    }
    push_u8(out, 1);
    push_u8(out, 1);
    push_u32(out, 1);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, 0);
    for _ in 0..24 {
        push_u32(out, 0);
    }
    push_u32(out, 0);
    push_u32(out, 14);
    push_u32(out, 14);
    push_u32(out, u32::MAX);
    write_string(out, "", 4);
    push_u32(out, 5);
    for _ in 0..5 {
        write_string(out, "", 4);
    }
    if version == DLSITE_141 {
        let mut trailer = vec![1u8; 272];
        if let Some(raw) = decode_base64(state.part2_trailer_base64.as_deref()) {
            if raw.len() >= 272 {
                trailer.copy_from_slice(&raw[..272]);
            }
        }
        out.extend_from_slice(&trailer);
    } else if version >= DLSITE_142 {
        let mut trailer = vec![0u8; 276];
        trailer[..273].fill(1);
        if let Some(raw) = decode_base64(state.part2_trailer_base64.as_deref()) {
            if raw.len() >= 276 {
                trailer.copy_from_slice(&raw[..276]);
            } else if raw.len() >= 272 {
                trailer[..272].copy_from_slice(&raw[..272]);
                trailer[272..276].copy_from_slice(&1u32.to_le_bytes());
            }
        }
        out.extend_from_slice(&trailer);
    }
}

fn write_audio(out: &mut Vec<u8>, audio: Option<&SavedAudio>) {
    let Some(audio) =
        audio.filter(|audio| !audio.file.is_empty() && audio.file.rsplit_once('.').is_some())
    else {
        write_string(out, "", 2);
        push_u32(out, 0);
        push_u32(out, 0);
        push_u32(out, 0);
        return;
    };
    write_string(out, &audio.file, 2);
    push_u32(out, audio.volume.clamp(0, 100) as u32);
    push_u32(out, audio.tempo.max(1) as u32);
    push_u32(out, audio.loop_point.max(0) as u32);
}

fn write_part3(out: &mut Vec<u8>, state: &SaveState) {
    push_u32(out, 0);
    let max_event = state
        .self_vars
        .iter()
        .map(|bank| bank.id)
        .filter(|id| *id >= 0 && *id <= 4096)
        .max();
    let Some(max_event) = max_event else {
        push_u32(out, 0);
        write_variable_banks(out, state);
        return;
    };
    let group = if state.map_id == 1005 {
        1
    } else {
        state.map_id.clamp(0, 255)
    } as usize;
    push_u32(out, (group + 1) as u32);
    let by_id = |id: usize| state.self_vars.iter().find(|bank| bank.id == id as i32);
    for current_group in 0..=group {
        let event_count = if current_group == group {
            max_event as usize + 1
        } else {
            0
        };
        push_u32(out, event_count as u32);
        for event in 0..event_count {
            let bank = by_id(event);
            let per = bank.map_or(10, |bank| bank.nums.len().clamp(10, 100));
            push_u8(out, per as u8);
            for index in 0..per {
                push_i32(
                    out,
                    bank.and_then(|bank| bank.nums.get(index))
                        .copied()
                        .unwrap_or(0),
                );
            }
        }
    }
    write_variable_banks(out, state);
}

fn write_variable_banks(out: &mut Vec<u8>, state: &SaveState) {
    push_u32(out, (1 + RETAIL_EXTRA_BANKS.len()) as u32);
    push_u32(out, 800);
    for index in 0..800 {
        push_i32(out, state.vars.get(index).copied().unwrap_or(0));
    }
    for bank in RETAIL_EXTRA_BANKS {
        push_u32(out, bank.len() as u32);
        for value in *bank {
            push_i32(out, *value);
        }
    }
    let string_count = state.str_vars.len().max(26);
    push_u32(out, string_count as u32);
    for index in 0..string_count {
        write_string(
            out,
            state.str_vars.get(index).map(String::as_str).unwrap_or(""),
            4,
        );
    }
    push_u32(out, 550);
    for event in 0..550 {
        push_u8(out, 100);
        let bank = state.common_self.iter().find(|bank| bank.id == event);
        for index in 0..100 {
            push_i32(
                out,
                bank.and_then(|bank| bank.nums.get(600 + index))
                    .copied()
                    .unwrap_or(0),
            );
        }
    }
    push_u32(out, 550);
    for event in 0..550 {
        push_u8(out, 5);
        let bank = state.common_self.iter().find(|bank| bank.id == event);
        for index in 0..5 {
            write_string(
                out,
                bank.and_then(|bank| bank.strings.get(605 + index))
                    .map(String::as_str)
                    .unwrap_or(""),
                4,
            );
        }
    }
}

fn write_part4(out: &mut Vec<u8>) {
    write_actor(out, u32::MAX - 1, 62, 18, true);
    push_u32(out, 5);
    for index in 0..5 {
        write_actor(
            out,
            u32::MAX - 3 - index,
            62,
            20 + (index.min(3) * 2),
            false,
        );
    }
    push_u8(out, 0);
    push_u8(out, 0);
    push_u32(out, 100);
    for _ in 0..100 {
        push_u32(out, 0);
    }
    push_u32(out, 0);
}

fn write_actor(out: &mut Vec<u8>, id: u32, x: u32, y: u32, player: bool) {
    push_u32(out, id);
    push_u32(out, x);
    push_u32(out, y);
    push_u32(out, 0);
    push_u8(out, 0);
    push_u32(out, u32::MAX);
    write_string(out, "", 2);
    for value in [0u16, 0, 2, 1] {
        push_u16(out, value);
    }
    push_u8(out, 0);
    push_u8(out, if player { 0 } else { 1 });
    for _ in 0..2 {
        for _ in 0..6 {
            push_u8(out, 0);
        }
        push_u32(out, 0);
    }
    for value in [0u16, 6, 6, 2, 0, 0] {
        push_u16(out, value);
    }
    for _ in 0..3 {
        push_u8(out, 0);
    }
    push_u32(out, 0);
    push_u8(out, 1);
    push_u8(out, if player { 1 } else { 0 });
    for _ in 0..4 {
        push_u32(out, 0);
    }
    push_u32(out, 1);
    for _ in 0..3 {
        push_u32(out, 0);
    }
    push_u16(out, 0);
    push_u32(out, 0);
    push_u8(out, 0);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, 131073);
}

fn write_part5(out: &mut Vec<u8>, state: &SaveState) {
    let pictures = state
        .pictures
        .iter()
        .filter(|picture| {
            !((12_000..=12_599).contains(&picture.number)
                || (15_000..=15_999).contains(&picture.number)
                || (16_000..=16_999).contains(&picture.number))
        })
        .take(0x7fff)
        .collect::<Vec<_>>();
    push_u16(out, pictures.len() as u16);
    for picture in pictures {
        write_picture(out, picture);
    }
}

fn write_picture(out: &mut Vec<u8>, picture: &SavedPicture) {
    push_u32(out, picture.number as u32);
    push_u8(out, 0);
    push_u8(out, 0);
    push_u16(out, picture.anchor.clamp(0, u16::MAX as i32) as u16);
    let text = picture.kind == 2;
    push_u8(out, u8::from(text));
    push_u8(out, u8::from(picture.kind == 3 || picture.kind == 4));
    let mut picture_bytes = if text {
        picture.text.as_bytes().to_vec()
    } else {
        picture.file.as_bytes().to_vec()
    };
    picture_bytes.push(0);
    write_bytes(out, &picture_bytes, 2);
    let arg = |index: usize, fallback: i32| picture.args.get(index).copied().unwrap_or(fallback);
    for value in [
        arg(5, 0),
        arg(6, 0),
        arg(1, 1).max(1),
        arg(2, 1).max(1),
        arg(3, 1).max(1),
        arg(4, 255),
        picture
            .flags
            .as_ref()
            .and_then(|flags| flags.get("blend"))
            .copied()
            .unwrap_or(0)
            .clamp(0, 3),
        -1,
        0,
        arg(7, 100),
        arg(16, arg(7, 100)),
        0,
    ] {
        push_i32(out, value);
    }
    for _ in 0..3 {
        push_i32(out, 0);
    }
    for _ in 0..3 {
        push_u32(out, 0);
    }
    for _ in 0..18 {
        push_u32(out, 0);
    }
    for _ in 0..3 {
        push_u8(out, 0);
    }
    for count in [4, 4, 4, 5, 6, 6, 3, 21, 5] {
        for _ in 0..count {
            push_u32(out, 0);
        }
    }
    push_u32(out, 0);
    push_u32(out, 0);
    push_u32(out, u32::MAX);
    for _ in 0..5 {
        push_u32(out, 0);
    }
}

fn write_var_db(out: &mut Vec<u8>, overlays: Option<&SavedDbOverlays>) -> crate::Result<()> {
    push_u8(out, 0x6f);
    let Some(overlays) = overlays else {
        push_u32(out, 0);
        return Ok(());
    };
    let max_type = overlays
        .nums
        .iter()
        .map(|cell| cell.t)
        .chain(overlays.texts.iter().map(|cell| cell.t))
        .chain(overlays.row_counts.iter().map(|cell| cell.t))
        .filter(|value| *value >= 0 && *value <= 4096)
        .max();
    let Some(max_type) = max_type else {
        push_u32(out, 0);
        return Ok(());
    };
    let type_count = max_type as usize + 1;
    push_u32(out, type_count as u32);
    for table in 0..type_count {
        let nums = overlays
            .nums
            .iter()
            .filter(|cell| cell.t == table as i32 && cell.c == 0 && cell.k < 2000)
            .collect::<Vec<_>>();
        let texts = overlays
            .texts
            .iter()
            .filter(|cell| cell.t == table as i32 && cell.c == 0 && cell.k < 2000)
            .collect::<Vec<_>>();
        let explicit_rows = overlays
            .row_counts
            .iter()
            .find(|row| row.t == table as i32 && row.c == 0)
            .map_or(0, |row| row.n.max(0) as usize);
        if nums.is_empty() && texts.is_empty() && explicit_rows == 0 {
            push_i32(out, -2);
            push_i32(out, 0);
            push_u32(out, 0);
            push_u32(out, 0);
            continue;
        }
        let max_row = nums
            .iter()
            .map(|cell| cell.r)
            .chain(texts.iter().map(|cell| cell.r))
            .filter(|value| *value >= 0)
            .max()
            .map_or(0, |value| value as usize + 1)
            .max(explicit_rows);
        let max_col = nums
            .iter()
            .map(|cell| cell.k)
            .chain(texts.iter().map(|cell| cell.k))
            .filter(|value| *value >= 0 && *value < 2000)
            .max()
            .map_or(0, |value| value as usize + 1);
        let field_count = max_col;
        let cells = max_row
            .checked_mul(field_count)
            .ok_or(crate::Error::Bounds("WOLF database cells"))?;
        if cells > MAX_DB_CELLS {
            return Err(crate::Error::Bounds("WOLF database cells"));
        }
        push_i32(out, -2);
        push_i32(out, 0);
        push_u32(out, field_count as u32);
        for column in 0..field_count {
            if texts.iter().any(|cell| cell.k == column as i32) {
                push_u32(out, 2000 + column as u32);
            } else {
                push_u32(out, 1000 + column as u32);
            }
        }
        push_u32(out, max_row as u32);
        for row in 0..max_row {
            for column in 0..field_count {
                if texts.iter().any(|cell| cell.k == column as i32) {
                    continue;
                }
                push_i32(
                    out,
                    nums.iter()
                        .find(|cell| cell.r == row as i32 && cell.k == column as i32)
                        .map_or(0, |cell| cell.v),
                );
            }
            for column in 0..field_count {
                if texts.iter().any(|cell| cell.k == column as i32) {
                    write_string(
                        out,
                        texts
                            .iter()
                            .find(|cell| cell.r == row as i32 && cell.k == column as i32)
                            .map_or("", |cell| cell.v.as_str()),
                        4,
                    );
                }
            }
        }
    }
    Ok(())
}

fn write_string(out: &mut Vec<u8>, value: &str, width: usize) {
    let mut payload = value.as_bytes().to_vec();
    payload.push(0);
    write_bytes(out, &payload, width);
}

fn write_bytes(out: &mut Vec<u8>, bytes: &[u8], width: usize) {
    match width {
        2 => push_u16(out, bytes.len() as u16),
        4 => push_u32(out, bytes.len() as u32),
        _ => {}
    }
    out.extend_from_slice(bytes);
}

fn decode_base64(text: Option<&str>) -> Option<Vec<u8>> {
    let text = text?;
    if text.is_empty() || !text.len().is_multiple_of(4) {
        return None;
    }
    let chars = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut output = Vec::new();
    for chunk in text.as_bytes().chunks_exact(4) {
        let mut values = [0u32; 4];
        for index in 0..4 {
            values[index] = if chunk[index] == b'=' {
                0
            } else {
                chars.iter().position(|value| *value == chunk[index])? as u32
            };
        }
        let value = values[0] << 18 | values[1] << 12 | values[2] << 6 | values[3];
        output.push((value >> 16) as u8);
        if chunk[2] != b'=' {
            output.push((value >> 8) as u8);
        }
        if chunk[3] != b'=' {
            output.push(value as u8);
        }
    }
    Some(output)
}

fn encrypt(bytes: &mut [u8]) {
    let seeds = [bytes[0], bytes[3], bytes[9]];
    for (seed, step) in seeds.into_iter().zip([1usize, 2, 5]) {
        let mut state = seed as u32;
        let mut offset = CRYPT_START;
        while offset < bytes.len() {
            state = state.wrapping_mul(214013).wrapping_add(2531011);
            bytes[offset] ^= (((state >> 16) & 0x7fff) >> 12) as u8;
            offset += step;
        }
    }
}
fn push_u8(out: &mut Vec<u8>, value: u8) {
    out.push(value);
}
fn push_u16(out: &mut Vec<u8>, value: u16) {
    out.extend_from_slice(&value.to_le_bytes());
}
fn push_u32(out: &mut Vec<u8>, value: u32) {
    out.extend_from_slice(&value.to_le_bytes());
}
fn push_i32(out: &mut Vec<u8>, value: i32) {
    push_u32(out, value as u32);
}
