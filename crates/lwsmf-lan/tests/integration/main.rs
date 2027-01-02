mod auth_protection;
mod discovery_network;
mod http_multipart;
mod server_client;

use lwsmf_lan::storage::{FileInfo, UploadBatch};
use lwsmf_lan::Result;
use std::io::Write;
use std::sync::Mutex;

type Files = Vec<(String, Vec<u8>)>;

#[derive(Default)]
struct Staging<'a> {
    files: Files,
    destination: Option<&'a Mutex<Files>>,
}

impl UploadBatch for Staging<'_> {
    fn open_file(&mut self, file: FileInfo<'_>) -> Result<Box<dyn Write + '_>> {
        self.files.push((file.name.into(), Vec::new()));
        Ok(Box::new(&mut self.files.last_mut().unwrap().1))
    }

    fn commit(self: Box<Self>) -> Result<()> {
        *self.destination.unwrap().lock().unwrap() = self.files;
        Ok(())
    }
}
