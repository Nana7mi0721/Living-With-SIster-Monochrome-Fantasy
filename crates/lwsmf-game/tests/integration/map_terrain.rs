use super::*;
use lwsmf_game::{
    auto_events::AutoEvents, map_runtime::MapRuntime, map_tile_data::MapTileData, terrain::Terrain,
};
use lwsmf_vm::EventVm;

#[test]
fn layered_autotiles_and_quarter_masks_block_only_their_sides() {
    assert_eq!(Terrain::mask_for(4), 15);
    assert_eq!(Terrain::mask_for(0x14), 10);
    let terrain = Terrain::from_layers(
        2,
        1,
        &[vec![1, u32::MAX], vec![200001, 3]],
        &[0, 16, 32, 240],
    )
    .unwrap();
    assert_eq!(terrain.blocked_mask(0, 0), 3);
    assert!(terrain.is_blocked(0, 0, 1));
    assert!(!terrain.is_blocked(0, 0, 3));
    assert!(terrain.is_solid_cell(1, 0));
    assert!(terrain.is_solid_cell(-1, 0));
    assert!(!terrain.is_blocked(-1, 0, 2));
    assert!(Terrain::new(4097, 1).is_err());
}

#[test]
fn tiles_validate_dimensions_word_alignment_and_layer_length() {
    let input = |width, layer| {
        serde_json::to_vec(&json!({"tilesets":[{"index":1,"passability":"8AAAAA=="}],"maps":[{"id":9,"tileset_id":1,"width":width,"height":1,"layers":[layer]}]})).unwrap()
    };
    for (width, encoded) in [(2, "AAAAAA=="), (1, "AAAA"), (1, "AA==AA=="), (4097, "")] {
        assert!(MapTileData::parse(&input(width, encoded)).is_err());
    }
    let data = MapTileData::parse(&input(1, "AAAAAA==")).unwrap();
    let map = loader(json!([]), json!([{"id":9,"file":"room","events":[]}]))
        .map("room", None)
        .unwrap()
        .unwrap();
    assert!(data.build_terrain(&map).unwrap().is_solid_cell(0, 0));
}

#[test]
fn higher_pages_override_collision_and_touch_only_fires_on_entry() {
    let mut loader = loader(
        json!([]),
        json!([{"id":7,"file":"region/room.mps","width":5,"height":3,"events":[
            {"id":6,"page":0,"trigger":3,"x":2,"y":1,"stats":{"real_instructions":1},"slots":[{"op":0}]},
            {"id":6,"page":1,"features":8,"trigger":2,"trigger_conditions":[{"enabled":true,"operator_code":2,"variable":2000003,"value":1}],"stats":{"real_instructions":1},"slots":[{"op":0}]}
        ]}]),
    );
    let map = loader.map("ROOM.MPS", None).unwrap().unwrap();
    assert!(std::sync::Arc::ptr_eq(
        &map,
        &loader.map("", Some(7)).unwrap().unwrap()
    ));
    let mut runtime = MapRuntime::new(map);
    let mut vm = EventVm::default();
    assert_eq!(runtime.start_pending(&mut vm), 0);
    assert!(!runtime.can_enter(2, 1, None));
    assert!(!runtime.can_enter(-1, 0, Some(2)));
    runtime.touch(&mut vm, (2, 1), (2, 1));
    assert!(!vm.has_event(6));
    runtime.touch(&mut vm, (1, 1), (2, 1));
    assert!(vm.has_event(6));
    vm.step_frame().unwrap();
    vm.vars.set(3, 1);
    assert_eq!(runtime.start_pending(&mut vm), 1);
    assert!(runtime.can_enter(2, 1, None));
    assert!(vm.instances()[0].is_parallel);
    let mut terrain = Terrain::new(5, 3).unwrap();
    terrain.set_tile_blocked(3, 1, 2);
    runtime.terrain = Some(terrain.into());
    assert!(!runtime.move_event(6, 6));
    assert!(runtime.move_event(6, 4));
    assert_eq!(runtime.find(6).unwrap().x, 1);
}

#[test]
fn auto_events_order_by_id_latch_edges_and_replay_painters() {
    let mut loader = loader(
        json!([{"id":216,"run_condition_op_var_val":[2,1,2000001,1],"slots":[{"op":0}]},
        {"id":43,"run_condition_op_var_val":[2,2,2000001,1]},
        {"id":55,"run_condition_op_var_val":[2,2,2000001,1],"slots":[{"op":0}]},
        {"id":15,"run_condition_op_var_val":[2,3,2000001,1],"slots":[{"op":0}]}]),
        json!([]),
    );
    let mut vm = EventVm::default();
    loader.register(&mut vm).unwrap();
    let mut auto = AutoEvents::from_vm(&vm);
    vm.vars.set(1, 1);
    assert_eq!(auto.sync(&mut vm).started, 3);
    assert_eq!(
        vm.instances()
            .iter()
            .map(|inst| inst.event_id)
            .collect::<Vec<_>>(),
        [15, 55, 216]
    );
    vm.step_frame().unwrap();
    assert_eq!(auto.sync(&mut vm).started, 1);
    assert_eq!(auto.starts_for(216), 2);
    assert_eq!(auto.starts_for(55), 1);
    vm.vars.set(1, 0);
    assert_eq!(auto.sync(&mut vm).stopped, 1);
    vm.vars.set(1, 1);
    assert_eq!(auto.sync(&mut vm).started, 2);
}
