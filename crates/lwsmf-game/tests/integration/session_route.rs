use super::*;
use lwsmf_game::{
    battle_wiring::BattleWiring, map_tile_data::MapTileData, session_host::Phase, GameDatabase,
    GameSession,
};
use lwsmf_vm::{DbContainer, DbValue, EventVm, Host, KeyCodes, Magic, WaitState};
use std::sync::Arc;

fn session() -> GameSession {
    let programs = loader(
        json!([]),
        json!([
            {"id":9,"file":"TitleMap.mps","events":[{"id":2,"slots":[{"op":121,"params":[2000011,12,0,4]},{"op":130,"params":[u32::MAX,0,0,3]}]}]},
            {"id":3,"file":"Map003.mps","events":[{"id":1,"slots":[{"op":130,"params":[-1,1,1,1005]}]}]},
            {"id":1005,"file":"room.mps","width":4,"height":3,"events":[{"id":4,"trigger":1,"stats":{"real_instructions":8},"slots":[
                {"op":150,"params":[0,120,0,0,0,0,255,42,48,100],"strings":["menu"]},
                {"op":140,"params":[0x0200_0000],"strings":["theme"]},
                {"op":101,"strings":["question"]},{"op":102,"strings":["yes","no"]},
                {"op":402,"params":[2]},{"op":121,"params":[2000012,7,0,4]},{"op":499},{"op":180,"params":[3]}
            ]}]}
        ]),
    );
    let mut session = GameSession::new(
        programs,
        GameDatabase::default(),
        MapTileData::default(),
        false,
    )
    .unwrap();
    session.start_title().unwrap();
    session
}

#[test]
fn frame_boundaries_preserve_variables_and_leader_collision() {
    let mut session = session();
    assert_eq!(session.world().phase, Phase::Title);
    session.advance_frame().unwrap();
    assert_eq!(session.world().phase, Phase::NewGame);
    assert_eq!(session.var(11), 12);
    session.advance_frame().unwrap();
    assert_eq!(session.world().map_id(), 1005);
    assert_eq!(session.world().leader, (1, 1));
    assert!(session.move_leader(6));
    assert!(session.move_leader(6));
    assert!(!session.move_leader(6));
    assert_eq!(session.host_mut().character_state(-2, 6), Some(56));
    assert_eq!(session.host_mut().character_state(-2, 5), Some(6));
    session.verify_round_trip().unwrap();
    assert_eq!(session.frames(), 2);
}

#[test]
fn snapshots_restore_pending_choice_and_host_state_without_replaying_input() {
    let mut session = session();
    session.auto_pick_choice = false;
    for _ in 0..3 {
        session.advance_frame().unwrap();
    }
    assert_eq!(session.world().dialogue.choices, ["yes", "no"]);
    assert_eq!(session.host().query_picture(120, 0), Some(42));
    assert!(session.world().audio[0].is_some());
    session
        .host_mut()
        .begin_input((43, 50), [true, false, false], true);
    assert_eq!(session.host().query_picture(120, 8), Some(1));
    assert_eq!(session.host_mut().engine_state(7), Some(2));
    session
        .host_mut()
        .begin_input((43, 50), [true, false, false], true);
    assert_eq!(session.host_mut().engine_state(7), Some(1));
    let prompt = session.snapshot();
    assert!(session.pick_choice(0));
    let reply = session.snapshot();
    session.advance_frame().unwrap();
    assert_eq!(session.var(12), 7);
    session.world_mut().pictures.erase_span(120, 120);
    session.world_mut().audio[0] = None;
    session.restore(&prompt).unwrap();
    assert_eq!(session.world().dialogue.choices, ["yes", "no"]);
    assert_eq!(session.host().query_picture(120, 9), Some(1));
    assert!(session.world().audio[0].is_some());
    session.restore(&reply).unwrap();
    assert_eq!(session.var(12), 0);
    session.advance_frame().unwrap();
    assert_eq!(session.var(12), 7);
}

#[test]
fn live_key_wait_blocks_until_release_and_resumes_on_the_next_press() {
    let programs = loader(
        json!([]),
        json!([{"id":9,"file":"TitleMap.mps","events":[{"id":2,"slots":[
            {"op":123,"params":[2000001,0x90]},
            {"op":121,"params":[2000002,7,0,4]},
            {"op":180,"params":[3]}
        ]}]}]),
    );
    let mut session = GameSession::new(
        programs,
        GameDatabase::default(),
        MapTileData::default(),
        true,
    )
    .unwrap();
    session.start_title().unwrap();
    for down in [true, true, false, false] {
        session.host_mut().begin_input((-1, -1), [false; 3], down);
        session.advance_frame().unwrap();
        let instance = &session.vm.instances()[0];
        assert_eq!(instance.pc, 1);
        assert_eq!(
            instance.wait,
            WaitState::KeyInput {
                target: Magic::VAR_BASE + 1,
                mask: 0x90,
                require_release: down,
            }
        );
        assert_eq!((session.var(1), session.var(2)), (0, 0));
    }
    session.host_mut().begin_input((-1, -1), [false; 3], true);
    session.advance_frame().unwrap();
    assert_eq!((session.var(1), session.var(2)), (KeyCodes::CODE_OK, 7));
    assert_eq!(session.vm.instances()[0].wait, WaitState::Frames(3));
}

#[test]
fn deferred_bodies_validate_only_on_lookup_and_share_cached_programs() {
    let mut programs = loader(
        json!([
            {"id":549,"slots":[{"op":210,"params":[500020]}]},
            {"id":20,"slots":[{"op":0}]},
            {"id":88,"slots":[{"op":0,"branch_depth":300}]}
        ]),
        json!([]),
    );
    assert_eq!(programs.preload_boot().unwrap(), 2);
    let first = programs.common(20).unwrap().unwrap();
    assert!(Arc::ptr_eq(&first, &programs.common(20).unwrap().unwrap()));
    assert!(programs.common(88).is_err());
    assert!(programs.common(444).unwrap().is_none());
}

#[test]
fn slot_load_resumes_after_save_and_wins_over_a_queued_teleport() {
    let mut session = session();
    session.advance_frame().unwrap();
    session.advance_frame().unwrap();
    let mut programs = loader(
        json!([{"id":77,"slots":[
            {"op":121,"params":[2000032,8,0,4]},
            {"op":220,"params":[0,1]},
            {"op":121,"params":[2000032,9,0,4]},
            {"op":221,"params":[2000033,1,2000032]},
            {"op":180,"params":[1]},
            {"op":220,"params":[1,1]},
            {"op":130,"params":[-1,3,2,1005]}
        ]}]),
        json!([]),
    );
    programs.register(&mut session.vm).unwrap();
    let instance = session.vm.create_instance(77).unwrap();
    session.advance_frame().unwrap();
    assert_eq!((session.var(32), session.var(33)), (9, 8));
    session.advance_frame().unwrap();
    assert_eq!(session.var(32), 8);
    assert_eq!(session.world().leader, (1, 1));
    assert_eq!(session.vm.find_instance(instance).unwrap().pc, 2);
}

#[test]
fn converted_json_and_binary_have_matching_boot_and_bedroom_programs_when_present() {
    let dir = std::path::Path::new("../../game_data");
    let binary = dir.join("programs.lwsbin");
    let json = dir.join("programs.json");
    if !binary.is_file() || !json.is_file() {
        return;
    }
    let mut indexed = ProgramLoader::load(&binary).unwrap();
    let mut fallback =
        ProgramLoader::from_json(&lwsmf_format::json_artifact::read(json).unwrap()).unwrap();
    assert_eq!(
        indexed.preload_boot().unwrap(),
        fallback.preload_boot().unwrap()
    );
    let mut vm = EventVm::default();
    fallback.register(&mut vm).unwrap();
    assert_eq!(vm.programs().len(), indexed.headers().len());
    for file in ["TitleMap.mps", "Map003.mps", "SampleMapA.mps"] {
        let expected = indexed.map(file, None).unwrap().unwrap();
        let actual = fallback.map(file, None).unwrap().unwrap();
        assert_eq!(actual.id, expected.id);
        assert_eq!(actual.programs.len(), expected.programs.len());
        assert_eq!(actual.events.len(), expected.events.len());
        for (left, right) in actual.programs.iter().zip(&expected.programs) {
            assert_eq!(
                (left.id, left.self_base, left.slots.len()),
                (right.id, right.self_base, right.slots.len())
            );
            for (slot, reference) in left.slots.iter().zip(&right.slots) {
                assert_eq!(slot.opcode, reference.opcode);
                assert_eq!(slot.params, reference.params);
                assert!(slot.strings == reference.strings);
            }
        }
    }
}

#[test]
fn battle_commands_harvest_menu_rows_before_dispatch_and_yield_to_turn_start() {
    let mut programs = loader(
        json!([{"id":253},{"id":239},{"id":241},{"id":242}]),
        json!([]),
    );
    let mut vm = EventVm::default();
    programs.register(&mut vm).unwrap();
    let mut db = GameDatabase::default();
    let mut battle = BattleWiring::default();
    assert_eq!(battle.tick(&mut vm, &db, true), None);
    db.set(DbContainer::CData, 18, 73, 0, DbValue::Num(3));
    db.set(DbContainer::CData, 14, 2, 0, DbValue::Num(1));
    db.set(DbContainer::CData, 14, 2, 3, DbValue::Num(7));
    let parent = vm.create_instance(253).unwrap();
    let child = vm.create_instance(239).unwrap();
    vm.find_instance_mut(child).unwrap().parent_id = Some(parent);
    vm.vars.set(340, 1);
    assert_eq!(battle.tick(&mut vm, &db, true), Some(242));
    assert_eq!(
        vm.instances()
            .last()
            .unwrap()
            .self_vars
            .get(Magic::SELF_ARG_BASE),
        2
    );
    assert!(battle.saw_dispatch && battle.saw_caller);
    assert_eq!(battle.menu_selections[0].skill, 7);
    vm.stop_common_events(242);
    vm.vars.set(350, 2);
    assert_eq!(battle.tick(&mut vm, &db, true), Some(241));
    assert_eq!((battle.started_rounds, battle.turn_starts), (1, 1));
}
