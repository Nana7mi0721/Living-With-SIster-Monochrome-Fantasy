use super::sample_state;
use lwsmf_save::r24_wsv::{R24WsvDocument, R24WsvSaveAdapter};
use std::collections::BTreeMap;

#[test]
fn r24_wsv_round_trip_preserves_variables_strings_audio_and_clock() {
    let state = sample_state();
    let document = R24WsvSaveAdapter::from_save_state(&state);
    let text = R24WsvSaveAdapter::serialize_wsv(&document);
    let parsed = R24WsvSaveAdapter::parse_wsv(&text).expect("parse WSV");
    let imported = R24WsvSaveAdapter::to_save_state(&parsed, &Default::default());
    assert_eq!(imported.vars[7], 999);
    assert_eq!(imported.str_vars[3], "雪と姉妹");
    assert_eq!(imported.play_frames, 12300);
    assert_eq!(parsed.bgm, "BGM/evening.ogg");
}

#[test]
fn r24_z1_b1_verify_crc_and_reject_malformed_input() {
    let document = R24WsvSaveAdapter::from_save_state(&sample_state());
    let z1 = R24WsvSaveAdapter::serialize_z1(2, &document).expect("Z1");
    let (slot, parsed) = R24WsvSaveAdapter::parse_z1(&z1).expect("parse Z1");
    assert_eq!(slot, 2);
    assert_eq!(parsed.numbers, document.numbers);
    let mut bad = z1.clone();
    bad.replace_range(13..21, "00000000");
    assert!(R24WsvSaveAdapter::parse_z1(&bad).is_err());

    let mut slots = BTreeMap::new();
    slots.insert(1, document.clone());
    slots.insert(0, document);
    let b1 = R24WsvSaveAdapter::serialize_b1(&slots).expect("B1");
    let bundle = R24WsvSaveAdapter::parse_b1(&b1).expect("parse B1");
    assert!(bundle.slots.contains_key(&1));
    assert!(!bundle.slots.contains_key(&0));
}

#[test]
fn r24_rejects_missing_header_and_unknown_only_data() {
    assert!(R24WsvSaveAdapter::parse_wsv("not a save").is_err());
    assert!(R24WsvSaveAdapter::parse_wsv("WOLFSAVE 1\nunknown value\n").is_err());
    let _ = R24WsvDocument::default();
}
