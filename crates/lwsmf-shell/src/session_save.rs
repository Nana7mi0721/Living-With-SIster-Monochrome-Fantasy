use crate::{Error, Result};
use lwsmf_game::{auto_events::AutoEvents, session_host::Phase, GameSession};
use lwsmf_save::{
    EventSelfVars, SaveCodec, SaveState, SavedAudio, SavedDbNumCell, SavedDbOverlays,
    SavedDbRowCount, SavedDbTextCell, SavedDialogue, SavedInputState, SavedInstance, SavedLoop,
    SavedMapEvent, SavedPicture,
};
use lwsmf_vm::{
    DbContainer, DbValue, Instance, LoopCtx, PictureAction, PictureCmd, SelfBankPolicy, SelfVars,
    SoundAction, SoundChannel, SoundCmd, WaitState,
};
use std::collections::{BTreeMap, HashSet};

fn bank(id: i32, vars: &SelfVars) -> EventSelfVars {
    let nums = vars.nums();
    let strings = vars.strings();
    let end = nums
        .iter()
        .rposition(|value| *value != 0)
        .map_or(0, |pos| pos + 1);
    let text_end = strings
        .iter()
        .rposition(|value| !value.is_empty())
        .map_or(0, |pos| pos + 1);
    EventSelfVars {
        id,
        nums: nums[..end].to_vec(),
        strings: strings[..text_end]
            .iter()
            .map(ToString::to_string)
            .collect(),
        ..Default::default()
    }
}
fn unpack(saved: &EventSelfVars) -> SelfVars {
    let mut vars = SelfVars::default();
    vars.restore(&saved.nums, &saved.strings);
    if let Some(nums) = &saved.num_map {
        for (&key, &value) in nums {
            vars.set(key, value);
        }
    }
    if let Some(strings) = &saved.str_map {
        for (&key, value) in strings {
            vars.set_str(key, value);
        }
    }
    vars
}
fn instance(item: &Instance) -> SavedInstance {
    let mut saved = SavedInstance {
        id: item.id,
        event_id: item.event_id,
        parent_id: item.parent_id,
        pc: item.pc as i32,
        return_to: item.return_to,
        kind: if item.is_common_event() { "ce" } else { "map" }.into(),
        page: -1,
        is_parallel: Some(item.is_parallel),
        self_policy: Some(item.self_policy as i32),
        self_vars: bank(item.event_id, &item.self_vars),
        loops: item
            .loops
            .iter()
            .map(|ctx| SavedLoop {
                block: ctx.block as i32,
                remaining: ctx.remaining,
            })
            .collect(),
        ..Default::default()
    };
    saved.wait_kind = match item.wait {
        WaitState::None => 0,
        WaitState::Frames(frames) => {
            saved.wait_frames = frames;
            1
        }
        WaitState::Message => 2,
        WaitState::Choice(block) => {
            saved.wait_block = block as i32;
            3
        }
        WaitState::Child(id) => {
            saved.wait_child = id;
            4
        }
        WaitState::KeyInput {
            target,
            mask,
            require_release,
        } => {
            saved.wait_key_target = target;
            saved.wait_key_mask = mask;
            saved.wait_frames = require_release as u32;
            5
        }
    };
    saved
}
pub fn capture(session: &GameSession) -> SaveState {
    let vm = &session.vm;
    let world = session.world();
    let mut saved = SaveState {
        play_frames: vm.frame as i64,
        leader_x: world.leader.0,
        leader_y: world.leader.1,
        facing: world.facing,
        vars: vm.vars.snapshot_nums(),
        str_vars: vm.vars.snapshot_strings(),
        sys_vars: vm.vars.snapshot_sys_nums(),
        sys_str_vars: vm.vars.snapshot_sys_strings(),
        rng_state: vm.rng.state(),
        rng_event_state: vm.rng.event_state(),
        rng_event_seed: vm.rng.event_seed(),
        rng_draws: vm.rng.draws(),
        input_state: Some(SavedInputState {
            basic_move_deny: vm.basic_move_deny(),
            basic_all_deny: vm.basic_all_deny(),
            device_deny: vm.device_deny(),
            auto_keys: vm.auto_keys(),
            auto_keys_ttl: vm.auto_keys_ttl(),
        }),
        common_self: vm
            .common_self()
            .iter()
            .map(|(&id, vars)| bank(id, vars))
            .collect(),
        instances: vm.instances().iter().map(instance).collect(),
        ..Default::default()
    };
    saved.common_self.sort_by_key(|bank| bank.id);
    if let Some(map) = &world.map {
        saved.map_id = map.map.id;
        saved.map_file = map.map.file.to_string();
        for event in &map.events {
            let active = event.active.map(|page| page as i32);
            if let Some(item) = saved
                .instances
                .iter_mut()
                .find(|item| Some(item.id) == event.instance_id)
            {
                item.page = active.unwrap_or(-1);
            }
            saved.map_events.push(SavedMapEvent {
                id: event.id,
                active,
                instance_id: event.instance_id,
                runs: event.runs,
                starts: event.starts as i32,
                starts_on_page: event.starts_on_page as i32,
                self_vars: bank(event.id, &event.self_vars),
            });
        }
    } else if world.phase == Phase::NewGame {
        saved.map_file = "Map003.mps".into();
    } else if world.phase == Phase::Title {
        saved.map_file = "TitleMap.mps".into();
    }
    let database = world.database.snapshot_overlays();
    let mut db = SavedDbOverlays::default();
    for ((kind, ty), count) in database.counts() {
        db.row_counts.push(SavedDbRowCount {
            c: kind.into(),
            t: ty,
            n: count,
        });
    }
    for ((kind, ty, row, column), value) in database.cells() {
        match value {
            DbValue::Num(number) => db.nums.push(SavedDbNumCell {
                c: kind.into(),
                t: ty,
                r: row,
                k: column,
                v: *number,
            }),
            DbValue::Str(text) => db.texts.push(SavedDbTextCell {
                c: kind.into(),
                t: ty,
                r: row,
                k: column,
                v: text.clone(),
            }),
        }
    }
    db.nums.sort_by_key(|cell| (cell.c, cell.t, cell.r, cell.k));
    db.texts
        .sort_by_key(|cell| (cell.c, cell.t, cell.r, cell.k));
    db.row_counts.sort_by_key(|cell| (cell.c, cell.t));
    saved.db_overlays = Some(db);
    for cmd in world.pictures.iter() {
        let flags = BTreeMap::from([
            ("blend_mode".into(), cmd.blend_mode.into()),
            ("scale_mode".into(), cmd.scale_mode.into()),
            ("keep_shift".into(), cmd.keep_shift as i32),
            ("relative".into(), cmd.relative as i32),
            ("has_span".into(), cmd.has_span as i32),
        ]);
        saved.pictures.push(SavedPicture {
            number: cmd.number,
            kind: cmd.kind.into(),
            action: cmd.action as i32,
            file: cmd.file.clone(),
            text: cmd.text.clone(),
            args: cmd.args.clone(),
            anchor: cmd.anchor.into(),
            animate: Some(cmd.animate.clone()),
            flags: Some(flags),
            effects_290: None,
        });
    }
    for cmd in world.audio.iter().flatten() {
        saved.audio.push(SavedAudio {
            channel: cmd.channel as i32,
            file: cmd.file.clone(),
            volume: cmd.volume,
            tempo: cmd.tempo,
            loop_: cmd.loop_point >= 0,
            loop_point: cmd.loop_point,
            position_ms: 0,
        });
    }
    let dialogue = &world.dialogue;
    if dialogue.message.is_some() || !dialogue.choices.is_empty() {
        saved.dialogue = Some(SavedDialogue {
            message: dialogue.message.clone(),
            choices: dialogue.choices.clone(),
            allow_cancel: dialogue.allow_cancel,
            pending_choice_index: None,
        });
    }
    saved
}

fn container(kind: i32) -> Result<DbContainer> {
    match kind {
        0 => Ok(DbContainer::CData),
        1 => Ok(DbContainer::Sys),
        2 => Ok(DbContainer::Data),
        _ => Err(Error::Invalid("database")),
    }
}
pub fn restore(session: &mut GameSession, state: &SaveState) -> Result<()> {
    SaveCodec::validate(state)?;
    let invalid = || Error::Invalid("saved execution state");
    let phase = if state.map_id != 0 {
        Phase::Bedroom
    } else if state.map_file == "Map003.mps" {
        Phase::NewGame
    } else {
        Phase::Title
    };
    let mut map = if phase == Phase::Bedroom {
        Some(session.saved_map(&state.map_file, state.map_id)?)
    } else {
        None
    };
    let ids: HashSet<_> = state.instances.iter().map(|item| item.id).collect();
    if ids.len() != state.instances.len() || ids.iter().any(|id| !(1..i32::MAX).contains(id)) {
        return Err(invalid());
    }
    if let Some(map) = &mut map {
        for event in &state.map_events {
            let index = map
                .events
                .iter()
                .position(|item| item.id == event.id)
                .ok_or_else(invalid)?;
            let target = &mut map.events[index];
            if event.active.is_some_and(|page| {
                map.map.events[index]
                    .pages
                    .get(page as usize)
                    .and_then(Option::as_ref)
                    .is_none()
            }) || event.instance_id.is_some_and(|id| !ids.contains(&id))
            {
                return Err(invalid());
            }
            target.active = event.active.map(|page| page as usize);
            target.instance_id = event.instance_id;
            target.runs = event.runs;
            target.starts = event.starts.max(0) as usize;
            target.starts_on_page = event.starts_on_page.max(0) as usize;
            target.self_vars = unpack(&event.self_vars);
        }
    }
    let mut instances = Vec::new();
    for item in &state.instances {
        let program = match item.kind.as_str() {
            "map" => session.saved_program(&state.map_file, item.event_id)?,
            "ce" => session
                .vm
                .get_program(item.event_id)
                .cloned()
                .ok_or_else(invalid)?,
            _ => return Err(invalid()),
        };
        let valid_link = |id| id != item.id && ids.contains(&id);
        if item.pc as usize > program.slots.len()
            || item.parent_id.is_some_and(|id| !valid_link(id))
            || item
                .loops
                .iter()
                .any(|ctx| ctx.block as usize >= program.blocks.len())
        {
            return Err(invalid());
        }
        let mut inst = Instance::new(item.id, program);
        inst.pc = item.pc as usize;
        inst.parent_id = item.parent_id;
        inst.return_to = item.return_to;
        inst.is_parallel = item.is_parallel.unwrap_or(false);
        inst.retain_after_finish = item.page >= 0;
        inst.self_vars = unpack(&item.self_vars);
        inst.self_policy = match item.self_policy.unwrap_or_default() {
            0 => SelfBankPolicy::PersistentAll,
            1 => SelfBankPolicy::PersistentOnFinishOnly,
            2 => SelfBankPolicy::Ephemeral,
            _ => return Err(invalid()),
        };
        inst.loops = item
            .loops
            .iter()
            .map(|ctx| LoopCtx {
                block: ctx.block as usize,
                remaining: ctx.remaining,
            })
            .collect();
        inst.wait = match item.wait_kind {
            0 => WaitState::None,
            1 => WaitState::Frames(item.wait_frames),
            2 => WaitState::Message,
            3 if (item.wait_block as usize) < inst.program.blocks.len() => {
                WaitState::Choice(item.wait_block as usize)
            }
            4 if valid_link(item.wait_child) => WaitState::Child(item.wait_child),
            5 => WaitState::KeyInput {
                target: item.wait_key_target,
                mask: item.wait_key_mask,
                require_release: item.wait_frames != 0,
            },
            _ => return Err(invalid()),
        };
        instances.push(inst);
    }
    let mut database = session.world().database.clone();
    database.clear_overlays();
    if let Some(db) = &state.db_overlays {
        for cell in &db.row_counts {
            database.set_row_count(container(cell.c)?, cell.t, cell.n);
        }
        for cell in &db.nums {
            if !database.set(
                container(cell.c)?,
                cell.t,
                cell.r,
                cell.k,
                DbValue::Num(cell.v),
            ) {
                return Err(invalid());
            }
        }
        for cell in &db.texts {
            if !database.set(
                container(cell.c)?,
                cell.t,
                cell.r,
                cell.k,
                DbValue::Str(cell.v.clone()),
            ) {
                return Err(invalid());
            }
        }
    }
    if state.audio.iter().any(|cmd| !(0..3).contains(&cmd.channel)) {
        return Err(invalid());
    }
    session.reset_for_restore(phase);
    let vm = &mut session.vm;
    vm.frame = state.play_frames as u64;
    vm.vars.restore(
        &state.vars,
        &state.str_vars,
        &state.sys_vars,
        &state.sys_str_vars,
    );
    vm.rng.restore_state(
        state.rng_state,
        state.rng_event_state,
        state.rng_event_seed,
        state.rng_draws,
    );
    if let Some(input) = &state.input_state {
        vm.restore_input_state(
            input.basic_move_deny,
            input.basic_all_deny,
            input.device_deny,
            input.auto_keys,
            input.auto_keys_ttl,
        );
    }
    for saved in &state.common_self {
        vm.set_common_self(saved.id, unpack(saved));
    }
    for inst in instances {
        vm.restore_instance(inst).map_err(|_| invalid())?;
    }
    let auto = AutoEvents::from_vm(vm);
    let world = session.world_mut();
    world.auto_events = auto;
    world.database = database;
    world.map = map;
    world.leader = (state.leader_x, state.leader_y);
    world.facing = state.facing;
    for cmd in &state.pictures {
        let flag = |key: &str| {
            cmd.flags
                .as_ref()
                .and_then(|flags| flags.get(key))
                .copied()
                .unwrap_or_default()
        };
        world.pictures.apply(PictureCmd {
            number: cmd.number,
            kind: cmd.kind as u8,
            action: PictureAction::Draw,
            file: cmd.file.clone(),
            text: cmd.text.clone(),
            args: cmd.args.clone(),
            anchor: cmd.anchor as u8,
            animate: cmd.animate.clone().unwrap_or_default(),
            scale_mode: flag("scale_mode") as u8,
            blend_mode: flag("blend_mode") as u8,
            keep_shift: flag("keep_shift") != 0,
            relative: flag("relative") != 0,
            has_span: flag("has_span") != 0,
        });
    }
    for cmd in &state.audio {
        let index = cmd.channel as usize;
        world.audio[index] = Some(SoundCmd {
            channel: [SoundChannel::Bgm, SoundChannel::Bgs, SoundChannel::Se][index],
            action: SoundAction::Play,
            file: cmd.file.clone(),
            volume: cmd.volume,
            frames: 0,
            loop_point: cmd.loop_point,
            tempo: cmd.tempo,
        });
    }
    if let Some(dialogue) = &state.dialogue {
        world.dialogue.message.clone_from(&dialogue.message);
        world.dialogue.choices.clone_from(&dialogue.choices);
        world.dialogue.allow_cancel = dialogue.allow_cancel;
    }
    session.install_anchors();
    Ok(())
}
