use super::*;

#[test]
fn negative_indices_leave_all_banks_version_and_utf16_budget_unchanged() {
    let mut vars = Variables::default();
    vars.set(0, 11);
    vars.set_sys(0, 22);
    vars.set_str(0, "🍃");
    vars.set_sys_str(0, "abc");
    let version = vars.state_version();
    let remaining = vars.remaining_string_chars();

    for index in [-1, i32::MIN] {
        vars.set(index, 33);
        vars.set_sys(index, 44);
        vars.set_str(index, "ignored");
        vars.set_sys_str(index, "ignored");

        assert_eq!(vars.get(index), 0);
        assert_eq!(vars.get_sys(index), 0);
        assert_eq!(vars.get_str(index), "");
        assert_eq!(vars.get_sys_str(index), "");
        assert_eq!(vars.nums(), [11]);
        assert_eq!(vars.sys_nums(), [22]);
        assert_eq!(vars.strings(), ["🍃"]);
        assert_eq!(vars.sys_strings(), ["abc"]);
        assert_eq!(vars.state_version(), version);
        assert_eq!(vars.total_string_chars(), 5);
        assert_eq!(vars.remaining_string_chars(), remaining);
    }
}

#[test]
fn live_address_access_is_instance_scoped_and_invalidates_changed_numeric_gates() {
    let mut vm = start(NullHost, vec![]);
    let other = vm.create_instance(1).unwrap();
    let version = vm.state_version();
    vm.store_num(1, SELF, 42).unwrap();
    vm.store_num(1, SELF, 42).unwrap();
    vm.store_str(1, SELF + 5, "text").unwrap();
    assert_eq!(vm.state_version(), version + 1);
    assert_eq!(vm.eval_num(other, SELF).unwrap(), 0);
    assert_eq!(vm.eval_str(1, SELF + 5).unwrap(), "text");
    assert_eq!(
        vm.expand_for_instance(1, r"\self[0] \self[5]").unwrap(),
        "42 text"
    );
    vm.stop_instance(1);
    assert_eq!(vm.store_num(1, VAR, 12), Err(VmError::InvalidInstance(1)));
    assert_eq!(vm.vars.get(0), 0);
}

#[test]
fn address_bands_and_flagged_bodies_do_not_alias() {
    use MagicKind::*;
    for (raw, kind, index) in [
        (-1, Opaque, 0),
        (0, Literal, 0),
        (999_999, Literal, 999_999),
        (1_000_000, SelfVar, 0),
        (1_099_999, SelfVar, 99),
        (1_100_000, SelfVar, 100),
        (1_100_105, SelfVar, 205),
        (SELF, SelfVar, 600),
        (1_999_999, SelfVar, 100899),
        (VAR, Var, 0),
        (VAR + 999_999, Var, 999999),
        (STR, StrVar, 0),
        (STR + 999_999, StrVar, 999999),
        (4_000_000, Opaque, 0),
        (8_000_000, Opaque, 0),
        (SYS, SysVar, 0),
        (9_999_999, SysVar, 999999),
        (10_000_000, Opaque, 0),
        (11_000_000, Opaque, 0),
        (i32::MIN | SELF, SelfVar, 600),
        (0x1000_0000 | VAR, Var, 0),
        (0x1000_0000 | STR, Opaque, 0),
        (i32::MIN | SYS, Opaque, 0),
    ] {
        let magic = Magic::decode(raw);
        assert_eq!((magic.kind, magic.index), (kind, index), "{raw}");
        assert_eq!(magic.flags(), (raw as u32 >> 28) as u8);
        assert_eq!(magic.is_storage(), !matches!(kind, Opaque | Literal));
    }
    for raw in [SELF + 5, SELF + 9, STR, 9_100_000, 9_165_535] {
        assert!(Magic::decode(raw).is_string_slot());
    }
    for raw in [SELF + 4, SELF + 10, VAR, SYS, 9_165_536] {
        assert!(!Magic::decode(raw).is_string_slot());
    }
}

#[test]
fn numeric_and_string_access_are_independent() {
    let mut vars = Variables::default();
    let mut bank = SelfVars::default();
    for raw in [VAR, SELF + 5, SYS, STR, 9_100_001, 8_000_000, 3] {
        vars.store_num(raw, &mut bank, 23);
        vars.store_str(raw, &mut bank, "abc");
    }
    for (addr, number, text) in [
        (VAR, 23, "23"),
        (SELF + 5, 23, "abc"),
        (SYS, 23, "abc"),
        (STR, 0, "abc"),
        (9_100_001, 0, "abc"),
        (8_000_000, 8_000_000, ""),
        (3, 3, "3"),
    ] {
        assert_eq!(vars.eval_num(addr, &bank), number);
        assert_eq!(vars.eval_str(addr, &bank), text);
    }
    assert_eq!(vars.get_sys_str(1), "abc");
    assert_eq!(vars.eval_num(VAR | i32::MIN, &bank), 23);
    assert_eq!(vars.eval_num(i32::MIN, &bank), i32::MIN);
}

#[test]
fn sparse_global_banks_restore_with_length_and_version_guards() {
    let mut vars = Variables::default();
    for index in [-1, 65536, i32::MAX] {
        vars.set(index, 1);
        vars.set_sys(index, 2);
        vars.set_str(index, "x");
        vars.set_sys_str(index, "y");
    }
    assert!(
        vars.nums().is_empty()
            && vars.sys_nums().is_empty()
            && vars.strings().is_empty()
            && vars.sys_strings().is_empty()
    );
    vars.set(65535, 9);
    assert_eq!(vars.state_version(), 0);
    vars.set(799, 1);
    vars.set(799, 1);
    vars.set_sys(7, 3);
    assert_eq!(vars.state_version(), 2);
    vars.set_str(2, "🍃");
    vars.set_sys_str(0, "z");
    let nums = vars.snapshot_nums();
    let sys = vars.snapshot_sys_nums();
    let strings = vars.snapshot_strings();
    let labels = vars.snapshot_sys_strings();
    vars.clear();
    assert_eq!((vars.total_string_chars(), vars.get(799)), (0, 0));
    vars.restore(&nums, &strings, &sys, &labels);
    assert_eq!(
        (vars.get(65535), vars.get_sys(7), vars.total_string_chars()),
        (9, 3, 3)
    );
    assert_eq!(vars.strings(), strings);
    assert_eq!(vars.sys_strings(), labels);
    vars.restore(&vec![1; 65537], &[], &[], &[]);
    assert_eq!(vars.nums().len(), 65536);
}

#[test]
fn self_snapshots_detach_both_writers_and_ignore_invalid_indices() {
    let mut bank = SelfVars::default();
    for index in [-1, 1000, i32::MAX] {
        bank.set(index, 3);
        bank.set_str(index, "bad");
        assert_eq!(bank.get(index), 0);
        assert_eq!(bank.get_str(index), "");
    }
    bank.set(999, 41);
    bank.set_str(605, "name");
    let mut copy = bank.clone();
    bank.set(999, 0);
    copy.set_str(605, "next");
    assert_eq!((copy.get(999), bank.get_str(605)), (41, "name"));
    bank.restore(&copy.snapshot_nums(), &copy.snapshot_strings());
    assert_eq!(bank.nums(), copy.nums());
    assert_eq!(bank.strings(), copy.strings());
    assert_eq!(bank.nums().len(), 1000);
}

#[test]
fn shared_budget_counts_each_live_bank_and_releases_capacity() {
    let mut vm = EventVm::default();
    vm.register_program(program(1, vec![]));
    let mut bank = SelfVars::default();
    bank.set_str(605, &"a".repeat(MAX_STRING_CHARS));
    for id in 1..=64 {
        vm.set_common_self(id, bank.clone());
    }
    assert_eq!(vm.vars.remaining_string_chars(), 0);
    vm.vars.set_str(0, "no room");
    assert_eq!(vm.vars.get_str(0), "");
    vm.remove_common_self(64);
    vm.create_instance(1).unwrap();
    assert_eq!(vm.total_string_chars(), Variables::MAX_TOTAL_STRING_CHARS);
    vm.reap_finished();
    assert_eq!(vm.vars.remaining_string_chars(), MAX_STRING_CHARS);
    vm.clear_common_self();
    assert_eq!(vm.total_string_chars(), 0);
}
