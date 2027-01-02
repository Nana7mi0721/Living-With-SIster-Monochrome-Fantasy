use crate::{
    auto_events::AutoEvents,
    battle_wiring::BattleWiring,
    map_runtime::{delta, step, MapRuntime},
    map_tile_data::MapTileData,
    patches::*,
    session_host::{Dialogue, Phase, SessionHost, Snapshot, World},
    Error, GameDatabase, ProgramLoader, Result,
};
use lwsmf_vm::{
    wolf_ids::VAR_BATTLE_ACTIVE, EventVm, KeyCodes, SelfBankPolicy, WaitState, WolfRng,
};
use std::{path::Path, sync::Arc};

pub struct GameSession {
    pub vm: EventVm,
    loader: ProgramLoader,
    tiles: MapTileData,
    pub scripted_input: bool,
    pub auto_pick_choice: bool,
    pub auto_battle_commands: bool,
    action: bool,
}

impl GameSession {
    pub fn open(dir: impl AsRef<Path>, live: bool) -> Result<Self> {
        Self::open_dir(dir.as_ref(), live)
    }
    fn open_dir(dir: &Path, live: bool) -> Result<Self> {
        let loader = ProgramLoader::open(dir)?;
        let project = dir.parent().unwrap_or(dir).join("work/all/BasicData");
        let project = if project.is_dir() {
            project
        } else {
            dir.join("BasicData")
        };
        let database = GameDatabase::load(
            &dir.join("database.json"),
            project.is_dir().then_some(project.as_path()),
        )?;
        let tiles = match MapTileData::load(&dir.join("map_tiles.json")) {
            Ok(tiles) => tiles,
            Err(Error::Format(lwsmf_format::Error::NotFound)) => MapTileData::default(),
            Err(error) => return Err(error),
        };
        Self::new(loader, database, tiles, live)
    }
    pub fn new(
        mut loader: ProgramLoader,
        database: GameDatabase,
        tiles: MapTileData,
        live: bool,
    ) -> Result<Self> {
        let mut vm = EventVm::new(SessionHost::new(database));
        vm.strict_mode = true;
        vm.rng = WolfRng::default();
        vm.set_legacy_oracle_compat_mode(!live);
        loader.register(&mut vm)?;
        Ok(Self {
            vm,
            loader,
            tiles,
            scripted_input: true,
            auto_pick_choice: true,
            auto_battle_commands: true,
            action: false,
        })
    }
    pub fn host(&self) -> &SessionHost {
        self.vm.host_downcast_ref().expect("session host")
    }
    pub fn host_mut(&mut self) -> &mut SessionHost {
        self.vm.host_downcast_mut().expect("session host")
    }
    pub fn world(&self) -> &World {
        &self.host().world
    }
    pub fn world_mut(&mut self) -> &mut World {
        &mut self.host_mut().world
    }
    pub fn frames(&self) -> u64 {
        self.vm.frame
    }
    pub fn var(&self, index: i32) -> i32 {
        self.vm.vars.get(index)
    }
    pub fn pick_choice(&mut self, index: i32) -> bool {
        self.world_mut().dialogue.pick(index)
    }
    pub fn press_action(&mut self) {
        self.action = true;
    }
    pub fn snapshot(&self) -> Snapshot {
        Snapshot::capture(&self.vm, self.world())
    }
    pub fn restore(&mut self, snapshot: &Snapshot) -> Result<()> {
        snapshot.restore(&mut self.vm)?;
        self.action = false;
        self.install_anchors();
        Ok(())
    }
    pub fn verify_round_trip(&mut self) -> Result<()> {
        let snapshot = self.snapshot();
        self.advance_frame()?;
        self.advance_frame()?;
        self.restore(&snapshot)?;
        if !snapshot.matches(&self.vm, self.world()) {
            return Err(Error::Invalid("session round trip"));
        }
        Ok(())
    }
    fn start_program(&mut self, file: &str, event: i32) -> Result<()> {
        let program = self
            .loader
            .map_event(file, event)?
            .ok_or(Error::Invalid("start event"))?;
        self.vm
            .spawn_program(program, None, None, SelfBankPolicy::PersistentAll)
            .ok_or(Error::Invalid("start instance"))?;
        Ok(())
    }
    fn reset(&mut self, phase: Phase) {
        self.vm.stop_all();
        self.vm.clear_common_self();
        self.vm.reset_input_permissions();
        self.vm.reset_diagnostics();
        self.action = false;
        let mut database = std::mem::take(&mut self.world_mut().database);
        database.clear_overlays();
        let auto_events = if phase == Phase::Title {
            AutoEvents::from_vm(&self.vm)
        } else {
            std::mem::take(&mut self.world_mut().auto_events)
        };
        let host = self.host_mut();
        host.teleports.clear();
        host.moves.clear();
        host.begin_input((-1, -1), [false; 3], true);
        let mut world = World::new(database);
        world.phase = phase;
        world.auto_events = auto_events;
        if phase == Phase::NewGame {
            world.pictures = std::mem::take(&mut host.world.pictures);
            world.audio = std::mem::take(&mut host.world.audio);
        }
        host.world = world;
        self.install_anchors();
    }
    pub fn start_title(&mut self) -> Result<()> {
        self.reset(Phase::Title);
        self.vm.vars.clear();
        self.vm.frame = 0;
        self.vm.rng = WolfRng::default();
        self.start_program("TitleMap.mps", 2)
    }
    fn teleport(&mut self, (target, row, x, y): (i32, i32, i32, i32)) -> Result<()> {
        if !matches!(target, -1 | 0) {
            return Ok(());
        }
        if row == 3 {
            if self.world().phase == Phase::Title {
                self.reset(Phase::NewGame);
                self.start_program("Map003.mps", 1)?;
            }
            return Ok(());
        }
        let file = self
            .world()
            .database
            .read_text(lwsmf_vm::DbContainer::Sys, 0, row, 0)
            .to_owned();
        let Some(map) = self.loader.map(&file, file.is_empty().then_some(row))? else {
            return Ok(());
        };
        if self.world().map_id() == map.id && self.world().leader == (x, y) {
            return Ok(());
        }
        self.vm.stop_all();
        let leader = (
            x.clamp(0, map.width.saturating_sub(1).max(0)),
            y.clamp(0, map.height.saturating_sub(1).max(0)),
        );
        let mut runtime = MapRuntime::new(map);
        runtime.terrain = self.tiles.build_terrain(&runtime.map).map(Arc::new);
        runtime.start_pending(&mut self.vm);
        let world = self.world_mut();
        world.map = Some(runtime);
        world.leader = leader;
        world.phase = Phase::Bedroom;
        world.dialogue = Dialogue::default();
        world.refresh.set(false);
        self.install_anchors();
        Ok(())
    }
    pub fn saved_map(&mut self, file: &str, id: i32) -> Result<MapRuntime> {
        let map = self
            .loader
            .map(file, Some(id))?
            .ok_or(Error::Invalid("saved map"))?;
        let mut runtime = MapRuntime::new(map);
        runtime.terrain = self.tiles.build_terrain(&runtime.map).map(Arc::new);
        Ok(runtime)
    }

    pub fn saved_program(
        &mut self,
        file: &str,
        event: i32,
    ) -> Result<Arc<lwsmf_vm::CompiledProgram>> {
        self.loader
            .map_event(file, event)?
            .ok_or(Error::Invalid("saved event"))
    }

    pub fn reset_for_restore(&mut self, phase: Phase) {
        self.reset(phase);
    }

    pub fn install_anchors(&mut self) {
        self.vm.should_skip_call = None;
        self.vm.on_instance_finished = None;
        if !self.vm.resume_on_child_return {
            return;
        }
        let Some(anchors) = self
            .world()
            .map
            .as_ref()
            .and_then(|map| bedroom_anchors(&map.map))
        else {
            return;
        };
        let flag = self.world().refresh.clone();
        self.vm.should_skip_call = Some(Box::new(move |caller, target| {
            if !caller.is_common_event() && caller.event_id == BEDROOM_EVENT_ID {
                if target == BEDROOM_MENU_EXIT_EVENT_ID && caller.pc == anchors.menu_caller_pc {
                    flag.set(false);
                }
                if target == BEDROOM_REFRESH_EVENT_ID && caller.pc == anchors.refresh_caller_pc {
                    return flag.replace(false);
                }
            } else if !matches!(target, BEDROOM_REFRESH_EVENT_ID | 232 | 218) {
                flag.set(false);
            }
            false
        }));
        let flag = self.world().refresh.clone();
        self.vm.on_instance_finished = Some(Box::new(move |vm, inst| {
            if inst.is_common_event()
                && inst.event_id == BEDROOM_REFRESH_EVENT_ID
                && vm.instances().iter().any(|other| {
                    !other.is_common_event()
                        && other.event_id == BEDROOM_EVENT_ID
                        && other.pc == anchors.refresh_finished_caller_pc
                        && matches!(other.wait, WaitState::Child(_))
                })
            {
                flag.set(true);
            }
        }));
    }
    pub fn move_leader(&mut self, facing: i32) -> bool {
        let direction = match facing {
            2 => KeyCodes::DOWN,
            4 => KeyCodes::LEFT,
            6 => KeyCodes::RIGHT,
            8 => KeyCodes::UP,
            _ => return false,
        };
        if self.vm.movement_deny() & direction != 0 {
            return false;
        }
        let Some(mut map) = self.world_mut().map.take() else {
            return false;
        };
        let from = self.world().leader;
        let (dx, dy) = delta(facing);
        let to = (from.0.saturating_add(dx), from.1.saturating_add(dy));
        let moved = map.can_enter(to.0, to.1, Some(step(dx, dy)));
        map.touch(&mut self.vm, from, to);
        let world = self.world_mut();
        world.facing = facing;
        world.map = Some(map);
        if moved {
            world.leader = to;
        }
        moved
    }
    fn apply_routes(&mut self) {
        for (target, route) in std::mem::take(&mut self.host_mut().moves) {
            for command in route.commands {
                let facing = match command.kind {
                    0 => 2,
                    1 => 4,
                    2 => 6,
                    3 => 8,
                    _ => continue,
                };
                if target == -2 {
                    self.move_leader(facing);
                } else if let Some(map) = &mut self.world_mut().map {
                    map.move_event(target, facing);
                }
            }
        }
    }
    fn schedule(&mut self, action: bool) {
        let live = self.vm.resume_on_child_return;
        let world = self.world_mut();
        let mut auto = std::mem::take(&mut world.auto_events);
        let mut battle = std::mem::take(&mut world.battle);
        let db = std::mem::take(&mut world.database);
        let mut map = world.map.take();
        auto.loop_visual_painters = live;
        auto.sync(&mut self.vm);
        battle.tick(&mut self.vm, &db, self.auto_battle_commands);
        self.vm.can_step_parallel_instance = None;
        if let Some(map) = &mut map {
            if action {
                let (x, y) = self.world().leader;
                let facing = self.world().facing;
                map.action(&mut self.vm, x, y, facing);
            }
            if live {
                let invalid = map.invalid_parallel(&self.vm);
                if !invalid.is_empty() {
                    self.vm.can_step_parallel_instance =
                        Some(Box::new(move |inst| !invalid.contains(&inst.id)));
                }
            }
        }
        let world = self.world_mut();
        world.auto_events = auto;
        world.battle = battle;
        world.database = db;
        world.map = map;
    }
    pub fn advance_frame(&mut self) -> Result<()> {
        if self.world().phase == Phase::Boot {
            return Ok(());
        }
        if self.scripted_input {
            self.world_mut().dialogue.dismiss();
            if self.auto_pick_choice {
                self.pick_choice(0);
            }
        }
        let action = std::mem::take(&mut self.action)
            && self.world().dialogue.message.is_none()
            && self.world().dialogue.choices.is_empty()
            && self.vm.basic_all_deny() & KeyCodes::OK == 0;
        self.schedule(action);
        let active = self.var(VAR_BATTLE_ACTIVE) != 0;
        self.vm.step_frame()?;
        if self.vm.return_to_title_requested {
            return self.start_title();
        }
        if self.vm.end_game_requested {
            return Ok(());
        }
        self.apply_routes();
        if let Some(mut map) = self.world_mut().map.take() {
            map.start_pending(&mut self.vm);
            self.world_mut().map = Some(map);
        }
        if self.vm.resume_on_child_return && active && self.var(VAR_BATTLE_ACTIVE) == 0 {
            BattleWiring::stop(&mut self.vm);
            for (first, last) in BATTLE_EXIT_PICTURE_SPANS {
                self.world_mut().pictures.erase_span(first, last);
            }
        }
        if SessionHost::load_slot(&mut self.vm)? {
            self.install_anchors();
        } else if let Some(teleport) = std::mem::take(&mut self.host_mut().teleports).pop() {
            self.teleport(teleport)?;
        }
        SessionHost::load_system_data(&mut self.vm);
        if !self.vm.foreground_busy() {
            if let Some((event, args, strings)) = self.world_mut().reserved.pop_front() {
                self.vm.start_event_with_args(event, &args, &strings, false);
            }
        }
        if self.world().phase == Phase::Title
            && self.world().dialogue.message.is_none()
            && self.world().dialogue.choices.is_empty()
            && !self.vm.foreground_busy()
        {
            self.vm.vars.set(499, 0);
            self.start_program("TitleMap.mps", 2)?;
        }
        if !self
            .vm
            .instances()
            .iter()
            .any(|inst| inst.event_id == BEDROOM_EVENT_ID && !inst.is_common_event())
        {
            self.world().refresh.set(false);
        }
        Ok(())
    }
}
