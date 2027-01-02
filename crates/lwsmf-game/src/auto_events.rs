//! Sync precedes battle dispatch. Ascending event IDs break ties; ordinary
//! conditions start on rising edges, but painters may restart while held.
use lwsmf_vm::{wolf_ids::*, EventVm, Magic, RunCondition};
use std::collections::{HashMap, HashSet};

#[derive(Clone, Default)]
pub struct AutoEvents {
    events: Vec<(i32, RunCondition)>,
    latched: HashSet<i32>,
    running: HashMap<i32, i32>,
    starts: HashMap<i32, usize>,
    pub loop_visual_painters: bool,
}
#[derive(Debug, Default, PartialEq, Eq)]
pub struct AutoSyncReport {
    pub started: usize,
    pub stopped: usize,
    pub running: usize,
}

impl AutoEvents {
    pub fn from_vm(vm: &EventVm) -> Self {
        let mut events: Vec<_> = vm
            .programs()
            .values()
            .filter(|program| {
                program.id != TITLE_MENU
                    && (program.condition.trigger == 2
                        || (program.condition.trigger == 0
                            && matches!(program.id, BATTLE_COMMAND_PHASE | BATTLE_ENEMY_ACTION)))
            })
            .map(|program| (program.id, program.condition))
            .collect();
        events.sort_by_key(|entry| entry.0);
        Self {
            events,
            ..Self::default()
        }
    }
    pub fn starts_for(&self, id: i32) -> usize {
        self.starts.get(&id).copied().unwrap_or_default()
    }
    pub fn condition_met(vm: &EventVm, condition: RunCondition) -> bool {
        let index = condition.variable.wrapping_sub(Magic::VAR_BASE);
        let value = if (0..VAR_POLL_MAX).contains(&index) {
            vm.vars.get(index)
        } else {
            0
        };
        (1..=3).contains(&condition.operator)
            && EventVm::compare(value, condition.value, condition.operator)
    }
    pub fn sync(&mut self, vm: &mut EventVm) -> AutoSyncReport {
        let mut report = AutoSyncReport::default();
        let alive: HashSet<_> = vm
            .instances()
            .iter()
            .filter(|inst| inst.is_common_event() && !inst.finished())
            .map(|inst| inst.event_id)
            .collect();
        for &(id, condition) in &self.events {
            if !Self::condition_met(vm, condition) {
                self.latched.remove(&id);
                let tracked = self.running.remove(&id);
                let ids: Vec<_> = vm
                    .instances()
                    .iter()
                    .filter(|inst| {
                        inst.is_common_event()
                            && inst.event_id == id
                            && (Some(inst.id) == tracked
                                || (inst.is_parallel
                                    && (condition.trigger == 2 || condition.operator != 0)))
                    })
                    .map(|inst| inst.id)
                    .collect();
                for instance in ids {
                    if vm.find_instance(instance).is_some() {
                        vm.stop_instance(instance);
                        report.stopped += 1;
                    }
                }
                continue;
            }
            let rising = self.latched.insert(id);
            let painter = matches!(id, HUD_PAINTER_A | HUD_PAINTER_B | H_SCENE_GAUGE);
            let start = if self.loop_visual_painters {
                condition.trigger == 2 && !alive.contains(&id) && (id != 38 || rising)
            } else if painter {
                !alive.contains(&id)
            } else {
                rising
            };
            if start {
                if let Some(instance) = vm.create_instance(id) {
                    vm.find_instance_mut(instance).unwrap().is_parallel = true;
                    self.running.insert(id, instance);
                    *self.starts.entry(id).or_default() += 1;
                    report.started += 1;
                }
            }
        }
        report.running = self
            .running
            .values()
            .filter(|&&id| vm.find_instance(id).is_some())
            .count();
        report
    }
}
