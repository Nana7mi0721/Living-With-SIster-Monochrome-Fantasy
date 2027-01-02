use super::*;
use lwsmf_game::patches::*;

#[test]
fn transient_ui_and_picture_ranges_are_inclusive() {
    assert_eq!(SAVE_UI_COMMON_EVENT_IDS, [14, 94, 131]);
    assert!(SAVE_UI_COMMON_EVENT_IDS
        .into_iter()
        .all(is_save_ui_common_event));
    assert!(!is_save_ui_common_event(132));
    assert_eq!(BATTLE_EXIT_PICTURE_SPANS, [(2799, 4010), (5000, 5020)]);
    assert_eq!(
        (SAVE_LABEL_PICTURE_FIRST, SAVE_LABEL_PICTURE_LAST),
        (12000, 12599)
    );
}

fn scan(
    map: i32,
    event: i32,
    menu: usize,
    refresh: usize,
    raw: i32,
) -> Option<BedroomRefreshAnchors> {
    let mut slots = vec![json!({"op":0}); refresh + 1];
    slots[menu] = json!({"op":210,"params":[500245]});
    slots[refresh] = json!({"op":210,"params":[raw]});
    let mut loader = loader(
        json!([]),
        json!([{"id":map,"file":"room.mps","events":[{"id":event,"slots":slots,"stats":{"real_instructions":2}}]}]),
    );
    bedroom_anchors(&loader.map("room.mps", None).unwrap().unwrap())
}

#[test]
fn shifted_direct_calls_only_match_in_the_bedroom_window() {
    for (menu, refresh) in [(335, 340), (390, 396), (5, 21)] {
        assert_eq!(
            scan(1005, 4, menu, refresh, 500325),
            Some(BedroomRefreshAnchors {
                menu_caller_pc: menu,
                refresh_caller_pc: refresh,
                refresh_finished_caller_pc: menu + 1
            })
        );
    }
    assert_eq!(scan(1005, 4, 0, 17, 325), None);
    assert_eq!(scan(1005, 4, 0, 1, 2000325), None);
    assert_eq!(scan(1005, 3, 0, 1, 325), None);
    assert_eq!(scan(1006, 4, 0, 1, 325), None);
}
