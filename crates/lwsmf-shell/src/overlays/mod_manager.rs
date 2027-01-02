use crate::{Error, Result};
use lwsmf_vfs::{
    mod_config::{self, ModConfigFileDto},
    ModVfs,
};
use std::path::{Path, PathBuf};

pub struct ModManagerOverlay {
    root: PathBuf,
    pub config: ModConfigFileDto,
    pub safe_boot: bool,
    pub profile: String,
}
impl ModManagerOverlay {
    pub fn open(root: &Path, safe_boot: bool) -> Result<(Self, ModVfs)> {
        std::fs::create_dir_all(root)?;
        let config = mod_config::sync_with_directory(root, None)?;
        let mut mods = ModVfs::new();
        mods.mount_config(root, &config, safe_boot)?;
        Ok((
            Self {
                root: root.into(),
                config,
                safe_boot,
                profile: mods.script_profile_hash()?,
            },
            mods,
        ))
    }
    fn commit(&mut self, mut next: ModConfigFileDto) -> Result<()> {
        let count = next.mods.len();
        for (index, item) in next.mods.iter_mut().enumerate() {
            item.order = (count - index) as i32;
        }
        mod_config::save(&self.root, &next)?;
        self.config = next;
        Ok(())
    }
    pub fn toggle(&mut self, index: usize) -> Result<()> {
        let mut next = self.config.clone();
        next.mods
            .get_mut(index)
            .ok_or(Error::Invalid("mod"))?
            .enabled ^= true;
        self.commit(next)
    }
    pub fn reorder(&mut self, index: usize, target: usize) -> Result<()> {
        let mut next = self.config.clone();
        if index.max(target) >= next.mods.len() {
            return Err(Error::Invalid("mod"));
        }
        let item = next.mods.remove(index);
        next.mods.insert(target, item);
        self.commit(next)
    }
    pub(super) fn rows(&self) -> Vec<String> {
        let mut rows = vec![
            format!("Safe boot: {}  /  Restart to apply", self.safe_boot),
            format!(
                "Profile  {}",
                self.profile.chars().take(18).collect::<String>()
            ),
        ];
        rows.extend(self.config.mods.iter().map(|item| {
            format!(
                "{}    {}",
                if item.enabled { "ON" } else { "OFF" },
                item.name.chars().take(30).collect::<String>()
            )
        }));
        rows
    }
}
