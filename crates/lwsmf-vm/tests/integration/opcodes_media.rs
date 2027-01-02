use super::*;

#[derive(Clone, Default)]
struct MediaHost {
    pictures: Rc<RefCell<Vec<PictureCmd>>>,
    sounds: Rc<RefCell<Vec<SoundCmd>>>,
    logs: Recorder,
}
impl Host for MediaHost {
    fn picture(&mut self, cmd: PictureCmd) {
        self.pictures.borrow_mut().push(cmd);
    }
    fn sound(&mut self, cmd: SoundCmd) {
        self.sounds.borrow_mut().push(cmd);
    }
    fn log(&mut self, message: &str) {
        self.logs.record(message);
    }
}

#[test]
fn sound_channels_cell_defaults_tempo_and_raw_stop_duration() {
    let host = MediaHost::default();
    let play = 0x0200_0000;
    let mut vm = start(
        host.clone(),
        vec![
            set(VAR, 6),
            slot(
                140,
                &[play, VAR, 0, 0, 0, -1, VAR],
                &["theme \r\n83\n123\nextra"],
            ),
            slot(140, &[play | 16, 1, 0, 0, 70, 95, -4], &["rain\n50\n50"]),
            slot(140, &[play | 32], &["hit\r"]),
            op(140, &[16, VAR]),
            op(140, &[32, 4, 0, 0, 0, 0]),
        ],
    );
    vm.step_frame().unwrap();
    let sounds = host.sounds.borrow();
    assert_eq!(
        sounds[0],
        SoundCmd {
            channel: SoundChannel::Bgm,
            action: SoundAction::Play,
            file: "theme".into(),
            volume: 83,
            frames: 6,
            loop_point: 6,
            tempo: 123
        }
    );
    assert_eq!(
        sounds[1],
        SoundCmd {
            channel: SoundChannel::Bgs,
            action: SoundAction::Play,
            file: "rain".into(),
            volume: 70,
            frames: 1,
            loop_point: 0,
            tempo: 95
        }
    );
    assert_eq!(
        sounds[2],
        SoundCmd {
            channel: SoundChannel::Se,
            action: SoundAction::Play,
            file: "hit".into(),
            volume: 100,
            frames: 0,
            loop_point: 0,
            tempo: 100
        }
    );
    assert_eq!(
        (sounds[3].action, sounds[3].frames, sounds[4].frames),
        (SoundAction::Stop, VAR, 0)
    );
}

#[test]
fn reserved_channel_logs_only_once_per_instruction() {
    let host = MediaHost::default();
    let mut vm = start(
        host.clone(),
        vec![op(179, &[2]), op(140, &[0x70]), op(498, &[])],
    );
    vm.step_frame().unwrap();
    assert_eq!(host.logs.take().len(), 1);
    let sounds = host.sounds.borrow();
    assert_eq!(sounds.len(), 2);
    assert!(sounds.iter().all(|cmd| cmd.channel == SoundChannel::Bgm));
}

#[test]
fn pictures_preserve_packed_addresses_action_bits_and_animation_tail() {
    let host = MediaHost::default();
    let packed = 0x1000_0000 | VAR;
    let flags = 0x0161_5300;
    let mut vm = start(
        host.clone(),
        vec![
            set(VAR, 6),
            slot(
                150,
                &[flags, VAR, VAR, packed, -1, 7, 8, 0, 0, 0, 0, 0, 0, VAR, 9],
                &[r"image\v[0]"],
            ),
            slot(150, &[0x21, 4], &[r"text\v[0]"]),
            op(150, &[2]),
            op(150, &[3]),
            op(150, &[15]),
            op(150, &[0x40, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, STR]),
        ],
    );
    vm.vars.set_str(0, r"sprite\v[0]");
    vm.step_frame().unwrap();
    let pictures = host.pictures.borrow();
    use PictureAction::*;
    assert_eq!(
        pictures.iter().map(|cmd| cmd.action).collect::<Vec<_>>(),
        [Draw, Move, Erase, DelayReset, Set, Draw]
    );
    assert_eq!(
        pictures[0],
        PictureCmd {
            number: 6,
            kind: 0,
            action: Draw,
            file: "image6".into(),
            text: String::new(),
            args: vec![6, packed, -1, 7, 8, 0, 0, 0, 0, 0, 0, 6, 9],
            anchor: 5,
            animate: vec![6, 9],
            scale_mode: 6,
            blend_mode: 3,
            keep_shift: true,
            relative: true,
            has_span: true
        }
    );
    assert_eq!(pictures[1].text, "text6");
    assert_eq!(pictures[5].file, "sprite6");
}

#[test]
fn routes_effects_raw_party_and_teleport_keep_distinct_operand_layouts() {
    let host = Recorder::default();
    let mut route = op(201, &[VAR]);
    route.move_route = Some(Box::new(MoveRoute {
        animation_frequency: 1,
        behavior_options: 2,
        move_frequency: 3,
        mode: 4,
        move_speed: 5,
        options: 6,
        commands: vec![RouteCommand {
            kind: 8,
            u32_args: vec![-1, 3],
            u8_args: vec![5],
        }],
    }));
    let mut vm = start(
        host.clone(),
        vec![
            set(VAR, 33),
            route,
            op(151, &[VAR, VAR]),
            op(270, &[VAR]),
            op(281, &[VAR]),
            op(290, &[VAR, VAR, VAR]),
            op(130, &[1, VAR, 3, 4, 5]),
            slot(1000, &[5 << 16, 35], &[r"path\v[0]"]),
            set(VAR, 1),
        ],
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.instances()[0].wait, WaitState::Frames(1));
    assert_eq!(
        host.take(),
        [
            "enter 1 true",
            "route 2000000 6 [-1, 3, 5]",
            "color 2000000 33",
            "party [2000000]",
            "scroll [2000000]",
            "effect 2 33 [33, 33, 33]",
            "teleport 1 4 2000000 3 5"
        ]
    );
    vm.step_frame().unwrap();
    assert_eq!(host.take(), ["pro 5 35 path33"]);
    assert_eq!(vm.instances()[0].wait, WaitState::Frames(2));
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 33);
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 1);
}

#[test]
fn transitions_reuse_settings_and_block_only_for_final_phase() {
    let host = Recorder::default();
    let mut vm = start(
        host.clone(),
        vec![
            op(160, &[5, 258]),
            op(161, &[8, 9]),
            op(162, &[1, 2]),
            set(VAR, 7),
        ],
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.transition_phase(), 2);
    assert!(!vm.transition_prepared());
    assert_eq!(
        host.take(),
        [
            "enter 1 true",
            "transition 5 258",
            "transition 5 258",
            "transition 5 258"
        ]
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 0);
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 7);
}

#[test]
fn title_is_deferred_but_end_game_notifies_immediately() {
    for opcode in [174, 175] {
        let host = Recorder::default();
        let mut vm = start(
            host.clone(),
            vec![op(161, &[]), op(opcode, &[]), set(VAR, 1)],
        );
        vm.create_instance(1).unwrap();
        vm.step_frame().unwrap();
        assert_eq!(vm.return_to_title_requested, opcode == 174);
        assert_eq!(vm.end_game_requested, opcode == 175);
        assert!(vm.instances().is_empty());
        assert!(!vm.transition_prepared());
        assert_eq!(vm.vars.get(0), 0);
        if opcode == 174 {
            assert_eq!(host.take(), ["enter 1 true", "transition 0 0"]);
        } else {
            assert_eq!(host.take(), ["enter 1 true", "transition 0 0", "end"]);
        }
        vm.stop_all();
        assert!(!vm.return_to_title_requested && !vm.end_game_requested);
    }
}
