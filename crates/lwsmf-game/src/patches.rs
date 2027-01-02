//! PATCH-01 excludes transient save UI owners from persistent gameplay.
//! PATCH-02 only deduplicates a direct, nearby menu/refresh pair on the bedroom page.
//! PATCH-03 and PATCH-04 reserve inclusive battle cleanup and save-label spans.

use lwsmf_format::lwsbin::ParsedMap;
use lwsmf_vm::{EventVm, Magic, Program};

pub const SAVE_UI_COMMON_EVENT_IDS: [i32; 3] = [14, 94, 131];
pub const BEDROOM_MAP_ID: i32 = 1005;
pub const BEDROOM_EVENT_ID: i32 = 4;
pub const BEDROOM_MENU_EXIT_EVENT_ID: i32 = 245;
pub const BEDROOM_REFRESH_EVENT_ID: i32 = 325;
pub const BEDROOM_REFRESH_SCAN_WINDOW: usize = 16;
pub const BATTLE_EXIT_PICTURE_SPANS: [(i32, i32); 2] = [(2799, 4010), (5000, 5020)];
pub const SAVE_LABEL_PICTURE_FIRST: i32 = 12000;
pub const SAVE_LABEL_PICTURE_LAST: i32 = 12599;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct BedroomRefreshAnchors {
    pub menu_caller_pc: usize,
    pub refresh_caller_pc: usize,
    pub refresh_finished_caller_pc: usize,
}

pub fn is_save_ui_common_event(id: i32) -> bool {
    SAVE_UI_COMMON_EVENT_IDS.contains(&id)
}

pub fn bedroom_anchors(map: &ParsedMap) -> Option<BedroomRefreshAnchors> {
    if map.id != BEDROOM_MAP_ID {
        return None;
    }
    map.events
        .iter()
        .filter(|event| event.id == BEDROOM_EVENT_ID)
        .flat_map(|event| event.pages.iter().flatten())
        .filter_map(|page| map.programs.get(page.program_index?))
        .find_map(refresh_anchors)
}

pub fn refresh_anchors(program: &Program) -> Option<BedroomRefreshAnchors> {
    let mut menu = None;
    for (pc, slot) in program.slots.iter().enumerate() {
        if slot.opcode != 210 {
            continue;
        }
        let Some(&raw) = slot.params.first() else {
            continue;
        };
        if Magic::decode(raw).is_storage() {
            continue;
        }
        match EventVm::resolve_call_target(raw, program.id, false) {
            Some(BEDROOM_MENU_EXIT_EVENT_ID) => menu = Some(pc),
            Some(BEDROOM_REFRESH_EVENT_ID) => {
                if let Some(start) = menu.filter(|start| pc - start <= BEDROOM_REFRESH_SCAN_WINDOW)
                {
                    return Some(BedroomRefreshAnchors {
                        menu_caller_pc: start,
                        refresh_caller_pc: pc,
                        refresh_finished_caller_pc: start + 1,
                    });
                }
            }
            _ => (),
        }
    }
    None
}
