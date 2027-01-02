use crate::GameDatabase;
use lwsmf_vm::{wolf_ids::*, DbContainer::CData, EventVm, Magic};
use std::collections::VecDeque;

#[derive(Debug, Clone, Copy)]
pub struct MenuSelection {
    pub activator: i32,
    pub skill: i32,
    pub row: i32,
}

#[derive(Clone, Default)]
pub struct BattleWiring {
    pub saw_dispatch: bool,
    pub saw_caller: bool,
    pub started_rounds: u64,
    pub turn_starts: u64,
    pub menu_selections: Vec<MenuSelection>,
    menu_cursor: Option<i32>,
    queue: VecDeque<i32>,
    cursor: usize,
    previous_active: bool,
}

impl BattleWiring {
    fn harvest(&mut self, db: &GameDatabase) {
        let cursor = db.number(CData, 18, 73, 0).unwrap_or(1).max(1);
        let Some(old) = self.menu_cursor.replace(cursor) else {
            return;
        };
        if cursor < old {
            self.queue.clear();
        }
        for row in old..cursor.min(9) {
            if let Some(activator) = db.number(CData, 14, row, 0).filter(|slot| *slot >= 0) {
                self.menu_selections.push(MenuSelection {
                    activator,
                    skill: db.number(CData, 14, row, 3).unwrap_or_default(),
                    row,
                });
                self.queue.push_back(row);
            }
        }
    }
    pub fn stop(vm: &mut EventVm) {
        for event in [
            BATTLE_GAUGE,
            BATTLE_TURN_START,
            BATTLE_COMMAND_PHASE,
            BATTLE_ENEMY_ACTION,
        ] {
            vm.stop_common_events(event);
        }
    }
    pub fn tick(&mut self, vm: &mut EventVm, db: &GameDatabase, automatic: bool) -> Option<i32> {
        let dispatch = vm.has_common_event(BATTLE_DISPATCH);
        let caller = vm.instances().iter().any(|inst| {
            inst.is_common_event() && inst.event_id == BATTLE_CALLER && inst.parent_id.is_some()
        });
        self.saw_dispatch |= dispatch;
        self.saw_caller |= caller;
        let active = vm.vars.get(VAR_BATTLE_ACTIVE) != 0;
        let rising = active && !self.previous_active;
        if self.previous_active && !active {
            self.menu_cursor = None;
            self.cursor = 0;
            self.queue.clear();
            self.menu_selections.clear();
            if !automatic {
                Self::stop(vm);
            }
        }
        self.previous_active = active;
        self.harvest(db);
        if !(dispatch || caller)
            || !active
            || vm.vars.get(VAR_BATTLE_DECIDED) != 0
            || [BATTLE_TURN_START, BATTLE_COMMAND_PHASE, BATTLE_ENEMY_ACTION]
                .iter()
                .any(|&event| vm.has_common_event(event))
        {
            return None;
        }
        match vm.vars.get(VAR_BATTLE_COMMAND_PHASE) {
            0 if automatic && (rising || self.started_rounds > 0) => {
                let id = vm.create_fresh_instance(BATTLE_COMMAND_PHASE)?;
                let command = self.queue.pop_front().unwrap_or([1, 3][self.cursor % 2]);
                vm.find_instance_mut(id)?
                    .self_vars
                    .set(Magic::SELF_ARG_BASE, command);
                self.started_rounds += 1;
                self.cursor += 1;
                Some(BATTLE_COMMAND_PHASE)
            }
            2 => {
                vm.create_fresh_instance(BATTLE_TURN_START)?;
                self.turn_starts += 1;
                Some(BATTLE_TURN_START)
            }
            _ => None,
        }
    }
}
