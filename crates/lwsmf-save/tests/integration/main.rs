#![forbid(unsafe_code)]

mod hbox_rpgsave;
mod native_json;
mod r24_wsv;
mod roundtrip;
mod transaction_store;
mod wolf_sav;

use lwsmf_save::{SaveState, SavedAudio, SavedDbNumCell, SavedDbOverlays};

fn sample_state() -> SaveState {
    let mut state = SaveState {
        saved_at: "2027-01-02T12:34:56Z".into(),
        play_frames: 12345,
        map_id: 1005,
        map_file: "SampleMapA.mps".into(),
        leader_x: 12,
        leader_y: 34,
        facing: 6,
        vars: vec![0; 800],
        str_vars: vec![String::new(); 8],
        sys_vars: vec![0; 16],
        ..SaveState::default()
    };
    state.vars[0] = 4;
    state.vars[4] = 8;
    state.vars[5] = 12;
    state.vars[7] = 999;
    state.vars[519] = 42;
    state.str_vars[3] = "雪と姉妹".into();
    state.sys_vars[2] = 77;
    state.audio.push(SavedAudio {
        channel: 0,
        file: "BGM/evening.ogg".into(),
        volume: 70,
        ..SavedAudio::default()
    });
    state.db_overlays = Some(SavedDbOverlays {
        nums: vec![SavedDbNumCell {
            c: 0,
            t: 1,
            r: 2,
            k: 3,
            v: 99,
        }],
        ..SavedDbOverlays::default()
    });
    state
}

fn temp_dir() -> tempfile::TempDir {
    tempfile::tempdir().expect("temporary test directory")
}
