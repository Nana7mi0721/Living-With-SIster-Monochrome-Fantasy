use super::sample_state;
use lwsmf_save::hbox::{var_map, HboxRmmvSaveAdapter};
use lwsmf_save::lz_string::LzStringCodec;
use lwsmf_save::{SaveExportContext, SaveFormatAdapter, SaveImportContext};

#[test]
fn lz_string_handles_empty_unicode_and_corruption() {
    for value in ["", "hello", "雪と姉妹 / 🐺", "aaaaabbbbbccccc"] {
        let encoded = LzStringCodec::compress_to_base64(value);
        let decoded = LzStringCodec::decompress_from_base64(&encoded, 4096).expect("decode");
        assert_eq!(decoded, value);
    }
    assert!(LzStringCodec::decompress_from_base64("!not-base64!", 4096).is_none());
    assert!(LzStringCodec::decompress_from_base64("AA==", 4096).is_none());
}

#[test]
fn hbox_mapping_preserves_confirmed_direct_and_alias_slots() {
    assert_eq!(var_map::wolf_to_hbox(12), Some(12));
    assert_eq!(var_map::wolf_to_hbox(519), Some(1289));
    assert_eq!(var_map::hbox_to_wolf(1289), Some(519));
    assert_eq!(var_map::wolf_to_hbox(507), None);
    let state = sample_state();
    let payload = HboxRmmvSaveAdapter::encode_slot(&state).expect("HBOX export");
    let imported = HboxRmmvSaveAdapter.import(&payload, &SaveImportContext::default());
    let state = imported.state.expect("HBOX import");
    assert_eq!(state.vars[519], 42);
    assert_eq!(state.vars[7], 999);
}

#[test]
fn hbox_adapter_exports_ascii_and_rejects_truncated_stream() {
    let adapter = HboxRmmvSaveAdapter;
    let output = adapter.export(&sample_state(), &SaveExportContext::default());
    assert!(output.ok);
    assert!(output.payload.iter().all(u8::is_ascii));
    assert!(
        !adapter
            .import(
                &output.payload[..output.payload.len() / 2],
                &SaveImportContext::default()
            )
            .ok
    );
}
