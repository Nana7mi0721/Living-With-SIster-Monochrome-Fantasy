use super::sample_state;
use lwsmf_save::wolf_sav::{export_bytes, import_bytes, DLSITE_ADAPTER, STEAM_ADAPTER};
use lwsmf_save::{SaveExportContext, SaveFormatAdapter, SaveImportContext};

#[test]
fn wolf_export_import_preserves_core_fields_and_rejects_truncation() {
    let state = sample_state();
    let bytes = export_bytes(&state, 0x8e, "title").expect("WOLF export");
    let (decoded, version, checksum_ok) = import_bytes(&bytes, 1, true).expect("WOLF import");
    assert_eq!(version, 0x8e);
    assert!(checksum_ok);
    assert_eq!(decoded.vars[7], 999);
    assert_eq!(decoded.vars[519], 42);
    assert_eq!(decoded.str_vars[3], "雪と姉妹");
    assert!(import_bytes(&bytes[..bytes.len() - 1], 1, true).is_err());
}

#[test]
fn wolf_adapters_dispatch_versions() {
    let state = sample_state();
    let steam = STEAM_ADAPTER.export(&state, &SaveExportContext::default());
    let dlsite = DLSITE_ADAPTER.export(&state, &SaveExportContext::default());
    assert!(steam.ok && dlsite.ok);
    assert_eq!(
        STEAM_ADAPTER
            .import(&steam.payload, &SaveImportContext::default())
            .provenance
            .format_id,
        "steam.wolf"
    );
    assert_eq!(
        DLSITE_ADAPTER
            .import(&dlsite.payload, &SaveImportContext::default())
            .provenance
            .format_id,
        "dlsite.wolf"
    );
}
