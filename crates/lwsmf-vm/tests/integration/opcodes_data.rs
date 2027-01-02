use super::*;

#[test]
fn unary_compounds_leave_destinations_unchanged_but_still_drain_the_event_stream() {
    let vm = run(vec![
        set(VAR, -10),
        set(VAR + 1, 50),
        op(121, &[VAR, 0, 5, 0x16600, 1]),
        op(121, &[VAR + 1, 1, 2, 0x6700]),
    ]);
    assert_eq!(vm.vars.nums(), [-10, 50]);
    assert_eq!((vm.rng.draws(), vm.rng.event_state()), (3, 1622650073));
}

#[test]
fn arithmetic_guards_wrap_and_ignore_unary_operands() {
    let min = i32::MIN;
    let max = i32::MAX;
    for (kind, left, right, expected) in [
        (0, max, 1, min),
        (1, min, 1, max),
        (2, max, 2, -2),
        (3, min, -1, min),
        (3, 4, 0, 4),
        (4, min, -1, 0),
        (4, -3, 0, -3),
        (4, -7, 3, -1),
        (5, 6, 3, 2),
        (6, -8, 34, -2),
        (7, 1, 2, 3),
        (8, 6, 3, 5),
        (9, 1, -1, min),
        (15, 3, 1, 3),
    ] {
        assert_eq!(EventVm::binary_op(kind, left, right), expected);
        if kind < 5 {
            assert_eq!(
                EventVm::compound((kind as i32 + 1) << 8, left, right),
                expected
            );
        }
    }
    for (kind, left, right, expected) in [
        (0x600, -11, 100, -11),
        (0x700, 12, -100, 12),
        (0x800, min, 0, max),
        (0x900, 0, 1, 900),
        (0xa00, 0, 900, 1000),
        (0xb00, 0, 0, 1000),
        (0xc00, 1, 9, 3000),
    ] {
        assert_eq!(EventVm::compound(kind, left, right), expected);
    }
    let vm = run(vec![
        set(VAR, max),
        add(VAR, 1),
        op(121, &[VAR, 10, 20, 0x600]),
        op(121, &[VAR, 100, 20, 0x700]),
        op(121, &[VAR + 1, min, -1, 0x300c]),
    ]);
    assert_eq!(vm.vars.nums(), [min, min]);
}

#[test]
fn pointers_literal_flags_and_inclusive_random_array_writes() {
    let vm = run(vec![
        set(VAR, VAR + 3),
        set(VAR + 1, VAR + 2),
        set(VAR + 2, 7),
        op(121, &[VAR, VAR + 1, VAR + 2, 0x30]),
        op(121, &[VAR + 4, 1, 10, 0x16000, 2000]),
        op(121, &[VAR + 5, VAR, VAR, 0x0c]),
        op(121, &[VAR]),
    ]);
    assert_eq!(vm.vars.get(3), 14);
    assert_eq!(vm.vars.get(4), 8);
    assert_eq!(vm.vars.get(5), VAR * 2);
    assert_eq!(vm.vars.nums().len(), 1029);
    assert_eq!(vm.rng.draws(), 1025);
}

#[test]
fn string_split_handles_crlf_escape_units_surrogate_pairs_and_pointer_targets() {
    let vm = run(vec![
        slot(122, &[STR], &["a\r\n🍃rest\\c[3]"]),
        op(122, &[STR + 1, 0x301, STR]),
        op(122, &[STR + 2, 0x201, STR]),
        op(122, &[STR + 3, 0x401, STR]),
        op(122, &[STR + 4, 0x501, STR]),
        set(VAR, STR + 5),
        set(VAR + 1, STR),
        op(122, &[VAR, 0x12, VAR + 1]),
        slot(122, &[STR + 5, 0x100], &["!"]),
    ]);
    assert_eq!(
        vm.vars.strings(),
        ["rest", "a", "a", "🍃", r"\c[3]", "rest!"]
    );
}

#[test]
fn regex_metacharacters_are_literal_and_substrings_use_first_marker() {
    let vm = run(vec![
        slot(122, &[STR], &["a.*b.*c"]),
        slot(122, &[STR, 0x900], &[".*", "+"]),
        op(122, &[STR + 1, 1, STR]),
        slot(122, &[STR, 0xa00], &["+"]),
        slot(122, &[STR + 1, 0xb00], &["+"]),
        slot(122, &[STR + 2, 0xb00], &[""]),
        slot(122, &[STR + 3, 0x600], &[".x.y"]),
        slot(122, &[STR + 3, 0x800], &["."]),
    ]);
    assert_eq!(vm.vars.strings(), ["a", "b+c", "<<NotFound>>", "xy"]);
}

#[test]
fn external_text_and_existence_are_host_only_and_empty_on_failure() {
    let mut vm = start(
        Recorder::default(),
        vec![
            slot(122, &[STR, 0x500], &["note"]),
            slot(122, &[STR + 1, 0x500], &["<<GET_FILE_EXIST>>note"]),
            slot(122, &[STR + 2, 0x500], &["absent"]),
            slot(122, &[STR + 3, 0x500], &["<<GET_FILE_EXIST>>absent"]),
        ],
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.strings(), ["line", "1", "", "0"]);
}

#[test]
fn replacement_and_append_stop_at_the_utf16_limit() {
    let mut vm = start(
        NullHost,
        vec![
            slot(122, &[STR, 0x900], &["a", &"🍃".repeat(4096)]),
            slot(122, &[STR, 0x100], &["tail"]),
        ],
    );
    vm.vars.set_str(0, &"a".repeat(65536));
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get_str(0).encode_utf16().count(), MAX_STRING_CHARS);
    assert!(vm.vars.get_str(0).ends_with('🍃'));
}

#[derive(Clone, Default)]
struct DataHost {
    ops: Rc<RefCell<Vec<DbOp>>>,
    saves: Rc<RefCell<Vec<(SaveOp, usize)>>>,
}
impl Host for DataHost {
    fn database(&mut self, op: DbOp) -> Option<DbValue> {
        let result = if op.destination == Some(STR) {
            DbValue::Str("loaded".into())
        } else {
            DbValue::Num(91)
        };
        self.ops.borrow_mut().push(op);
        Some(result)
    }
    fn save_load_with_state(&mut self, op: &mut SaveOp, view: SaveView<'_>) -> Option<i32> {
        self.saves
            .borrow_mut()
            .push((op.clone(), view.instances[0].pc));
        if op.destination == STR + 1 {
            op.loaded_string = Some("saved".into());
        }
        Some(73)
    }
    fn picture_state(&mut self, number: i32, field: i32) -> Option<i32> {
        Some(number + field)
    }
    fn character_state(&mut self, number: i32, field: i32) -> Option<i32> {
        Some(number - field)
    }
    fn engine_state(&mut self, field: i32) -> Option<i32> {
        (field == 9).then_some(41)
    }
}

#[test]
fn database_carries_labels_raw_literals_and_typed_reads() {
    let host = DataHost::default();
    let mut vm = start(
        host.clone(),
        vec![
            set(VAR, 7),
            slot(122, &[SELF + 5], &["word"]),
            slot(
                250,
                &[VAR, 2, 3, 0x170, SELF + 5],
                &["", "type", "", "field"],
            ),
            slot(250, &[1, 2, 3, 0], &[r"\v[0]"]),
            op(250, &[1, 2, 3, 0x1200, STR]),
            op(250, &[1, 2, 3, 0x1000, VAR + 1]),
            op(250, &[1, 2, 3, 0, VAR]),
        ],
    );
    vm.step_frame().unwrap();
    let ops = host.ops.borrow();
    assert_eq!(
        ops[0],
        DbOp {
            container: DbContainer::Sys,
            direction: DbDirection::Write,
            op: 7,
            db_type: 7,
            data_id: 2,
            item_id: 3,
            flags: 0x170,
            destination: None,
            source: Some(DbValue::Str("word".into())),
            type_label: Some("type".into()),
            field_label: Some("field".into())
        }
    );
    assert_eq!(ops[1].source, Some(DbValue::Str(r"\v[0]".into())));
    assert_eq!(ops[2].container, DbContainer::Data);
    assert_eq!(ops[4].source, Some(DbValue::Num(7)));
    assert_eq!((vm.vars.get_str(0), vm.vars.get(1)), ("loaded", 91));
}

#[test]
fn save_capture_advances_before_save_only_and_preserves_indirect_addresses() {
    let host = DataHost::default();
    let mut vm = start(
        host.clone(),
        vec![
            op(220, &[0, 3]),
            op(220, &[1, 3]),
            op(221, &[VAR + 1, STR, VAR, 1]),
            op(221, &[STR + 1, 2, STR]),
            op(222, &[STR + 1, STR, SELF + 5]),
            op(222, &[VAR + 1, 4, VAR]),
        ],
    );
    vm.vars.set(0, VAR + 4);
    vm.vars.set_str(0, "slot");
    vm.step_frame().unwrap();
    let saves = host.saves.borrow();
    assert_eq!(
        saves.iter().map(|entry| entry.1).collect::<Vec<_>>(),
        [1, 1, 2, 3, 4, 5]
    );
    assert_eq!(saves[0].0.file, SaveTarget::Slot(3));
    assert_eq!(saves[2].0.file, SaveTarget::Path("slot".into()));
    assert_eq!(saves[2].0.address, VAR + 4);
    assert_eq!(saves[4].0.string_value.as_deref(), Some("saved"));
    assert!(saves[4].0.is_string && saves[4].0.owner_is_common);
    assert_eq!((saves[5].0.value, saves[5].0.address), (73, VAR));
}

#[test]
fn state_queries_prefer_foreground_and_compound_only_picture_results() {
    let mut vm = start(
        DataHost::default(),
        vec![
            op(124, &[VAR, 0x3000, 17]),
            op(124, &[VAR + 1, 0x3000, 18]),
            op(124, &[VAR + 2, 0x3000, 9]),
            op(124, &[VAR + 3, 0x1200, VAR + 2, 3]),
            op(124, &[VAR + 3, 0x4400, VAR, 1]),
            op(124, &[VAR + 4, 0x4000, 3]),
        ],
    );
    vm.register_program(program(2, vec![op(180, &[1])]));
    vm.create_instance(2).unwrap();
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.nums(), [1, 500002, 41, 19, 3]);
}

#[test]
fn injected_input_is_consumed_once_per_coroutine_and_expires() {
    let mut vm = start(
        Recorder::default(),
        vec![
            op(125, &[1]),
            op(123, &[VAR, 0x90]),
            op(123, &[VAR + 1, 0x10]),
            op(180, &[2]),
        ],
    );
    vm.register_program(program(2, vec![op(123, &[VAR + 2, 0x10]), op(180, &[2])]));
    vm.create_instance(2).unwrap();
    vm.block_on_key_wait = true;
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.nums(), [10, 0, 10]);
    assert_eq!(vm.auto_keys_delivered_count(), 2);
    assert_eq!(vm.auto_keys_ttl(), 1);
    vm.step_frame().unwrap();
    assert_eq!(vm.auto_keys(), 0);
}

#[test]
fn movement_and_device_denials_do_not_filter_mouse_coordinates_as_keys() {
    let mut vm = run(vec![op(126, &[0x180]), op(126, &[0x201])]);
    assert_eq!(vm.movement_deny(), KeyCodes::UP | KeyCodes::OK);
    assert_eq!(vm.filter_key_code(0, 10), 0);
    assert_eq!(vm.filter_key_code(0, 8), 8);
    assert_eq!(vm.filter_key_code(0x301, 10), 10);
    vm.apply_input_permission(0x1000_0101);
    assert_eq!(vm.filter_key_code(0x301, 10), 0);
    vm.restore_input_state(0, 0, true, 1, 40);
    assert_eq!(vm.auto_keys_ttl(), 16);
    assert_eq!(vm.filter_key_code(0, 10), 10);
    vm.reset_input_permissions();
    assert!(!vm.device_deny());
}
