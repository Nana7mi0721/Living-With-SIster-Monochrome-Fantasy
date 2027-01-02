use super::sample_state;
use lwsmf_save::hbox::HboxRmmvSaveAdapter;
use lwsmf_save::native_json::SaveCodec;
use lwsmf_save::r24_wsv::R24WsvSaveAdapter;
use lwsmf_save::wolf_sav::{DLSITE_ADAPTER, STEAM_ADAPTER};
use lwsmf_save::{SaveExportContext, SaveFormatAdapter, SaveImportContext};

#[test]
fn four_format_golden_round_trip_keeps_progression_core() {
    let original = sample_state();
    let json = SaveCodec::to_bytes(&original).expect("JSON");
    let from_json = SaveCodec::from_bytes(&json, None).expect("JSON reload");
    let wolf = DLSITE_ADAPTER.export(&from_json, &SaveExportContext::default());
    let from_wolf = DLSITE_ADAPTER
        .import(&wolf.payload, &SaveImportContext::default())
        .state
        .expect("WOLF reload");
    assert_eq!(from_wolf.vars[7], original.vars[7]);
    assert_eq!(from_wolf.vars[519], original.vars[519]);
    assert_eq!(from_wolf.str_vars[3], original.str_vars[3]);
    assert_eq!(from_wolf.play_frames, original.play_frames / 60 * 60);

    let r24_direct = R24WsvSaveAdapter.export(&from_json, &SaveExportContext::default());
    let from_r24_direct = R24WsvSaveAdapter
        .import(&r24_direct.payload, &SaveImportContext::default())
        .state
        .expect("R24 direct reload");
    assert_eq!(from_r24_direct.str_vars[3], original.str_vars[3]);
    assert_eq!(from_r24_direct.map_id, original.map_id);

    let hbox = HboxRmmvSaveAdapter.export(&from_wolf, &SaveExportContext::default());
    let from_hbox = HboxRmmvSaveAdapter
        .import(&hbox.payload, &SaveImportContext::default())
        .state
        .expect("HBOX reload");
    let r24 = R24WsvSaveAdapter.export(&from_hbox, &SaveExportContext::default());
    let from_r24 = R24WsvSaveAdapter
        .import(&r24.payload, &SaveImportContext::default())
        .state
        .expect("R24 reload");
    assert_eq!(from_r24.vars[7], original.vars[7]);
    assert_eq!(from_r24.vars[519], original.vars[519]);
    assert_eq!(from_r24.play_frames, original.play_frames / 60 * 60);
}

#[test]
fn steam_format_is_also_part_of_the_four_format_registry() {
    let result = STEAM_ADAPTER.export(&sample_state(), &SaveExportContext::default());
    assert!(result.ok);
}
