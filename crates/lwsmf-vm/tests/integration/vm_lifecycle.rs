use super::*;

#[test]
fn runtime_flags_prefer_canonical_values_even_when_explicitly_disabled() {
    let config = CoreRuntimeConfig::from_lookup(|name| match name {
        "LWSMF_TRACE_AUTO" => Some("0".into()),
        "LWSMF_LIVE_RNG" => Some(" ".into()),
        "LWsmf_TRACE_AUTO" | "WOLF_LIVE_RNG" => Some("1".into()),
        _ => None,
    });
    assert!(!config.trace_auto_events);
    assert!(!config.live_rng);

    let canonical = CoreRuntimeConfig::from_lookup(|name| match name {
        "LWSMF_TRACE_AUTO" | "LWSMF_LIVE_RNG" => Some("1".into()),
        "LWsmf_TRACE_AUTO" | "WOLF_LIVE_RNG" => Some("0".into()),
        _ => None,
    });
    assert!(canonical.trace_auto_events);
    assert!(canonical.live_rng);

    let legacy = CoreRuntimeConfig::from_lookup(|name| match name {
        "LWsmf_TRACE_AUTO" => Some("1".into()),
        "WOLF_LIVE_RNG" => Some(" live ".into()),
        _ => None,
    });
    assert!(legacy.trace_auto_events);
    assert!(legacy.live_rng);

    let mixed = CoreRuntimeConfig::from_lookup(|name| match name {
        "LWSMF_TRACE_AUTO" | "WOLF_LIVE_RNG" => Some("1".into()),
        _ => None,
    });
    assert!(mixed.trace_auto_events);
    assert!(mixed.live_rng);
}

#[test]
fn concrete_host_state_survives_swaps_and_auto_events_invalidate_explicitly() {
    struct SessionHost {
        held: u32,
    }
    impl Host for SessionHost {
        fn key_code(&mut self, _mask: u32) -> i32 {
            KeyCodes::code(self.held)
        }
    }

    let mut vm = EventVm::new(SessionHost { held: 0 });
    let version = vm.state_version();
    vm.host_downcast_mut::<SessionHost>().unwrap().held = KeyCodes::OK;
    assert_eq!(vm.host.key_code(0), KeyCodes::CODE_OK);
    let session = vm.swap_host(Box::new(NullHost));
    assert!(vm.host_downcast_ref::<SessionHost>().is_none());
    assert!(vm.host_downcast_mut::<SessionHost>().is_none());
    assert_eq!(vm.host.key_code(0), 0);
    vm.swap_host(session);
    assert_eq!(
        vm.host_downcast_ref::<SessionHost>().unwrap().held,
        KeyCodes::OK
    );
    assert_eq!(vm.state_version(), version);
    vm.invalidate_auto_events();
    assert_eq!(vm.state_version(), version + 1);
}

#[test]
fn restored_waits_fail_closed_for_missing_blocks_and_stopped_children_wake_callers() {
    let mut vm = start(NullHost, vec![op(210, &[2]), set(VAR, 7)]);
    vm.register_program(program(2, vec![op(180, &[5])]));
    vm.step_frame().unwrap();
    assert_eq!(vm.instances()[0].wait, WaitState::Child(2));
    vm.stop_instance(2);
    assert!(vm.instances()[0].just_resumed_from_child);
    let mut restored = vm.instances()[0].clone();
    restored.id = 3;
    restored.wait = WaitState::Choice(usize::MAX);
    vm.restore_instance(restored).unwrap();
    vm.poll_waits();
    assert!(vm.find_instance(3).unwrap().finished());
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 7);
    assert!(vm.instances().is_empty());
}

#[test]
fn strict_fault_keeps_pc_and_lenient_resume_does_not_poison_other_instances() {
    let mut vm = start(NullHost, vec![op(876, &[]), set(VAR, 3)]);
    vm.register_program(program(2, vec![set(VAR + 1, 4)]));
    vm.create_instance(2).unwrap();
    vm.strict_mode = true;
    let error = vm.step_frame().unwrap_err();
    assert_eq!(error.to_string(), "unhandled opcode 876 at event 1 pc 0");
    assert!(vm.faulted());
    assert_eq!(vm.instances()[0].pc, 0);
    vm.reset_diagnostics();
    vm.lenient_unknown_opcode = true;
    vm.step_frame().unwrap();
    assert_eq!(vm.unhandled_opcode_count, 1);
    assert!(!vm.faulted());
    assert_eq!(vm.vars.nums(), [3, 4]);
    let mut other = start(NullHost, vec![op(777, &[]), op(888, &[]), set(VAR, 5)]);
    other.step_frame().unwrap();
    assert_eq!(other.unhandled_opcode_count, 2);
    assert_eq!(other.vars.get(0), 5);
    assert_eq!(
        other.fault_reason.as_deref(),
        Some("unhandled opcode 777 at event 1 pc 0")
    );
}

#[test]
fn pre_dispatch_trace_and_finish_observer_see_suspended_parent_before_wakeup() {
    let log = Recorder::default();
    let mut vm = start(
        log.clone(),
        vec![set(VAR, 2), op(210, &[500_002]), add(VAR, 2)],
    );
    vm.register_program(program(2, vec![set(SELF, 3)]));
    vm.resume_on_child_return = true;
    let steps = log.clone();
    vm.step_hook = Some(Box::new(move |vm, inst, pc| {
        assert_eq!(pc, inst.pc);
        steps.record(format!("{}:{pc}={}", inst.event_id, vm.vars.get(0)));
    }));
    let ends = log.clone();
    vm.on_instance_finished = Some(Box::new(move |vm, inst| {
        assert!(vm.find_instance(inst.id).is_none());
        if let Some(id) = inst.parent_id {
            assert_eq!(
                vm.find_instance(id).unwrap().wait,
                WaitState::Child(inst.id)
            );
        }
        ends.record(format!(
            "done {} {}",
            inst.event_id,
            inst.self_vars.get(600)
        ));
    }));
    vm.step_frame().unwrap();
    assert_eq!(
        log.take(),
        [
            "enter 1 true",
            "1:0=0",
            "1:1=2",
            "call 2 [] []",
            "enter 2 false",
            "2:0=2",
            "done 2 3",
            "1:2=2",
            "done 1 0"
        ]
    );
    assert_eq!(vm.vars.get(0), 4);
    assert_eq!(vm.entered_instance_count(), 0);
}

#[test]
fn per_instance_and_total_budgets_rotate_the_next_frame() {
    let mut vm = start(NullHost, vec![op(170, &[]), add(SELF, 1), op(498, &[])]);
    for _ in 0..4 {
        vm.create_instance(1).unwrap();
    }
    let count = Rc::new(std::cell::Cell::new(0));
    let trace = count.clone();
    vm.step_hook = Some(Box::new(move |_, _, _| trace.set(trace.get() + 1)));
    vm.step_frame().unwrap();
    assert_eq!(count.get(), EventVm::FRAME_BUDGET);
    assert_eq!(vm.instances()[0].self_vars.get(600), 25000);
    assert_eq!(vm.instances()[4].pc, 0);
    vm.step_frame().unwrap();
    assert_eq!(count.get(), 2 * EventVm::FRAME_BUDGET);
    assert_eq!(vm.instances()[4].self_vars.get(600), 25000);
    assert_eq!(vm.instances()[3].self_vars.get(600), 25000);
}

#[test]
fn child_resume_does_not_replenish_an_exhausted_coroutine() {
    let mut vm = start(NullHost, vec![op(170, &[]), add(SELF, 1), op(498, &[])]);
    vm.register_program(program(2, vec![op(210, &[3]), set(VAR, 5)]));
    vm.register_program(program(3, vec![]));
    vm.create_instance(2).unwrap();
    vm.resume_on_child_return = true;
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 5);
    assert_eq!(vm.instances()[0].self_vars.get(600), 25000);
}

#[test]
fn invalid_spawns_do_not_block_and_call_depth_is_bounded() {
    let mut vm = run(vec![
        op(210, &[-1]),
        op(210, &[500_099]),
        slot(300, &[], &["missing"]),
        set(VAR, 7),
    ]);
    assert_eq!(vm.rejected_spawn_count, 3);
    assert_eq!(vm.vars.get(0), 7);
    vm.reset_diagnostics();
    vm.register_program(program(4, vec![op(210, &[4])]));
    vm.create_instance(4).unwrap();
    vm.step_frame().unwrap();
    assert_eq!(vm.rejected_spawn_count, 1);
    assert_eq!(vm.instances().len(), EventVm::MAX_CALL_DEPTH);
    vm.stop_instance(vm.instances()[0].id);
    assert!(vm.instances().is_empty());
}

#[test]
fn forced_stop_cascades_and_respects_private_bank_policy() {
    for policy in [
        SelfBankPolicy::PersistentAll,
        SelfBankPolicy::PersistentOnFinishOnly,
        SelfBankPolicy::Ephemeral,
    ] {
        let mut vm = EventVm::default();
        vm.register_program(program(1, vec![op(210, &[2])]));
        vm.register_program(program(2, vec![op(180, &[10])]));
        let mut initial = SelfVars::default();
        initial.set(600, 1);
        vm.set_common_self(1, initial);
        let id = vm.spawn(1, None, None, policy).unwrap();
        let parent = vm.find_instance_mut(id).unwrap();
        assert_eq!(
            parent.self_vars.get(600),
            i32::from(policy != SelfBankPolicy::Ephemeral)
        );
        parent.self_vars.set(600, 5);
        vm.step_frame().unwrap();
        assert_eq!(vm.instances().len(), 2);
        vm.stop_common_events(1);
        assert!(vm.instances().is_empty());
        assert_eq!(
            vm.common_self()[&1].get(600),
            if policy == SelfBankPolicy::PersistentAll {
                5
            } else {
                1
            }
        );
    }
}

#[test]
fn restore_rejects_collisions_wraps_ids_and_retains_map_pages() {
    let mut vm = EventVm::default();
    let mut page = program(1, vec![set(1_100_000, 3)]);
    page.self_base = 100;
    let source = Arc::new(page);
    let compiled = Arc::new(CompiledProgram::new(source.clone()));
    assert!(Arc::ptr_eq(compiled.source(), &source));
    let mut saved = Instance::new(i32::MAX - 1, compiled.clone());
    saved.retain_after_finish = true;
    vm.restore_instance(saved.clone()).unwrap();
    assert!(vm.restore_instance(saved).is_err());
    for invalid in [0, -1, i32::MAX] {
        assert!(vm
            .restore_instance(Instance::new(invalid, compiled.clone()))
            .is_err());
    }
    assert_eq!(
        vm.spawn_program(compiled, None, None, SelfBankPolicy::PersistentAll),
        Some(1)
    );
    vm.step_frame().unwrap();
    assert_eq!(vm.instances().len(), 1);
    assert!(!vm.foreground_busy());
    assert_eq!(vm.instances()[0].self_vars.get(100), 3);
    assert!(vm.common_self().is_empty());
}

#[test]
fn parallel_gate_applies_only_at_entry_and_manual_budget_stops_before_dispatch() {
    let mut vm = start(NullHost, vec![set(VAR, 4), set(VAR, 5)]);
    vm.find_instance_mut(1).unwrap().is_parallel = true;
    vm.can_step_parallel_instance = Some(Box::new(|_| false));
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 0);
    let mut budget = 1;
    assert_eq!(vm.step_instance(1, &mut budget).unwrap(), Signal::Continue);
    assert_eq!(budget, 0);
    assert_eq!(vm.vars.get(0), 4);
    vm.step_frame().unwrap();
    assert_eq!(vm.vars.get(0), 5);
    assert_eq!(vm.entered_instance_count(), 0);
}
