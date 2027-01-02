use crate::{program_loader::compile, terrain::Terrain};
use lwsmf_format::lwsbin::{MapEvent, MapPage, MapTrigger, ParsedMap};
use lwsmf_vm::{CompiledProgram, EventVm, Magic, MagicKind, SelfBankPolicy, SelfVars, WaitState};
use std::sync::Arc;

#[derive(Clone, Debug)]
pub struct MapEventState {
    pub id: i32,
    pub x: i32,
    pub y: i32,
    pub direction: i32,
    pub active: Option<usize>,
    pub instance_id: Option<i32>,
    pub runs: bool,
    pub starts: usize,
    pub starts_on_page: usize,
    pub self_vars: SelfVars,
}

#[derive(Clone)]
pub struct MapRuntime {
    pub map: Arc<ParsedMap>,
    pub events: Vec<MapEventState>,
    pub terrain: Option<Arc<Terrain>>,
    programs: Vec<Option<Arc<CompiledProgram>>>,
}

pub fn delta(facing: i32) -> (i32, i32) {
    match facing {
        2 => (0, 1),
        4 => (-1, 0),
        6 => (1, 0),
        8 => (0, -1),
        _ => (0, 0),
    }
}

pub fn step(dx: i32, dy: i32) -> i32 {
    if dy < 0 {
        0
    } else if dx > 0 {
        1
    } else if dx < 0 {
        2
    } else {
        3
    }
}

fn select(def: &MapEvent, state: &MapEventState, vm: &EventVm) -> Option<usize> {
    let bank = state
        .instance_id
        .and_then(|id| vm.find_instance(id))
        .map_or(&state.self_vars, |inst| &inst.self_vars);
    def.pages.iter().rposition(|page| {
        page.as_ref().is_some_and(|page| {
            page.conditions
                .iter()
                .filter(|cond| cond.enabled)
                .all(|cond| {
                    let addr = Magic::decode(cond.variable);
                    let left = match addr.kind {
                        MagicKind::Var => vm.vars.get(addr.index),
                        MagicKind::SysVar => vm.vars.get_sys(addr.index),
                        MagicKind::SelfVar => bank.get(addr.index),
                        _ => cond.variable,
                    };
                    (0..=5).contains(&cond.operator)
                        && EventVm::compare(left, cond.value, cond.operator)
                })
        })
    })
}

impl MapRuntime {
    pub fn new(map: Arc<ParsedMap>) -> Self {
        let events = map
            .events
            .iter()
            .map(|def| MapEventState {
                id: def.id,
                x: def.x,
                y: def.y,
                direction: 2,
                active: None,
                instance_id: None,
                runs: def
                    .pages
                    .iter()
                    .flatten()
                    .any(|page| page.program_index.is_some()),
                starts: 0,
                starts_on_page: 0,
                self_vars: SelfVars::default(),
            })
            .collect();
        let programs = vec![None; map.programs.len()];
        Self {
            map,
            events,
            programs,
            terrain: None,
        }
    }
    pub fn find(&self, id: i32) -> Option<&MapEventState> {
        self.events.iter().find(|state| state.id == id)
    }
    fn active_page(&self, index: usize) -> Option<&MapPage> {
        self.map
            .events
            .get(index)?
            .pages
            .get(self.events.get(index)?.active?)?
            .as_ref()
    }
    pub fn can_enter(&self, x: i32, y: i32, direction: Option<i32>) -> bool {
        self.can_move_to(x, y, direction, None)
    }
    fn can_move_to(&self, x: i32, y: i32, direction: Option<i32>, exclude: Option<i32>) -> bool {
        if !(0..self.map.width).contains(&x) || !(0..self.map.height).contains(&y) {
            return false;
        }
        if self.events.iter().enumerate().any(|(index, event)| {
            Some(event.id) != exclude
                && (event.x, event.y) == (x, y)
                && self
                    .active_page(index)
                    .is_some_and(|page| page.behavior_options & 8 == 0)
        }) {
            return false;
        }
        self.terrain.as_ref().is_none_or(|terrain| {
            !direction.map_or_else(
                || terrain.is_solid_cell(x, y),
                |step| terrain.is_blocked(x, y, step),
            )
        })
    }
    pub fn move_event(&mut self, id: i32, facing: i32) -> bool {
        let Some(index) = self.events.iter().position(|state| state.id == id) else {
            return false;
        };
        let (dx, dy) = delta(facing);
        if (dx, dy) == (0, 0) {
            return false;
        }
        let event = &mut self.events[index];
        event.direction = facing;
        let (x, y) = (event.x.saturating_add(dx), event.y.saturating_add(dy));
        if !self.can_move_to(x, y, Some(step(dx, dy)), Some(id)) {
            return false;
        }
        (self.events[index].x, self.events[index].y) = (x, y);
        true
    }
    pub fn start_pending(&mut self, vm: &mut EventVm) -> usize {
        let mut started = 0;
        for index in 0..self.events.len() {
            let state = &mut self.events[index];
            let def = &self.map.events[index];
            if let Some(id) = state.instance_id {
                match vm.find_instance(id) {
                    None => state.instance_id = None,
                    Some(inst) if inst.finished() => {
                        state.self_vars.copy_from(&inst.self_vars);
                        vm.stop_instance(id);
                        state.instance_id = None;
                    }
                    _ => (),
                }
            }
            let want = select(def, state, vm);
            if state.active != want {
                if let Some(inst) = state.instance_id.and_then(|id| vm.find_instance(id)) {
                    let falling = !inst.is_parallel
                        && want < state.active
                        && want.is_some_and(|page| {
                            def.pages[page]
                                .as_ref()
                                .is_some_and(|page| page.trigger == MapTrigger::Parallel)
                        });
                    if falling
                        || (want.is_none()
                            && (!inst.is_parallel
                                || inst.just_resumed_from_child
                                || matches!(inst.wait, WaitState::Child(_))))
                    {
                        continue;
                    }
                    state.self_vars.copy_from(&inst.self_vars);
                    vm.stop_instance(inst.id);
                }
                state.instance_id = None;
                state.active = want;
                state.direction = want
                    .and_then(|page| def.pages[page].as_ref())
                    .map_or(2, |page| page.direction);
                state.starts_on_page = 0;
            }
            let Some(page) = want.and_then(|page| def.pages[page].as_ref()) else {
                continue;
            };
            if matches!(
                page.trigger,
                MapTrigger::ActionKey | MapTrigger::PlayerTouch
            ) || (state.starts_on_page > 0 && page.trigger != MapTrigger::Parallel)
            {
                continue;
            }
            started += self.start(index, vm) as usize;
        }
        started
    }
    fn start(&mut self, index: usize, vm: &mut EventVm) -> bool {
        let Some(page) = self.active_page(index) else {
            return false;
        };
        let parallel = page.trigger == MapTrigger::Parallel;
        let Some(program_index) = page.program_index else {
            return false;
        };
        let state = &mut self.events[index];
        if !state.runs
            || state
                .instance_id
                .is_some_and(|id| vm.find_instance(id).is_some())
        {
            return false;
        }
        let Some(entry) = self.programs.get_mut(program_index) else {
            return false;
        };
        let program = entry.get_or_insert_with(|| compile(&self.map.programs[program_index]));
        let Some(id) = vm.spawn_program(program.clone(), None, None, SelfBankPolicy::PersistentAll)
        else {
            return false;
        };
        let inst = vm.find_instance_mut(id).unwrap();
        inst.retain_after_finish = true;
        inst.is_parallel = parallel;
        inst.self_vars.copy_from(&state.self_vars);
        state.instance_id = Some(id);
        state.starts += 1;
        state.starts_on_page += 1;
        true
    }
    pub fn invalid_parallel(&self, vm: &EventVm) -> Vec<i32> {
        self.events
            .iter()
            .zip(&self.map.events)
            .filter_map(|(state, def)| {
                let id = state.instance_id?;
                (!state.runs || select(def, state, vm) != state.active).then_some(id)
            })
            .collect()
    }
    fn candidates(
        &self,
        trigger: MapTrigger,
        include: impl Fn(&MapEventState, &MapPage) -> bool,
    ) -> Vec<usize> {
        let mut list: Vec<_> = self
            .events
            .iter()
            .enumerate()
            .filter_map(|(index, event)| {
                let page = self.active_page(index)?;
                (event.runs && page.trigger == trigger && include(event, page)).then_some(index)
            })
            .collect();
        list.sort_by_key(|&index| self.events[index].id);
        list
    }
    pub fn action(&mut self, vm: &mut EventVm, x: i32, y: i32, facing: i32) -> bool {
        let (dx, dy) = delta(facing);
        self.candidates(MapTrigger::ActionKey, |event, page| {
            (event.x, event.y) == (x, y)
                || (!page.graphic.is_empty()
                    && (event.x, event.y) == (x.saturating_add(dx), y.saturating_add(dy)))
        })
        .into_iter()
        .any(|index| self.start(index, vm))
    }
    pub fn touch(&mut self, vm: &mut EventVm, from: (i32, i32), to: (i32, i32)) {
        let indices = self.candidates(MapTrigger::PlayerTouch, |event, page| {
            let width = 8 + 8 * i64::from(page.collision_width);
            let height = if page.behavior_options & 32 != 0 {
                8
            } else {
                4
            } + 8 * i64::from(page.collision_height);
            let inside = |(x, y): (i32, i32)| {
                let dx = (i64::from(x) - i64::from(event.x)) * 16;
                let dy = (i64::from(y) - i64::from(event.y)) * 16;
                dx < 8 + width && dx + 16 > 8 - width && dy < 8 + height && dy + 16 > 8 - height
            };
            inside(to) && !inside(from)
        });
        for index in indices {
            self.start(index, vm);
        }
    }
}
