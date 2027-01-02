//! Slot names are fixed to the user save directory. Main files are preferred;
//! a valid `.bak` is the only fallback and writes always rotate it atomically.

use crate::audit::{SaveAuditReport, SaveAuditSource};
use crate::model::SaveState;
use crate::native_json::SaveCodec;
use crate::transaction::SaveBatchTransaction;
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SaveSlotSource {
    None,
    Main,
    Backup,
}
#[derive(Debug)]
pub struct SaveReadResult {
    pub state: Option<SaveState>,
    pub source: SaveSlotSource,
    pub audit: Option<SaveAuditReport>,
    pub error: String,
}
impl SaveReadResult {
    pub fn ok(&self) -> bool {
        self.state.is_some()
    }
}

#[derive(Clone, Debug)]
pub struct SaveSlotStore {
    root: PathBuf,
}
impl SaveSlotStore {
    pub fn new<P: AsRef<Path>>(root: P) -> Self {
        Self {
            root: root.as_ref().to_path_buf(),
        }
    }
    pub fn root(&self) -> &Path {
        &self.root
    }
    pub fn slot_path(&self, slot: i32) -> PathBuf {
        self.root.join(format!("save_{:02}.json", slot.max(1)))
    }
    pub fn system_path(&self) -> PathBuf {
        self.root.join("system.json")
    }
    pub fn background_resume_path(&self) -> PathBuf {
        self.root.join("_bg_resume.json")
    }
    pub fn slot_exists(&self, slot: i32) -> bool {
        let path = self.slot_path(slot);
        path.is_file() || path.with_extension("json.bak").is_file()
    }
    pub fn read_slot(&self, slot: i32) -> SaveReadResult {
        self.read_path_inner(&self.slot_path(slot))
    }
    pub fn read_path<P: AsRef<Path>>(&self, path: P) -> SaveReadResult {
        self.read_path_inner(path.as_ref())
    }
    fn read_path_inner(&self, path: &Path) -> SaveReadResult {
        match read_one(path) {
            Ok(state) => SaveReadResult {
                state: Some(state),
                source: SaveSlotSource::Main,
                audit: Some(SaveAuditReport {
                    source_kind: SaveAuditSource::NativeMain,
                    ..Default::default()
                }),
                error: String::new(),
            },
            Err(main_error) => {
                let backup = backup_path(path);
                match read_one(&backup) {
                    Ok(state) => SaveReadResult {
                        state: Some(state),
                        source: SaveSlotSource::Backup,
                        audit: Some(SaveAuditReport {
                            source_kind: SaveAuditSource::NativeBackupFallback,
                            ..Default::default()
                        }),
                        error: main_error.to_string(),
                    },
                    Err(_) => SaveReadResult {
                        state: None,
                        source: SaveSlotSource::None,
                        audit: None,
                        error: main_error.to_string(),
                    },
                }
            }
        }
    }
    pub fn write_slot(&self, slot: i32, state: &SaveState) -> crate::Result<()> {
        let mut transaction = SaveBatchTransaction::new();
        transaction.stage_save(self.slot_path(slot), state)?;
        transaction.commit()
    }
    pub fn delete_slot(&self, slot: i32) -> crate::Result<()> {
        if slot <= 0 {
            return Err(crate::Error::Invalid("slot"));
        }
        let path = self.slot_path(slot);
        let _ = fs::remove_file(&path);
        let _ = fs::remove_file(backup_path(&path));
        Ok(())
    }
    pub fn list_slots(&self) -> crate::Result<Vec<i32>> {
        let mut slots = Vec::new();
        if !self.root.is_dir() {
            return Ok(slots);
        }
        for entry in fs::read_dir(&self.root)? {
            let name = entry?.file_name().to_string_lossy().to_string();
            if let Some(number) = name
                .strip_prefix("save_")
                .and_then(|value| value.strip_suffix(".json"))
                .and_then(|value| value.parse::<i32>().ok())
            {
                slots.push(number);
            }
        }
        slots.sort_unstable();
        slots.dedup();
        Ok(slots)
    }
}
fn read_one(path: &Path) -> crate::Result<SaveState> {
    SaveCodec::from_bytes(&fs::read(path)?, None)
}
fn backup_path(path: &Path) -> PathBuf {
    let mut backup = path.as_os_str().to_os_string();
    backup.push(".bak");
    PathBuf::from(backup)
}
