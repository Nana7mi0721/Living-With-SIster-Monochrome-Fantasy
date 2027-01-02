//! Manifest paths describe artifacts, but never select arbitrary files to open.

use lwsmf_format::{
    database::GameDatabase, json_artifact, lwsbin::ProgramBinaryCodec, Error, Result,
};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};

pub fn mods(paths: &[PathBuf], directory: Option<&Path>) -> lwsmf_vfs::Result<()> {
    use lwsmf_vfs::{mod_config, Error, ModVfs};

    let mut vfs = ModVfs::new();
    for path in paths {
        vfs.mount_path(path, false)?;
    }
    if let Some(dir) = directory {
        let config = mod_config::load_read_only(dir)?;
        let synced = mod_config::sync_with_directory(dir, Some(&config))?;
        vfs.mount_config(dir, &synced, false)?;
    }
    let mut patches = 0;
    for summary in vfs.summaries() {
        if summary.is_zip && !summary.inspection.is_mod_zip {
            return Err(Error::Invalid("mod ZIP signature"));
        }
        patches += summary.inspection.nested_patch_dirs.len();
    }
    let verified = vfs.verify_all()?;
    let hash = match verified.script_profile_hash.as_str() {
        "" => "-",
        hash => hash,
    };
    println!(
        "mods={} entries={} files={} bytes={} patches={patches} wolves={} script_profile_hash={hash}",
        vfs.summaries().len(), verified.entries, vfs.file_count(), verified.bytes, verified.embedded_wolves
    );
    Ok(())
}

fn descriptor(item: &Value) -> Result<(u64, &str)> {
    let size = item["bytes"]
        .as_u64()
        .ok_or(Error::Invalid("manifest byte count"))?;
    let digest = item["sha256"]
        .as_str()
        .filter(|text| text.len() == 64 && text.bytes().all(|byte| byte.is_ascii_hexdigit()))
        .ok_or(Error::Invalid("manifest SHA-256"))?;
    Ok((size, digest))
}

fn check_hash(item: &Value, bytes: &[u8]) -> Result<()> {
    let (size, digest) = descriptor(item)?;
    if size != bytes.len() as u64
        || !digest.eq_ignore_ascii_case(&format!("{:x}", Sha256::digest(bytes)))
    {
        return Err(Error::Invalid("manifest artifact size or SHA-256"));
    }
    Ok(())
}

pub fn game_data(dir: &Path) -> Result<()> {
    let manifest: Value = serde_json::from_slice(&json_artifact::read_bounded(
        dir.join("manifest.json"),
        32 * 1024 * 1024,
    )?)
    .map_err(|_| Error::Invalid("manifest JSON"))?;
    if manifest["schema"] != "wolf.manifest"
        || manifest["schema_version"] != 1
        || !manifest["counts"].is_object()
    {
        return Err(Error::Invalid("manifest schema"));
    }
    let assets = manifest["assets"]
        .as_array()
        .ok_or(Error::Invalid("manifest assets"))?;
    for item in assets {
        descriptor(item)?;
        if !item["logical"].is_string() || !item["kind"].is_string() {
            return Err(Error::Invalid("manifest asset"));
        }
    }
    let artifacts = &manifest["artifacts"];
    let database = &artifacts["database"];
    if database["path"] != "database.json" {
        return Err(Error::Invalid("database artifact"));
    }
    let bytes = json_artifact::read(dir.join("database.json"))?;
    check_hash(database, &bytes)?;
    GameDatabase::parse(&bytes)?.validate()?;
    let programs = &artifacts["programs"];
    let binary = dir.join("programs.lwsbin");
    let codec = match programs["path"].as_str() {
        Some("programs.json") => {
            descriptor(programs)?;
            let path = dir.join("programs.json");
            if path.is_file() || dir.join("programs.json.br").is_file() {
                check_hash(programs, &json_artifact::read(path)?)?;
            }
            ProgramBinaryCodec::open(binary)?
        }
        Some("programs.lwsbin") => {
            let bytes = json_artifact::read_bounded(binary, 68 * 1024 * 1024)?;
            check_hash(programs, &bytes)?;
            ProgramBinaryCodec::from_bytes(&bytes)?
        }
        _ => return Err(Error::Invalid("program artifact")),
    };
    let all = codec.load_all()?;
    for (key, count) in [
        ("common_events", all.common.len()),
        ("maps", all.maps.len()),
        ("slots", all.slots),
    ] {
        if manifest["counts"][key].as_u64() != Some(count as u64) {
            return Err(Error::Invalid("manifest program counts"));
        }
    }
    println!(
        "manifest assets={} database=ok common_events={} maps={} slots={} pages={}",
        assets.len(),
        all.common.len(),
        all.maps.len(),
        all.slots,
        all.pages
    );
    Ok(())
}
