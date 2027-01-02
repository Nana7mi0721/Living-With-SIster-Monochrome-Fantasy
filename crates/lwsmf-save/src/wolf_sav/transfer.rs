//! Retail transfer keeps filesystem operations explicit and delegates payload
//! conversion to the adapter; no path is included in an error string.

use crate::model::SaveState;
use std::path::Path;

pub fn import_file(path: &Path, slot: i32, reject_bad_checksum: bool) -> crate::Result<SaveState> {
    let bytes = std::fs::read(path)?;
    super::importer::import_bytes(&bytes, slot, reject_bad_checksum).map(|(state, _, _)| state)
}
pub fn export_file(path: &Path, state: &SaveState, version: u16) -> crate::Result<()> {
    let bytes = super::exporter::export_bytes(state, version, "")
        .map_err(|error| crate::Error::Transaction(error.to_string()))?;
    std::fs::write(path, bytes)?;
    Ok(())
}

pub fn export_system_file(path: &Path, state: &SaveState, version: u16) -> crate::Result<()> {
    let bytes = super::exporter::export_system_bytes(state, version, "")
        .map_err(|error| crate::Error::Transaction(error.to_string()))?;
    std::fs::write(path, bytes)?;
    Ok(())
}
