//! Storage owns archive validation, disk quotas and atomic publication. A dropped, uncommitted
//! batch must discard every staged file; display names are never filesystem capabilities.

use crate::protection::{native_save, safe_mod_name, zip_magic};
use crate::{LanError, Result};
use lwsmf_format::common::{crc32, redact, safe_log_filename};
use serde::{Deserialize, Serialize};
use std::io::{Read, Write};
use std::time::Duration;

pub const REGULAR_LIMIT: u64 = 32 << 20;
pub const SAVES_LIMIT: u64 = 128 << 20;
pub const MOD_LIMIT: u64 = 512 << 20;
pub const MAX_FILES: usize = 20;
pub const MAX_MODS: usize = 64;
pub const SAVE_BUNDLE: &str = "lwsmf_lan_saves.zip";

#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub enum TransferMode {
    #[default]
    Save,
    Mod,
}

impl TransferMode {
    pub fn zip_limit(self) -> u64 {
        match self {
            Self::Save => SAVES_LIMIT,
            Self::Mod => MOD_LIMIT,
        }
    }

    pub fn request_limit(self) -> u64 {
        self.zip_limit() + (4 << 20)
    }

    pub fn timeout(self) -> Duration {
        Duration::from_secs(match self {
            Self::Save => 180,
            Self::Mod => 600,
        })
    }
}

pub struct FileInfo<'a> {
    pub name: &'a str,
    pub content_type: &'a str,
}

impl std::fmt::Debug for FileInfo<'_> {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let leaf = safe_log_filename(self.name, "file");
        let label = if native_save(leaf) {
            redact(leaf)
        } else {
            "file"
        };
        write!(formatter, "{label} ({:08x})", crc32(label.as_bytes()))
    }
}

pub trait UploadBatch {
    fn open_file(&mut self, file: FileInfo<'_>) -> Result<Box<dyn Write + '_>>;
    fn commit(self: Box<Self>) -> Result<()>;
}

pub struct Download<'a> {
    pub length: u64,
    pub reader: Box<dyn Read + 'a>,
}

impl<'a> Download<'a> {
    pub(crate) fn checked(mut self, mode: TransferMode) -> Result<Self> {
        if self.length > mode.zip_limit() {
            return Err(LanError::TooLarge);
        }
        let mut magic = [0; 4];
        self.reader.read_exact(&mut magic)?;
        if self.length < 4 || !zip_magic(&magic) {
            return Err(LanError::Invalid);
        }
        self.reader = Box::new(std::io::Cursor::new(magic).chain(self.reader));
        Ok(self)
    }
}

pub trait TransferStorage: Send + Sync {
    fn begin_upload(
        &self,
        batch_id: &str,
        mode: TransferMode,
        declared: Option<u64>,
    ) -> Result<Box<dyn UploadBatch + '_>>;

    fn save_files(&self) -> Result<Vec<String>>;

    /// Export only native leaves, at most 32 MiB each and 128 MiB in total before compression.
    fn export_saves(&self) -> Result<Download<'_>>;

    fn mods(&self) -> Result<Vec<ModItem>> {
        Ok(Vec::new())
    }

    /// Return a pinned, validated archive without save signatures or links outside the share.
    fn export_mod(&self, _name: &str) -> Result<Download<'_>> {
        Err(LanError::NotFound)
    }
}

#[derive(Serialize, Deserialize, Default)]
pub struct UploadResponse {
    pub ok: bool,
    pub batch_id: String,
    pub file_count: usize,
    pub error: String,
    pub warnings: Vec<String>,
}

#[derive(Serialize, Deserialize)]
pub struct PeerMeta {
    pub ok: bool,
    pub device_name: String,
    pub platform: String,
    pub save_count: u32,
    pub mod_count: u32,
    pub files: Vec<String>,
    #[serde(rename = "ver")]
    pub version: String,
}

#[derive(Serialize, Deserialize, Clone)]
pub struct ModItem {
    pub name: String,
    pub size_bytes: u64,
    pub sha256: String,
    pub has_scripts: bool,
}

impl ModItem {
    pub fn valid(&self) -> bool {
        safe_mod_name(&self.name)
            && (1..=MOD_LIMIT).contains(&self.size_bytes)
            && self.sha256.len() == 64
            && self.sha256.bytes().all(|byte| byte.is_ascii_hexdigit())
    }
}

#[derive(Serialize, Deserialize)]
pub struct ModList {
    pub ok: bool,
    pub device_name: String,
    pub platform: String,
    pub mods: Vec<ModItem>,
    pub error: String,
}
