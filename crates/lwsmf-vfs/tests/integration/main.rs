#![forbid(unsafe_code)]

mod atomic_io;
mod mod_config;
mod mod_vfs;
mod regular_io;
mod zip_security;

fn temp() -> tempfile::TempDir {
    tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap()
}
