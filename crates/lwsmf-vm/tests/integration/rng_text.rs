use super::*;

#[test]
fn retail_sequences_reject_high_draws_and_restore_independent_cursors() {
    let mut rng = WolfRng::new(1, 0);
    for expected in [41, 18467, 6334, 26500, 19169, 15724, 11478, 29358] {
        assert_eq!(rng.next_raw(), expected);
    }
    for expected in [
        16807, 282475249, 1622650073, 984943658, 1144108930, 470211272, 101027544, 1457850878,
        1458777923, 823564440,
    ] {
        assert_eq!(rng.next_event_draw(), expected);
    }
    assert_eq!(rng.draws(), 0);
    let mut restored = WolfRng::default();
    restored.restore_state(
        rng.state(),
        rng.event_state(),
        rng.event_seed(),
        rng.draws(),
    );
    assert_eq!(rng.range(-100, 13), restored.range(13, -100));
    assert_eq!(rng.next_raw(), restored.next_raw());
    assert_eq!(rng, restored);
    rng.restore_state(22227, 0, 0, u64::MAX);
    assert_eq!(rng.range(i32::MIN, i32::MAX), i32::MIN + 16807);
    assert_eq!(rng.draws(), 0);
    assert_eq!(rng.range(4, 4), 4);
    assert_eq!(rng.event_state(), 282475249);
    rng.set_event_seed(0x7fff_ffff);
    assert_eq!(rng.next_event_draw(), 1);
}

#[test]
fn elapsed_time_ignores_pauses_and_backward_samples() {
    let mut clock = GameClock::default();
    assert_eq!(clock.update(100), 0);
    assert_eq!(clock.update(500), 400);
    clock.set_paused(true, 600);
    assert_eq!(clock.update(700), 500);
    clock.set_paused(false, 900);
    assert_eq!(clock.update(800), 500);
    assert_eq!(clock.update(1000), 600);
}

#[test]
fn calendar_carries_once_and_never_clears_the_weekend_flag() {
    let mut vars = Variables::default();
    vars.set(4, 12);
    vars.set(6, 5);
    GameClock::apply_minutes(&mut vars, 130);
    assert_eq!(GameClock::format_time(&vars), "13:70");
    vars.set(4, 23);
    vars.set(5, 59);
    GameClock::apply_minutes(&mut vars, 2);
    assert_eq!(GameClock::format_time(&vars), "0:01");
    assert_eq!((vars.get(6), vars.get(8), vars.get(160)), (6, 25, 0));
    assert_eq!(GameClock::weekday_name(6), "周日");
}

#[test]
fn key_encodings_distinguish_directions_actions_and_pointer_queries() {
    for code in [1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13] {
        assert_eq!(KeyCodes::code(KeyCodes::bits_for_code(code)), code);
    }
    assert_eq!(KeyCodes::code(255), 10);
    assert_eq!(KeyCodes::code(240), 7);
    assert_eq!(
        KeyCodes::from_wolf_bits(0x90),
        KeyCodes::UP | KeyCodes::DOWN
    );
    for (query, accepted) in [
        (1, 240),
        (2, 240),
        (3, 16),
        (4, 32),
        (5, 64),
        (6, 128),
        (7, 48),
        (8, 192),
        (0x70, 7),
        (0, 1023),
    ] {
        assert_eq!(KeyCodes::accepted_host_mask(query), accepted);
    }
    for (query, expected) in [
        (0, 10),
        (0x100, 0),
        (0x200, 0),
        (0x301, 0),
        (0x302, 13),
        (0x303, -2),
        (0x370, 20),
        (0x320, 21),
        (0x340, 22),
    ] {
        assert_eq!(
            KeyCodes::evaluate_poll(query, 0, 1, 7, -2, 13, -2),
            (expected, query == 0x303)
        );
    }
}

#[test]
fn text_expansion_keeps_presentation_escapes_and_prefers_self_strings() {
    let mut inst = instance();
    let mut vars = Variables::default();
    inst.self_vars.set(600, 12);
    inst.self_vars.set(605, 22);
    inst.self_vars.set_str(601, "word");
    vars.set(1, 2);
    vars.set(2, 19);
    vars.set_sys(9, 4);
    vars.set_str(0, r"\v[2]");
    let expand = |text| TextExpander::expand(text, &inst, &vars, None);
    assert_eq!(
        expand(r"\V[\v[1]] \s[0] \CORGv[2] \corgs[0] \csys[9] \sys[9]"),
        "19 19 19 19 4 4"
    );
    assert_eq!(
        expand(r"\Self[0]:\cself_s[5]:\SELF_S[1]:\cself[0]"),
        "12::word:12"
    );
    let untouched = r"\c[1]\f[7]\E\udb[0:0:1]\v[abc]\v[1";
    assert_eq!(expand(untouched), untouched);
    assert_eq!(expand(r"\v[broken[\v[1]"), r"\v[broken[2");
}

#[test]
fn nested_db_fields_preserve_colon_depth_and_speculative_reads() {
    let mut host = Recorder::default();
    let inst = instance();
    let mut vars = Variables::default();
    vars.set(1, 3);
    let result = TextExpander::expand(r"\udb[1:\v[1]:\cdb[0:0:2]]", &inst, &vars, Some(&mut host));
    assert_eq!(result, "2132");
    assert_eq!(host.take(), ["0:0:0:2", "2:1:3:2", "0:0:0:2", "2:1:3:2"]);
    assert_eq!(
        TextExpander::expand(r"\sdb[1:bad]", &inst, &vars, Some(&mut host)),
        "1100"
    );
    assert_eq!(host.take(), ["1:1:0:0"]);
}

#[test]
fn recursion_replacements_and_malformed_inputs_share_finite_limits() {
    let mut host = Recorder::default();
    let inst = instance();
    let mut vars = Variables::default();
    vars.set_str(0, r"x\s[0]");
    assert_eq!(
        TextExpander::expand(r"\s[0]", &inst, &vars, None),
        format!("{}\\s[0]", "x".repeat(64))
    );
    let nested = format!("{}1{}", r"\cdb[0:0:".repeat(48), "]".repeat(48));
    let result = TextExpander::expand(&nested, &inst, &vars, Some(&mut host));
    assert!(!result.is_empty());
    assert!(
        host.take().len()
            <= TextExpander::MAX_TOTAL_EXPANSIONS as usize + TextExpander::MAX_RECURSION_DEPTH
    );
    let broken = r"\v[".repeat(4096);
    assert_eq!(TextExpander::expand(&broken, &inst, &vars, None), broken);
    let huge = format!("\\v[0]{}", "x".repeat(MAX_STRING_CHARS));
    assert_eq!(
        TextExpander::expand(&huge, &inst, &vars, None),
        huge[..MAX_STRING_CHARS]
    );
}
