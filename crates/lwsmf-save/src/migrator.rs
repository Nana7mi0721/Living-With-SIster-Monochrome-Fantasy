//! Normalization and bounded schema migration runs after every decode.

use crate::audit::SaveAuditReport;
use crate::model::{SaveState, SavedPicture};

pub const UI_PICTURE_FIRST: i32 = 12_000;
pub const UI_PICTURE_LAST: i32 = 12_599;
pub const UNIVERSAL_WINDOW_FIRST: i32 = 15_000;
pub const UNIVERSAL_WINDOW_LAST: i32 = 15_999;
pub const POPUP_WINDOW_FIRST: i32 = 16_000;
pub const POPUP_WINDOW_LAST: i32 = 16_999;

pub fn is_transient_ui_picture(number: i32) -> bool {
    (UI_PICTURE_FIRST..=UI_PICTURE_LAST).contains(&number)
        || (UNIVERSAL_WINDOW_FIRST..=UNIVERSAL_WINDOW_LAST).contains(&number)
        || (POPUP_WINDOW_FIRST..=POPUP_WINDOW_LAST).contains(&number)
}

fn is_leaked_eye(pic: &SavedPicture) -> bool {
    pic.number == -6 && pic.file.to_ascii_lowercase().contains("dlc_imouto01_eye")
}

pub fn should_strip_leaked_toilet_eye(pictures: &[SavedPicture]) -> bool {
    let eye = pictures.iter().any(is_leaked_eye);
    let body = pictures
        .iter()
        .any(|pic| pic.number == -8 && pic.file.to_ascii_lowercase().contains("dlc_imouto01_"));
    eye && !body
}

pub fn sanitize_restored_pictures(
    pictures: &[SavedPicture],
    report: Option<&mut SaveAuditReport>,
) -> Vec<SavedPicture> {
    let strip_eye = should_strip_leaked_toilet_eye(pictures);
    let mut output = Vec::with_capacity(pictures.len());
    let mut report = report;
    for picture in pictures {
        if is_transient_ui_picture(picture.number) {
            if let Some(audit) = report.as_deref_mut() {
                audit.stripped_transient_pictures += 1;
            }
            continue;
        }
        if strip_eye && is_leaked_eye(picture) {
            if let Some(audit) = report.as_deref_mut() {
                audit.stripped_leaked_toilet_eye = true;
            }
            continue;
        }
        output.push(picture.clone());
    }
    output
}

pub fn needs_retail_post_load_trigger(vars: &[i32]) -> bool {
    vars.get(302).copied() == Some(1)
        || (vars.get(302).copied() == Some(0)
            && vars.get(68).copied().unwrap_or(0) != 0
            && vars.get(9).copied().unwrap_or(0) != 0)
}

pub fn apply_retail_post_load_vars(
    vars: &mut [i32],
    report: Option<&mut SaveAuditReport>,
    force: bool,
) {
    if vars.len() <= 302 || (!force && !needs_retail_post_load_trigger(vars)) {
        return;
    }
    vars[302] = 2;
    if vars.get(65).copied().unwrap_or(0) == 0 {
        if let Some(value) = vars.get_mut(68) {
            *value = 0;
        }
        if let Some(value) = vars.get_mut(9) {
            *value = 0;
        }
    }
    if let Some(audit) = report {
        audit.retail_post_load_trigger_applied = true;
    }
}

pub fn inspect_suspicious_locks(vars: &[i32], report: &mut SaveAuditReport) {
    report.suspicious_locks.clear();
    let get = |index: usize| vars.get(index).copied().unwrap_or(0);
    if get(545) != 0 {
        report
            .suspicious_locks
            .push(format!("var[545]={}(other_action_lock)", get(545)));
    }
    if get(439) != 0 {
        report
            .suspicious_locks
            .push(format!("var[439]={}(encyclopedia_lock)", get(439)));
    }
    if get(464) != 0 {
        report
            .suspicious_locks
            .push(format!("var[464]={}(ui_lock)", get(464)));
    }
    if get(60) != 0 && get(127) != 0 {
        report.suspicious_locks.push(format!(
            "var[60]={},var[127]={}(night_raid_lock)",
            get(60),
            get(127)
        ));
    }
}

pub fn normalize(mut state: SaveState, mut report: Option<&mut SaveAuditReport>) -> SaveState {
    let original = state.schema_version;
    if (0..=2).contains(&original) {
        state.schema_version = SaveState::VERSION;
        if let Some(audit) = report.as_deref_mut() {
            audit.migrated_from_schema = Some(original);
        }
    }
    state.play_frames = state.play_frames.max(0);
    state.map_id = state.map_id.max(0);
    for audio in &mut state.audio {
        if audio.tempo == 0 {
            audio.tempo = 100;
        }
    }
    if let Some(audit) = report {
        state.pictures = sanitize_restored_pictures(&state.pictures, Some(audit));
        state.audio.retain(|audio| {
            let keep = audio.channel != 2;
            if !keep {
                audit.stripped_transient_se += 1;
            }
            keep
        });
        inspect_suspicious_locks(&state.vars, audit);
    } else {
        state.pictures = sanitize_restored_pictures(&state.pictures, None);
        state.audio.retain(|audio| audio.channel != 2);
    }
    state
}
