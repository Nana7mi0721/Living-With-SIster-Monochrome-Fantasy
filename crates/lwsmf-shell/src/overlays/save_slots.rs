use crate::{Error, Result};
use lwsmf_save::{
    contracts::{MAX_SAVE_BYTES, NATIVE_JSON},
    SaveBatchTransaction, SaveCodec, SaveFormatRegistry, SaveSlotStore, SaveState,
};
use lwsmf_vfs::{atomic_io, regular_io};
use std::path::Path;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Confirmation {
    Overwrite(i32),
    Delete(i32),
}
pub struct SaveSlotOverlay {
    pub store: SaveSlotStore,
    pub slots: Vec<i32>,
    pub selected: i32,
    pub recovery: bool,
    pending: Option<(Confirmation, Option<Box<SaveState>>)>,
}
impl SaveSlotOverlay {
    pub fn new(store: SaveSlotStore) -> Result<Self> {
        std::fs::create_dir_all(store.root())?;
        SaveBatchTransaction::recover_pending_transactions(store.root())?;
        let mut overlay = Self {
            store,
            slots: Vec::new(),
            selected: 1,
            recovery: false,
            pending: None,
        };
        overlay.refresh()?;
        Ok(overlay)
    }
    pub fn refresh(&mut self) -> Result<()> {
        self.slots = self.store.list_slots()?;
        self.recovery = self
            .store
            .read_path(self.store.background_resume_path())
            .ok();
        Ok(())
    }
    pub fn confirmation(&self) -> Option<Confirmation> {
        self.pending.as_ref().map(|pending| pending.0)
    }
    pub fn cancel(&mut self) {
        self.pending = None;
    }
    pub fn confirm(&mut self) -> Result<()> {
        match self.pending.take() {
            Some((Confirmation::Delete(slot), None)) => self.store.delete_slot(slot)?,
            Some((Confirmation::Overwrite(slot), Some(state))) => {
                self.store.write_slot(slot, &state)?
            }
            _ => return Err(Error::Invalid("confirmation")),
        }
        self.refresh()
    }
    fn slot(&self) -> Result<i32> {
        if self.pending.is_some() || !(1..=99).contains(&self.selected) {
            return Err(Error::Invalid("slot"));
        }
        Ok(self.selected)
    }
    pub fn save(&mut self, state: SaveState) -> Result<()> {
        let slot = self.slot()?;
        SaveCodec::validate(&state)?;
        if self.store.slot_exists(slot) {
            self.pending = Some((Confirmation::Overwrite(slot), Some(Box::new(state))));
            return Ok(());
        }
        self.store.write_slot(slot, &state)?;
        self.refresh()
    }
    pub fn delete(&mut self) -> Result<()> {
        let slot = self.slot()?;
        if !self.store.slot_exists(slot) {
            return Err(Error::Invalid("empty slot"));
        }
        self.pending = Some((Confirmation::Delete(slot), None));
        Ok(())
    }
    pub fn load(&self) -> Result<SaveState> {
        self.store
            .read_slot(self.slot()?)
            .state
            .ok_or(Error::Invalid("save"))
    }
    pub fn resume(&self) -> Result<SaveState> {
        self.store
            .read_path(self.store.background_resume_path())
            .state
            .ok_or(Error::Invalid("recovery"))
    }
    pub fn checkpoint(&mut self, state: &SaveState) -> Result<()> {
        let mut transaction = SaveBatchTransaction::new();
        transaction.stage_save(self.store.background_resume_path(), state)?;
        transaction.commit()?;
        self.recovery = true;
        Ok(())
    }
    pub fn import(&mut self, path: &Path) -> Result<()> {
        let path = std::path::absolute(path)?;
        let data = regular_io::read_all_bytes_bounded(
            path.parent().ok_or(Error::Invalid("import"))?,
            &path,
            MAX_SAVE_BYTES,
        )?;
        let imported = SaveFormatRegistry::import(&data, None);
        if !imported.ok {
            return Err(Error::Invalid("save format"));
        }
        self.save(imported.state.ok_or(Error::Invalid("save"))?)
    }
    pub fn export(&self, path: &Path, format: &str) -> Result<()> {
        let path = std::path::absolute(path)?;
        let data = SaveFormatRegistry::export(format, &self.load()?, None);
        if !data.ok {
            return Err(Error::Invalid("export format"));
        }
        atomic_io::write_bytes(
            path.parent().ok_or(Error::Invalid("export"))?,
            &path,
            &data.payload,
        )?;
        Ok(())
    }
    #[cfg(not(any(target_os = "android", target_os = "ios")))]
    pub fn dialog(&mut self, import: bool) -> Result<()> {
        let dialog = rfd::FileDialog::new();
        if import {
            if let Some(path) = dialog
                .add_filter("Saves", &["json", "sav", "rpgsave", "wsv"])
                .pick_file()
            {
                self.import(&path)?;
            }
        } else if let Some(path) = dialog
            .set_file_name(format!("save_{:02}.json", self.selected))
            .save_file()
        {
            self.export(&path, NATIVE_JSON)?;
        }
        Ok(())
    }
    #[cfg(any(target_os = "android", target_os = "ios"))]
    pub fn dialog(&mut self, _import: bool) -> Result<()> {
        Err(Error::Invalid(NATIVE_JSON))
    }
    pub(super) fn rows(&self) -> Vec<String> {
        if let Some(kind) = self.confirmation() {
            return vec![
                "Cancel".into(),
                match kind {
                    Confirmation::Delete(slot) => format!("Confirm deletion of slot {slot:02}"),
                    Confirmation::Overwrite(slot) => format!("Confirm overwrite of slot {slot:02}"),
                },
            ];
        }
        let slot = self.selected;
        let mut rows = vec![
            format!(
                "Slot {slot:02}    {}    /    {} occupied",
                if self.slots.contains(&slot) {
                    "Saved"
                } else {
                    "Empty"
                },
                self.slots.len()
            ),
            "Save here".into(),
            "Load".into(),
            "Delete".into(),
        ];
        if self.recovery {
            rows.insert(0, "Recover last session".into());
        }
        if !cfg!(any(target_os = "android", target_os = "ios")) {
            rows.extend(["Import file".into(), "Export JSON".into()]);
        }
        rows
    }
}
