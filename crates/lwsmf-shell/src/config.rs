use crate::{Error, Result};
use lwsmf_render::PreferredBackend;
use serde::{Deserialize, Serialize};
use std::{io::ErrorKind, path::Path};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum GraphicsBackend {
    Gl,
    Dx12,
    Vulkan,
    Metal,
    Auto,
}
impl Default for GraphicsBackend {
    fn default() -> Self {
        if cfg!(windows) {
            Self::Gl
        } else {
            Self::Auto
        }
    }
}
impl GraphicsBackend {
    pub fn from_env() -> Option<Self> {
        use clap::ValueEnum;
        Self::from_str(std::env::var("LWSMF_BACKEND").ok()?.trim(), true).ok()
    }
    pub fn candidates(self) -> impl Iterator<Item = PreferredBackend> {
        use PreferredBackend::*;
        let first = match self {
            Self::Gl => Gl,
            Self::Dx12 => Dx12,
            Self::Vulkan => Vulkan,
            Self::Metal => Metal,
            Self::Auto => Auto,
        };
        std::iter::once(first).chain(
            [Auto, Dx12, Vulkan]
                .into_iter()
                .filter(move |backend| *backend != first),
        )
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct DisplayPrefs {
    pub resolution: [u32; 2],
    pub fullscreen: bool,
    pub font_scale: f32,
}
impl Default for DisplayPrefs {
    fn default() -> Self {
        Self {
            resolution: [1024, 576],
            fullscreen: false,
            font_scale: 1.0,
        }
    }
}
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct AudioPrefs {
    pub bgm: u8,
    pub bgs: u8,
    pub se: u8,
}
impl Default for AudioPrefs {
    fn default() -> Self {
        Self {
            bgm: 100,
            bgs: 100,
            se: 100,
        }
    }
}
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct InputPrefs {
    pub hotkeys: bool,
    pub deadzone: f32,
}
impl Default for InputPrefs {
    fn default() -> Self {
        Self {
            hotkeys: true,
            deadzone: 0.18,
        }
    }
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct SafeBootState {
    pub disable_mods: bool,
    pub failed_boot: bool,
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ShellConfig {
    pub backend: GraphicsBackend,
    pub display: DisplayPrefs,
    pub audio: AudioPrefs,
    pub input: InputPrefs,
    pub safe_boot: SafeBootState,
}
impl ShellConfig {
    fn validate(&self) -> Result<()> {
        if self
            .display
            .resolution
            .iter()
            .any(|dim| !(240..=8192).contains(dim))
            || !(0.6..=2.).contains(&self.display.font_scale)
            || !(0.05..=0.9).contains(&self.input.deadzone)
            || self.audio.bgm.max(self.audio.bgs).max(self.audio.se) > 100
        {
            return Err(Error::Invalid("settings"));
        }
        Ok(())
    }
    pub fn load(root: &Path) -> Result<Self> {
        let config: Self = match lwsmf_vfs::regular_io::read_all_bytes_bounded(
            root,
            Path::new("shell.json"),
            65536,
        ) {
            Ok(data) => serde_json::from_slice(&data)?,
            Err(lwsmf_vfs::Error::Io(ErrorKind::NotFound)) => Self::default(),
            Err(error) => return Err(error.into()),
        };
        config.validate()?;
        Ok(config)
    }
    pub fn save(&self, root: &Path) -> Result<()> {
        self.validate()?;
        std::fs::create_dir_all(root)?;
        lwsmf_vfs::atomic_io::write_bytes(
            root,
            Path::new("shell.json"),
            &serde_json::to_vec_pretty(self)?,
        )?;
        Ok(())
    }
}
