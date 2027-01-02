use super::*;

#[test]
fn numeric_branch_matrix_includes_equality_fallback_for_operations_seventeen_to_nineteen() {
    for operation in 0..=19 {
        for (left, right) in [(4, 2), (1, 3), (2, 2), (0, 0)] {
            let expect = match operation {
                0 => left > right,
                1 => left >= right,
                3 => left <= right,
                4 => left < right,
                5 => left != right,
                6 => left & right != 0,
                _ => left == right,
            };
            let vm = run(vec![
                set(VAR, left),
                op(111, &[1, VAR, right, operation]),
                op(401, &[1]),
                set(VAR + 1, 10),
                op(420, &[]),
                set(VAR + 1, 20),
                op(499, &[]),
            ]);
            assert_eq!(
                vm.vars.get(1),
                if expect { 10 } else { 20 },
                "{left} op {operation} {right}"
            );
        }
    }
}

#[test]
fn string_condition_uses_packed_rhs_offsets_and_optional_else() {
    for (operation, rhs, expected) in [
        (0, "abc", 1),
        (1, "def", 1),
        (2, "b", 1),
        (3, "a", 1),
        (3, "b", 2),
        (4, "abc", 1),
    ] {
        let vm = run(vec![
            slot(122, &[STR], &["abc"]),
            slot(122, &[STR + 1], &[rhs]),
            op(112, &[0x11, (operation << 28) | 0x0100_0000 | STR, STR + 1]),
            op(401, &[1]),
            set(VAR, 1),
            op(420, &[]),
            set(VAR, 2),
            op(499, &[]),
        ]);
        assert_eq!(vm.vars.get(0), expected);
    }
    let vm = run(vec![
        slot(122, &[STR], &["hello"]),
        slot(112, &[2, 0x0100_0000 | STR, STR], &["", r"\s[0]"]),
        op(401, &[2]),
        set(VAR, 1),
        op(499, &[]),
        slot(112, &[1, STR], &["bad"]),
        op(420, &[]),
        set(VAR, 2),
        op(499, &[]),
    ]);
    assert_eq!(vm.vars.get(0), 1);
}

#[test]
fn nested_counted_and_infinite_loops_share_continue_and_break_targets() {
    let vm = run(vec![
        op(179, &[3]),
        op(170, &[]),
        add(VAR, 1),
        op(171, &[]),
        set(VAR, 0),
        op(498, &[]),
        op(176, &[]),
        set(VAR, 0),
        op(498, &[]),
        op(179, &[0]),
        set(VAR, 0),
        op(498, &[]),
        op(179, &[2]),
        add(VAR, 1),
        op(498, &[]),
    ]);
    assert_eq!(vm.vars.get(0), 5);
    assert!(vm.instances().is_empty());
    for opcode in [172, 173] {
        let vm = run(vec![set(VAR, 1), op(opcode, &[]), set(VAR, 2)]);
        assert_eq!(vm.vars.get(0), 1);
    }
}

#[test]
fn expanded_goto_targets_last_label_and_unwinds_only_exited_loops() {
    let vm = run(vec![
        op(179, &[2]),
        op(170, &[]),
        slot(213, &[], &[r"tag\v[1]"]),
        op(498, &[]),
        slot(212, &[], &["tag0"]),
        set(VAR, 8),
        slot(212, &[], &["tag0"]),
        add(VAR, 1),
        op(498, &[]),
        slot(213, &[], &["absent"]),
        set(VAR, 10),
    ]);
    assert_eq!(vm.vars.get(0), 2);
    assert!(vm.instances().is_empty());
}

#[test]
fn call_target_modes_and_pending_return_follow_raw_argument_counts() {
    for (raw, legacy, live) in [
        (-1, None, None),
        (2, Some(2), Some(2)),
        (500_003, Some(3), Some(3)),
        (600_099, Some(99), Some(9)),
        (600_000, Some(0), None),
        (700_000, Some(700_000), Some(700_000)),
    ] {
        assert_eq!(EventVm::resolve_call_target(raw, 10, false), legacy);
        assert_eq!(EventVm::resolve_call_target(raw, 10, true), live);
    }
    let records = Recorder::default();
    let mut vm = start(
        records.clone(),
        vec![
            set(VAR, 500_002),
            slot(
                210,
                &[VAR, 0x0100_0051, 5, 0, 0, 0, 0, 0, VAR + 1],
                &["", "name", "two", "three", "four", "ignored"],
            ),
            add(VAR + 1, 10),
            op(211, &[VAR, 1, VAR + 1]),
        ],
    );
    let mut child = program(2, vec![add(SELF, 1)]);
    child.return_value_id = 0;
    vm.register_program(child);
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(1), 6);
    assert!(vm.instances()[0].just_resumed_from_child);
    assert_eq!(vm.common_self()[&2].get_str(605), "name");
    assert_eq!(vm.common_self()[&2].get_str(609), "");
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(1), 16);
    assert_eq!(
        records.take(),
        [
            "enter 1 true",
            r#"call 2 [5] ["name", "two", "three", "four"]"#,
            "enter 2 false",
            "reserve 2 [16] []"
        ]
    );
}

#[test]
fn live_relative_and_named_calls_expand_only_host_nameplate_arguments() {
    let records = Recorder::default();
    let mut vm = start(
        records.clone(),
        vec![
            set(VAR, 3),
            op(210, &[600_101]),
            slot(300, &[0, 0x1010, 0], &["speaker", r"\v[0]"]),
            op(211, &[600_099]),
            set(VAR, 9),
        ],
    );
    vm.set_legacy_oracle_compat_mode(false);
    vm.register_program(program(2, vec![add(VAR, 1)]));
    let mut speaker = program(264, vec![]);
    speaker.title = "speaker".into();
    vm.register_program(speaker);
    vm.should_skip_call = Some(Box::new(|_, target| target == 264));
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 9);
    assert_eq!(vm.common_self()[&264].get_str(605), r"\v[0]");
    assert_eq!(
        records.take(),
        [
            "enter 1 true",
            "call 2 [] []",
            "enter 2 false",
            r#"call 264 [] ["4"]"#,
            "enter 264 false",
            "reserve 0 [] []"
        ]
    );
}

#[test]
fn paired_choice_inverts_cancel_bit_and_cancellation_uses_its_own_case() {
    let records = Recorder::default();
    let mut vm = start(
        records.clone(),
        vec![
            slot(101, &[], &["@12Pick"]),
            slot(102, &[16], &[r"\v[0]", "next"]),
            op(402, &[2]),
            set(VAR, 1),
            op(421, &[]),
            set(VAR, 2),
            op(499, &[]),
            op(105, &[]),
        ],
    );
    vm.step_frame().unwrap();
    assert_eq!(
        records.take(),
        [
            "enter 1 true",
            "message Pick Some(12) true",
            r#"choices ["0", "next"] false"#
        ]
    );
    assert_eq!(vm.instances()[0].wait, WaitState::Choice(0));
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 2);
    assert_eq!(records.take(), ["close"]);
    let mut vm = run(vec![
        slot(102, &[], &["pick"]),
        op(402, &[2]),
        set(VAR, 5),
        op(421, &[]),
        set(VAR, 6),
        op(499, &[]),
    ]);
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 5);
}

#[test]
fn message_dismissal_precedes_nonzero_frame_wait_and_debug_callbacks() {
    let records = Recorder::default();
    let mut vm = start(
        records.clone(),
        vec![
            slot(101, &[], &["@9999999999999Hi"]),
            op(180, &[0]),
            set(VAR, 7),
            slot(106, &[], &[r"\v[0]"]),
            op(107, &[]),
        ],
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.instances()[0].wait, WaitState::Message);
    vm.step_frame().unwrap();
    assert_eq!(vm.instances()[0].wait, WaitState::Frames(1));
    vm.step_frame().unwrap();
    assert_eq!(
        records.take(),
        [
            "enter 1 true",
            "message Hi None false",
            "close",
            "wait 1",
            "7",
            "clear"
        ]
    );
}

struct Keys(std::collections::VecDeque<i32>);
impl Host for Keys {
    fn key_code(&mut self, _mask: u32) -> i32 {
        self.0.pop_front().unwrap_or_default()
    }
}

#[test]
fn live_key_wait_requires_release_but_legacy_polls_once() {
    for legacy in [true, false] {
        let mut vm = start(
            Keys([10, 10, 0, 11].into()),
            vec![op(123, &[VAR, 0x90]), set(VAR + 1, 1)],
        );
        vm.set_legacy_oracle_compat_mode(legacy);
        vm.step_frame().unwrap();
        if legacy {
            assert_eq!(vm.vars.get(0), 10);
        } else {
            assert_eq!(
                vm.instances()[0].wait,
                WaitState::KeyInput {
                    target: VAR,
                    mask: 0x90,
                    require_release: true
                }
            );
            vm.step_frame().unwrap();
            vm.step_frame().unwrap();
            assert_eq!(vm.vars.get(1), 0);
            vm.step_frame().unwrap();
            assert_eq!(vm.vars.get(0), 11);
        }
        assert_eq!(vm.vars.get(1), 1);
    }
}
