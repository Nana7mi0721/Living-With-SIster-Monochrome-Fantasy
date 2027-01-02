use super::{session, stack};
use lwsmf_render::{DrawCommand, DrawList};
use lwsmf_save::{contracts::NATIVE_JSON, SaveSlotStore, SaveState};
use lwsmf_shell::{
    config::ShellConfig,
    input::InputAction,
    overlays::{
        Confirmation, HitRect, ModManagerOverlay, OverlayAction, OverlayContext, OverlayKind,
        OverlayStack, SaveSlotOverlay,
    },
    session_save,
};
use std::{fs, net::Ipv4Addr};

fn controls(stack: &OverlayStack) -> DrawList {
    let mut list = DrawList::new();
    stack.draw(OverlayContext::default(), &mut list);
    assert!(list.commands().iter().all(|command| match command {
        DrawCommand::Rect(rect) => rect.overlay,
        DrawCommand::Text(text) => text.overlay,
        DrawCommand::Quad(_) => false,
    }));
    list
}

fn click(stack: &mut OverlayStack, label: &str) -> OverlayAction {
    let list = controls(stack);
    let [left, top] = list
        .commands()
        .iter()
        .find_map(|command| match command {
            DrawCommand::Text(text) if text.text.starts_with(label) => Some(text.position),
            _ => None,
        })
        .unwrap_or_else(|| panic!("missing control: {label}"));
    let offset = if label == "Back" { 5. } else { 100. };
    stack
        .pointer(OverlayContext::default(), [left + offset, top + 5.])
        .unwrap()
}

#[test]
fn quick_dock_routes_pointer_hits_and_back_only_closes_the_top_layer() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    let rect = HitRect([10., 20., 40., 60.]);
    assert!(rect.contains([10., 20.]));
    assert!(!rect.contains([50., 20.]));
    assert!(!rect.contains([10., 80.]));
    overlays.open(OverlayKind::QuickDock).unwrap();
    overlays
        .pointer(OverlayContext::default(), [0., 0.])
        .unwrap();
    assert_eq!(overlays.top(), Some(OverlayKind::QuickDock));
    for kind in [
        OverlayKind::Settings,
        OverlayKind::SaveSlots,
        OverlayKind::Mods,
        OverlayKind::Transfer,
        OverlayKind::SafeBoot,
        OverlayKind::Hotkeys,
    ] {
        click(&mut overlays, kind.title());
        assert_eq!(overlays.top(), Some(kind));
        click(&mut overlays, "Back");
        assert_eq!(overlays.top(), Some(OverlayKind::QuickDock));
    }
    overlays.input(InputAction::Back).unwrap();
    assert_eq!(overlays.top(), None);
}

#[test]
fn settings_navigation_and_pointer_changes_survive_config_reload() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    overlays.open(OverlayKind::Settings).unwrap();
    let original = overlays.config.clone();
    for label in [
        "Backend",
        "Resolution",
        "Fullscreen",
        "Music",
        "Ambience",
        "Effects",
        "Hotkeys",
        "Font size",
    ] {
        assert!(matches!(
            click(&mut overlays, label),
            OverlayAction::SettingsChanged
        ));
    }
    let config = &overlays.config;
    assert_ne!(config.backend, original.backend);
    assert_ne!(config.display.resolution, original.display.resolution);
    assert_ne!(config.display.fullscreen, original.display.fullscreen);
    assert_ne!(config.display.font_scale, original.display.font_scale);
    assert_ne!(config.input.hotkeys, original.input.hotkeys);
    assert_eq!(
        [config.audio.bgm, config.audio.bgs, config.audio.se],
        [0; 3]
    );
    overlays.input(InputAction::Up).unwrap();
    overlays.input(InputAction::Left).unwrap();
    assert_eq!(overlays.config.audio.se, 100);
    overlays.config.save(root.path()).unwrap();
    assert_eq!(ShellConfig::load(root.path()).unwrap(), overlays.config);
}

#[test]
fn safe_boot_and_hotkey_hints_dispatch_independent_actions() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    overlays.open(OverlayKind::SafeBoot).unwrap();
    assert!(matches!(
        click(&mut overlays, "Disable mods"),
        OverlayAction::SettingsChanged
    ));
    assert!(overlays.config.safe_boot.disable_mods);
    assert!(matches!(
        click(&mut overlays, "Export diagnostics"),
        OverlayAction::ExportDiagnostics
    ));
    click(&mut overlays, "Manage mods");
    assert_eq!(overlays.top(), Some(OverlayKind::Mods));
    overlays.open(OverlayKind::Hotkeys).unwrap();
    assert!(matches!(click(&mut overlays, "F5"), OverlayAction::None));
    assert_eq!(overlays.top(), Some(OverlayKind::Hotkeys));
    assert_eq!(overlays.selected(), 3);
}

#[test]
fn overwrite_and_delete_require_explicit_confirmation_and_allow_cancellation() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    overlays.open(OverlayKind::SaveSlots).unwrap();
    let first = SaveState {
        play_frames: 12,
        ..Default::default()
    };
    let next = SaveState {
        play_frames: 40,
        ..Default::default()
    };
    assert!(matches!(
        click(&mut overlays, "Save here"),
        OverlayAction::Save
    ));
    overlays.saves.save(first.clone()).unwrap();
    assert_eq!(overlays.saves.slots, [1]);
    overlays.saves.save(next.clone()).unwrap();
    assert_eq!(
        overlays.saves.confirmation(),
        Some(Confirmation::Overwrite(1))
    );
    assert_eq!(
        overlays.saves.store.read_slot(1).state.as_ref(),
        Some(&first)
    );
    overlays.input(InputAction::Back).unwrap();
    assert_eq!(overlays.top(), Some(OverlayKind::SaveSlots));
    assert_eq!(overlays.saves.load().unwrap(), first);
    overlays.saves.save(next.clone()).unwrap();
    click(&mut overlays, "Confirm overwrite");
    assert_eq!(overlays.saves.load().unwrap(), next);
    click(&mut overlays, "Delete");
    assert_eq!(overlays.saves.confirmation(), Some(Confirmation::Delete(1)));
    assert!(overlays.saves.store.slot_exists(1));
    click(&mut overlays, "Cancel");
    assert_eq!(overlays.saves.load().unwrap(), next);
    click(&mut overlays, "Delete");
    click(&mut overlays, "Confirm deletion");
    assert!(overlays.saves.slots.is_empty());
    assert!(!overlays.saves.store.slot_exists(1));
    assert!(overlays.saves.load().is_err());
}

#[test]
fn recovery_banner_restores_checkpoint_after_reopening_the_store() {
    let root = tempfile::tempdir().unwrap();
    let mut game = session();
    game.vm.frame = 240;
    game.vm.vars.set(7, 93);
    let state = session_save::capture(&game);
    let mut saves = SaveSlotOverlay::new(SaveSlotStore::new(root.path())).unwrap();
    assert!(!saves.recovery);
    saves.checkpoint(&state).unwrap();
    assert!(root.path().join("_bg_resume.json").is_file());
    drop(saves);
    let mut reopened = stack(root.path());
    reopened.open(OverlayKind::SaveSlots).unwrap();
    assert!(reopened.saves.recovery);
    assert!(reopened.saves.slots.is_empty());
    let OverlayAction::Load(recovered) = click(&mut reopened, "Recover last session") else {
        panic!("expected recovery action");
    };
    let mut restored = session();
    session_save::restore(&mut restored, &recovered).unwrap();
    assert_eq!(restored.frames(), 240);
    assert_eq!(restored.var(7), 93);
}

#[test]
fn native_file_round_trip_and_invalid_import_preserve_the_selected_slot() {
    let root = tempfile::tempdir().unwrap();
    let mut saves = SaveSlotOverlay::new(SaveSlotStore::new(root.path())).unwrap();
    let file = root.path().join("transfer.json");
    saves
        .save(SaveState {
            vars: vec![9, 8],
            ..Default::default()
        })
        .unwrap();
    saves.export(&file, NATIVE_JSON).unwrap();
    saves.selected = 2;
    saves.import(&file).unwrap();
    assert_eq!(saves.load().unwrap().vars, [9, 8]);
    fs::write(&file, b"not a save").unwrap();
    assert!(saves.import(&file).is_err());
    assert_eq!(saves.confirmation(), None);
    assert_eq!(saves.load().unwrap().vars, [9, 8]);
}

#[test]
fn mod_priority_and_enabled_flags_survive_reload_and_safe_boot_skips_mounts() {
    let root = tempfile::tempdir().unwrap();
    let mods = root.path().join("Mods");
    for name in ["Alpha", "Beta", "Gamma"] {
        let assets = mods.join(name).join("Data/Picture");
        fs::create_dir_all(&assets).unwrap();
        fs::write(assets.join("shared.png"), name).unwrap();
    }
    let mut overlays = stack(root.path());
    overlays.open(OverlayKind::Mods).unwrap();
    click(&mut overlays, "ON    Alpha");
    assert!(!overlays.mods.config.mods[0].enabled);
    overlays.mods.reorder(2, 0).unwrap();
    assert_eq!(overlays.mods.config.mods[0].source_path, "Gamma");
    let (reloaded, mounted) = ModManagerOverlay::open(&mods, false).unwrap();
    assert_eq!(reloaded.config, overlays.mods.config);
    assert_eq!(mounted.read_bytes("Picture/shared.png").unwrap(), b"Gamma");
    assert_eq!(reloaded.profile, mounted.script_profile_hash().unwrap());
    let (safe, skipped) = ModManagerOverlay::open(&mods, true).unwrap();
    assert!(safe.safe_boot);
    assert_eq!(skipped.file_count(), 0);
    assert_eq!(safe.config, reloaded.config);
}

#[test]
fn transfer_honors_interface_hint_and_stops_on_toggle_or_close() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    overlays.transfer.hint = Some(Ipv4Addr::LOCALHOST);
    overlays.open(OverlayKind::Transfer).unwrap();
    click(&mut overlays, "Start sharing");
    assert!(overlays.transfer.running());
    let list = controls(&overlays);
    for prefix in ["http://127.0.0.1:", "PIN   ", "Nearby devices"] {
        assert!(list.commands().iter().any(|item| matches!(item,
            DrawCommand::Text(label) if label.text.starts_with(prefix) && label.text.len() > prefix.len()
        )));
    }
    click(&mut overlays, "Stop sharing");
    assert!(!overlays.transfer.running());
    click(&mut overlays, "Start sharing");
    overlays.close().unwrap();
    assert!(!overlays.transfer.running());
    assert!(overlays.transfer.peers.is_empty());
}
