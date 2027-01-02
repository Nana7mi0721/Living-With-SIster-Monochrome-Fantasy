use lwsmf_format::lwsbin::{MapTrigger, ProgramBinaryCodec};
use std::fs;

fn encode(fields: &[i32]) -> Vec<u8> {
    let mut bytes = Vec::new();
    for &field in fields {
        let mut value = field as u32;
        while value >= 128 {
            bytes.push((value as u8) | 128);
            value >>= 7;
        }
        bytes.push(value as u8);
    }
    bytes
}

fn binary(common: &[u8], map: &[u8]) -> Vec<u8> {
    let mut bytes = b"LWSBIN01".to_vec();
    for value in [1u32, 0, 2, 1, 1] {
        bytes.extend(value.to_le_bytes());
    }
    let pool = b"\x07\0\0\0map.bin\x04\0\0\0name";
    let events = 60 + pool.len() as u64;
    let data = events + 52;
    for value in [60, events, events + 36, data] {
        bytes.extend(value.to_le_bytes());
    }
    bytes.extend(pool);
    bytes.extend(3i32.to_le_bytes());
    bytes.extend(data.to_le_bytes());
    for value in [common.len() as i32, 1, 2, 3, 4, 1, 7] {
        bytes.extend(value.to_le_bytes());
    }
    bytes.extend((data + common.len() as u64).to_le_bytes());
    bytes.extend((map.len() as i32).to_le_bytes());
    bytes.extend(common);
    bytes.extend(map);
    bytes
}

fn page(id: i32, count: i32, index: i32, instructions: i32) -> Vec<i32> {
    vec![
        id,
        1,
        1,
        2,
        3,
        4,
        5,
        count,
        index,
        4,
        6,
        1,
        2,
        2,
        8,
        1,
        1,
        instructions,
        1,
        1,
        0,
        5,
        7,
        0,
        100,
        1,
        0,
        0,
        0,
        0,
    ]
}

#[test]
fn lazy_and_full_decoding_preserve_arguments_routes_and_map_pages() {
    let common = encode(&[
        1, 1, 1, 1, 1, 1, -5, 1, 8, 1, 1, 1, 1, 1, 12, -1, 600, 1, 201, 1, 3, 99, 1, 1, 1, 2, 3, 4,
        5, 6, 1, 8, 1, 7, 1, 2,
    ]);
    let mut map = vec![1, 30, 20, 8, 3];
    map.extend(page(5, 3, 1, 1));
    map.extend(page(5, 5, 0, 0));
    map.extend(page(5, 5, -1, 0));
    let index = ProgramBinaryCodec::from_bytes(&binary(&common, &encode(&map))).unwrap();
    assert_eq!(index.map_id("dir\\MAP.BIN"), Some(7));
    assert!(index.read_common(4).unwrap().is_none());
    let event = index.read_common(3).unwrap().unwrap();
    assert_eq!(event.program.condition.variable, 2);
    assert_eq!(event.program.return_value_id, u32::MAX);
    let args = event.args.unwrap();
    assert_eq!(args.defaults, [-5]);
    assert_eq!(args.string_pages[0][0].as_ref(), "name");
    assert_eq!(args.value_pages[0], [12]);
    let slot = &event.program.slots[0];
    assert_eq!(slot.params, [99]);
    let route = slot.move_route.as_ref().unwrap();
    assert_eq!(route.commands[0].u32_args, [7]);
    assert_eq!(route.commands[0].u8_args, [2]);
    let map = index.read_map("map.bin", Some(-1)).unwrap().unwrap();
    assert_eq!((map.width, map.height, map.tileset_id), (30, 20, 8));
    assert_eq!(map.programs.len(), 3);
    let pages = &map.events[0].pages;
    assert!(pages[2].is_none());
    assert_eq!(pages[0].as_ref().unwrap().program_index, None);
    let page = pages[1].as_ref().unwrap();
    assert_eq!(page.trigger, MapTrigger::Parallel);
    assert_eq!(page.conditions[0].value, 7);
    assert_eq!(page.program_index, Some(0));
    let all = index.load_all().unwrap();
    assert_eq!((all.slots, all.pages), (4, 3));
}

#[test]
fn boot_rejects_truncation_noncontiguous_records_and_invalid_pool() {
    let bytes = binary(&[0; 4], &[0; 5]);
    for end in 0..bytes.len() {
        assert!(ProgramBinaryCodec::from_bytes(&bytes[..end]).is_err());
    }
    for position in [
        0, 8, 12, 19, 23, 27, 28, 36, 44, 52, 60, 64, 83, 91, 111, 119, 127,
    ] {
        let mut bad = bytes.clone();
        bad[position] ^= 255;
        assert!(
            ProgramBinaryCodec::from_bytes(&bad).is_err(),
            "offset {position}"
        );
    }
    let mut trailing = bytes;
    trailing.push(0);
    assert!(ProgramBinaryCodec::from_bytes(&trailing).is_err());
}

#[test]
fn boot_defers_payload_errors_but_full_load_rejects_them() {
    for common in [
        vec![128, 0, 0, 0, 0],
        vec![0, 255, 255, 255, 255, 16, 0, 0],
        vec![0, 0, 0, 128],
        vec![0; 5],
        encode(&[0, 0, 0, 131073]),
        encode(&[1, 256, 0, 0]),
        encode(&[0, 0, 0, 1, 0, 257, 0, 0]),
        encode(&[0, 0, 0, 1, 0, 0, 8194, 0]),
    ] {
        let index = ProgramBinaryCodec::from_bytes(&binary(&common, &[0; 5])).unwrap();
        assert!(index.read_common(3).is_err());
        assert!(index.read_map("", Some(7)).unwrap().is_some());
        assert!(index.load_all().is_err());
    }
}

#[test]
fn nesting_limit_ignores_claimed_depth() {
    for count in [256, 257] {
        let mut fields = vec![0, 0, 0, count];
        for _ in 0..count {
            fields.extend([111, 0, 0, 0]);
        }
        let index = ProgramBinaryCodec::from_bytes(&binary(&encode(&fields), &[0; 5])).unwrap();
        assert_eq!(index.load_all().is_ok(), count == 256);
    }
}

#[test]
fn map_budgets_include_empty_pages_and_sparse_indices() {
    for (count, pages, index) in [(1, 1025, 0), (1, 1, 1024), (1, 0, -2), (17, 1024, 0)] {
        let mut fields = vec![0, 0, 0, 0, count];
        for id in 0..count {
            fields.extend(page(id, pages, index, 0));
        }
        let codec = ProgramBinaryCodec::from_bytes(&binary(&[0; 4], &encode(&fields))).unwrap();
        assert!(codec.load_all().is_err());
    }
}

#[test]
fn lazy_reads_reject_replaced_payloads() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let file = directory.path().join("programs.lwsbin");
    fs::write(&file, binary(&[0; 4], &[0; 5])).unwrap();
    let codec = ProgramBinaryCodec::open(&file).unwrap();
    fs::write(file, b"changed").unwrap();
    assert!(codec.read_common(3).is_err());
    assert!(codec.load_all().is_err());
}
