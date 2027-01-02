use super::{SessionHost, World};
use crate::{patches::is_save_ui_common_event, Result};
use lwsmf_vm::{
    DbContainer, DbValue, EventVm, Instance, Magic, MagicKind, SaveOp, SaveTarget, SaveView,
    SelfVars, Variables, WaitState, WolfRng,
};
use std::collections::{HashMap, HashSet};

#[derive(Default)]
struct Banks {
    vars: Variables,
    common: HashMap<i32, SelfVars>,
    map: HashMap<i32, SelfVars>,
    frame: u64,
}
impl Banks {
    fn copy(vars: &Variables, frame: u64) -> Self {
        let mut banks = Self {
            frame,
            ..Self::default()
        };
        banks.vars.restore(
            vars.nums(),
            vars.strings(),
            vars.sys_nums(),
            vars.sys_strings(),
        );
        banks
    }
    fn restore(&self, vm: &mut EventVm) {
        vm.vars.restore(
            self.vars.nums(),
            self.vars.strings(),
            self.vars.sys_nums(),
            self.vars.sys_strings(),
        );
    }
    fn address(&mut self, op: &mut SaveOp) -> i32 {
        let magic = Magic::decode(op.address);
        let banks = if op.owner_is_common {
            &mut self.common
        } else {
            &mut self.map
        };
        let mut empty = SelfVars::default();
        let bank = if magic.kind == MagicKind::SelfVar && op.opcode == 222 {
            banks.entry(op.owner).or_default()
        } else {
            banks.get_mut(&op.owner).unwrap_or(&mut empty)
        };
        if op.opcode == 222 {
            if magic.is_string_slot() || (magic.kind == MagicKind::SelfVar && op.is_string) {
                self.vars
                    .store_str(op.address, bank, op.string_value.as_deref().unwrap_or(""));
            } else {
                self.vars.store_num(op.address, bank, op.value);
            }
            return 0;
        }
        if magic.is_string_slot() {
            op.loaded_string = Some(self.vars.eval_str(op.address, bank));
            return 0;
        }
        match magic.kind {
            MagicKind::SysVar if magic.index == 29 => (self.frame / 60) as i32,
            MagicKind::SysVar | MagicKind::Var | MagicKind::SelfVar => {
                self.vars.eval_num(op.address, bank)
            }
            _ => 0,
        }
    }
}

pub struct Snapshot {
    banks: Banks,
    world: World,
    instances: Vec<Instance>,
    rng: WolfRng,
    input: (u32, u32, bool, u32, i32),
}
impl Snapshot {
    pub(crate) fn capture(vm: &EventVm, world: &World) -> Self {
        Self::from_view(
            SaveView {
                vars: &vm.vars,
                frame: vm.frame,
                rng: &vm.rng,
                instances: vm.instances(),
                common_self: vm.common_self(),
                basic_move_deny: vm.basic_move_deny(),
                basic_all_deny: vm.basic_all_deny(),
                device_deny: vm.device_deny(),
                auto_keys: vm.auto_keys(),
                auto_keys_ttl: vm.auto_keys_ttl(),
            },
            world,
        )
    }
    fn from_view(view: SaveView<'_>, world: &World) -> Self {
        let mut banks = Banks::copy(view.vars, view.frame);
        banks.common = view.common_self.clone();
        let mut world = world.clone();
        world.refresh = std::rc::Rc::new(std::cell::Cell::new(world.refresh.get()));
        let mut transient = HashSet::new();
        for inst in view.instances {
            if (inst.is_common_event() && is_save_ui_common_event(inst.event_id))
                || inst
                    .parent_id
                    .is_some_and(|parent| transient.contains(&parent))
            {
                transient.insert(inst.id);
            }
        }
        let mut instances: Vec<_> = view
            .instances
            .iter()
            .filter(|inst| !transient.contains(&inst.id))
            .cloned()
            .collect();
        let retained: HashSet<_> = instances.iter().map(|inst| inst.id).collect();
        for inst in &mut instances {
            inst.parent_id = inst.parent_id.filter(|id| retained.contains(id));
            if matches!(inst.wait, WaitState::Child(id) if !retained.contains(&id)) {
                inst.wait = WaitState::None;
            }
        }
        if let Some(map) = &mut world.map {
            for event in &mut map.events {
                event.instance_id = event.instance_id.filter(|id| retained.contains(id));
                banks.map.insert(event.id, event.self_vars.clone());
            }
        }
        if !instances
            .iter()
            .any(|inst| matches!(inst.wait, WaitState::Message | WaitState::Choice(_)))
        {
            world.dialogue = Default::default();
        }
        Self {
            banks,
            world,
            instances,
            rng: *view.rng,
            input: (
                view.basic_move_deny,
                view.basic_all_deny,
                view.device_deny,
                view.auto_keys,
                view.auto_keys_ttl,
            ),
        }
    }
    pub(crate) fn restore(&self, vm: &mut EventVm) -> Result<()> {
        vm.stop_all();
        vm.clear_common_self();
        vm.reset_diagnostics();
        self.banks.restore(vm);
        vm.frame = self.banks.frame;
        vm.rng = self.rng;
        let (movement, all, device, auto, ttl) = self.input;
        vm.restore_input_state(movement, all, device, auto, ttl);
        for (&id, bank) in &self.banks.common {
            vm.set_common_self(id, bank.clone());
        }
        for inst in &self.instances {
            vm.restore_instance(inst.clone())?;
        }
        let host = vm.host_downcast_mut::<SessionHost>().unwrap();
        host.world = self.world.clone();
        host.world.refresh = std::rc::Rc::new(std::cell::Cell::new(self.world.refresh.get()));
        host.teleports.clear();
        host.moves.clear();
        if let Some(map) = &mut host.world.map {
            for event in &mut map.events {
                if let Some(bank) = self.banks.map.get(&event.id) {
                    event.self_vars = bank.clone();
                }
            }
        }
        Ok(())
    }
    pub(crate) fn matches(&self, vm: &EventVm, world: &World) -> bool {
        let vars = &self.banks.vars;
        vm.frame == self.banks.frame
            && vm.rng == self.rng
            && vm.vars.nums() == vars.nums()
            && vm.vars.strings() == vars.strings()
            && vm.vars.sys_nums() == vars.sys_nums()
            && vm.vars.sys_strings() == vars.sys_strings()
            && world.map_id() == self.world.map_id()
            && world.leader == self.world.leader
            && world.facing == self.world.facing
            && world.pictures == self.world.pictures
            && world.audio == self.world.audio
            && world.database.snapshot_overlays() == self.world.database.snapshot_overlays()
            && vm.instances().len() == self.instances.len()
            && vm
                .instances()
                .iter()
                .zip(&self.instances)
                .all(|(current, saved)| {
                    current.id == saved.id
                        && current.pc == saved.pc
                        && current.wait == saved.wait
                        && current.self_vars.nums() == saved.self_vars.nums()
                        && current.self_vars.strings() == saved.self_vars.strings()
                })
    }
}

#[derive(Default)]
pub(super) struct Store {
    systems: HashMap<String, Banks>,
    slots: HashMap<i32, Snapshot>,
    pending: Vec<SaveTarget>,
}

impl Store {
    pub(super) fn execute(
        &mut self,
        op: &mut SaveOp,
        view: SaveView<'_>,
        world: &World,
    ) -> Option<i32> {
        let target = match &op.file {
            SaveTarget::Slot(slot) => SaveTarget::Slot((*slot).max(1)),
            SaveTarget::Path(path) => SaveTarget::Path(path.replace('\\', "/").to_lowercase()),
        };
        if op.opcode == 220 {
            if op.mode == 1 {
                if self.pending.len() < 64 {
                    self.pending.push(target);
                }
            } else {
                match target {
                    SaveTarget::Slot(slot)
                        if world.map.is_some()
                            && (self.slots.len() < 32 || self.slots.contains_key(&slot)) =>
                    {
                        self.slots.insert(slot, Snapshot::from_view(view, world));
                    }
                    SaveTarget::Path(path)
                        if self.systems.len() < 64 || self.systems.contains_key(&path) =>
                    {
                        self.systems
                            .insert(path, Banks::copy(view.vars, view.frame));
                    }
                    _ => (),
                }
            }
            return None;
        }
        let banks = match target {
            SaveTarget::Slot(slot) => self.slots.get_mut(&slot).map(|snapshot| {
                if op.opcode == 221 && (1_100_000_000..1_200_000_000).contains(&op.address) {
                    let offset = op.address - 1_100_000_000;
                    let cell = snapshot.world.database.read(
                        DbContainer::CData,
                        offset / 1_000_000,
                        offset % 1_000_000 / 100,
                        offset % 100,
                    );
                    match cell {
                        Some(DbValue::Num(number)) => op.value = number,
                        Some(DbValue::Str(text)) => op.loaded_string = Some(text),
                        _ => (),
                    }
                }
                &mut snapshot.banks
            }),
            SaveTarget::Path(path) if op.opcode == 222 && self.systems.len() < 64 => {
                Some(self.systems.entry(path).or_default())
            }
            SaveTarget::Path(path) => self.systems.get_mut(&path),
        };
        if op.opcode == 221 && op.address == Magic::SYS_BASE + 24 {
            return Some(banks.is_some() as i32);
        }
        if op.opcode == 221 && (1_100_000_000..1_200_000_000).contains(&op.address) {
            return Some(op.value);
        }
        let value = banks.map_or(0, |bank| bank.address(op));
        (op.opcode == 221).then_some(value)
    }
}

impl SessionHost {
    pub(crate) fn load_slot(vm: &mut EventVm) -> Result<bool> {
        let host = vm.host_downcast_mut::<Self>().unwrap();
        let Some(slot) = host
            .saves
            .pending
            .iter()
            .rev()
            .find_map(|target| match target {
                SaveTarget::Slot(slot) => Some(*slot),
                _ => None,
            })
        else {
            return Ok(false);
        };
        host.teleports.clear();
        host.saves.pending.clear();
        let Some(snapshot) = host.saves.slots.remove(&slot) else {
            return Ok(false);
        };
        let result = snapshot.restore(vm);
        vm.host_downcast_mut::<Self>()
            .unwrap()
            .saves
            .slots
            .insert(slot, snapshot);
        result.map(|()| true)
    }

    pub(crate) fn load_system_data(vm: &mut EventVm) {
        let host = vm.host_downcast_mut::<Self>().unwrap();
        let path = host
            .saves
            .pending
            .drain(..)
            .rev()
            .find_map(|target| match target {
                SaveTarget::Path(path) if host.saves.systems.contains_key(&path) => Some(path),
                _ => None,
            });
        if let Some(path) = path {
            let banks = host.saves.systems.remove(&path).unwrap();
            banks.restore(vm);
            vm.host_downcast_mut::<Self>()
                .unwrap()
                .saves
                .systems
                .insert(path, banks);
        }
    }
}
