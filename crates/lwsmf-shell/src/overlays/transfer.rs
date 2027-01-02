use crate::{archive::stored_zip, Result};
use lwsmf_lan::{
    discovery::{Beacon, PeerDiscovery, DISCOVERY_PORT},
    storage::{Download, FileInfo, UploadBatch, MAX_FILES, SAVES_LIMIT},
    LanError, LanSaveUploadServer, ServerConfig, TransferMode, TransferStorage,
};
use lwsmf_save::{
    contracts::MAX_SAVE_BYTES, SaveBatchTransaction, SaveCodec, SaveFormatRegistry, SaveSlotStore,
};
use std::{
    io::{Cursor, Write},
    net::{Ipv4Addr, SocketAddrV4},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

struct Storage {
    store: SaveSlotStore,
    publish: Mutex<()>,
}
struct Batch<'store> {
    storage: &'store Storage,
    files: Vec<Vec<u8>>,
}
struct Limited<'data> {
    target: &'data mut Vec<u8>,
    remaining: usize,
}
impl Write for Limited<'_> {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        if buf.len() > self.remaining {
            return Err(std::io::ErrorKind::InvalidData.into());
        }
        self.remaining -= buf.len();
        self.target.extend_from_slice(buf);
        Ok(buf.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}
impl UploadBatch for Batch<'_> {
    fn open_file(&mut self, _file: FileInfo<'_>) -> lwsmf_lan::Result<Box<dyn Write + '_>> {
        if self.files.len() >= MAX_FILES {
            return Err(LanError::TooLarge);
        }
        let remaining = MAX_SAVE_BYTES
            .min(SAVES_LIMIT as usize - self.files.iter().map(Vec::len).sum::<usize>());
        self.files.push(Vec::new());
        Ok(Box::new(Limited {
            target: self.files.last_mut().unwrap(),
            remaining,
        }))
    }
    fn commit(self: Box<Self>) -> lwsmf_lan::Result<()> {
        let _lock = self.storage.publish.lock().map_err(|_| LanError::Busy)?;
        let store = &self.storage.store;
        let mut available = (1..=99).filter(|&slot| !store.slot_exists(slot));
        let mut batch = SaveBatchTransaction::new();
        for data in self.files {
            let result = SaveFormatRegistry::import(&data, None);
            if !result.ok {
                return Err(LanError::Invalid);
            }
            let slot = available.next().ok_or(LanError::NoSpace)?;
            batch
                .stage_save(
                    store.slot_path(slot),
                    &result.state.ok_or(LanError::Invalid)?,
                )
                .map_err(|_| LanError::Invalid)?;
        }
        batch.commit().map_err(|_| LanError::NoSpace)
    }
}
impl Storage {
    fn slots(&self) -> lwsmf_lan::Result<Vec<i32>> {
        Ok(self
            .store
            .list_slots()
            .map_err(|_| LanError::Invalid)?
            .into_iter()
            .filter(|slot| (1..=99).contains(slot))
            .collect())
    }
}
impl TransferStorage for Storage {
    fn begin_upload(
        &self,
        _batch_id: &str,
        mode: TransferMode,
        _declared: Option<u64>,
    ) -> lwsmf_lan::Result<Box<dyn UploadBatch + '_>> {
        if mode != TransferMode::Save {
            return Err(LanError::Forbidden);
        }
        Ok(Box::new(Batch {
            storage: self,
            files: Vec::new(),
        }))
    }
    fn save_files(&self) -> lwsmf_lan::Result<Vec<String>> {
        Ok(self
            .slots()?
            .into_iter()
            .map(|slot| format!("save_{slot:02}.json"))
            .collect())
    }
    fn export_saves(&self) -> lwsmf_lan::Result<Download<'_>> {
        let mut size = 0;
        let mut files = Vec::new();
        for slot in self.slots()? {
            let save = self.store.read_slot(slot).state.ok_or(LanError::Invalid)?;
            let bytes = SaveCodec::to_bytes(&save).map_err(|_| LanError::Invalid)?;
            size += bytes.len();
            if size > SAVES_LIMIT as usize {
                return Err(LanError::TooLarge);
            }
            files.push((format!("save_{slot:02}.json"), bytes));
        }
        if files.is_empty() {
            return Err(LanError::NotFound);
        }
        let bytes = stored_zip(files);
        Ok(Download {
            length: bytes.len() as u64,
            reader: Box::new(Cursor::new(bytes)),
        })
    }
}

#[derive(Default)]
pub struct TransferOverlay {
    server: Option<LanSaveUploadServer>,
    discovery: Option<PeerDiscovery>,
    pub hint: Option<Ipv4Addr>,
    pub peers: Vec<String>,
    last_poll: Option<Instant>,
}
impl TransferOverlay {
    pub fn running(&self) -> bool {
        self.server
            .as_ref()
            .is_some_and(LanSaveUploadServer::is_running)
    }
    pub fn toggle(&mut self, store: &SaveSlotStore) -> Result<()> {
        if self.running() {
            return self.stop();
        }
        self.stop()?;
        let ip = self
            .hint
            .or_else(|| lwsmf_lan::network::Interfaces::default().preferred().ok())
            .unwrap_or(Ipv4Addr::LOCALHOST);
        let config = ServerConfig {
            device_name: "LWSMF".into(),
            ..Default::default()
        };
        let storage = Arc::new(Storage {
            store: store.clone(),
            publish: Mutex::new(()),
        });
        let server = LanSaveUploadServer::bind(SocketAddrV4::new(ip, 0), config, storage)?;
        let beacon = Beacon::new(
            server.local_addr().port(),
            "LWSMF",
            std::env::consts::OS,
            crate::version(),
        )?;
        let mut discovery = PeerDiscovery::bind(SocketAddrV4::new(ip, DISCOVERY_PORT), beacon)?;
        discovery.set_counts(store.list_slots()?.len() as i32, 0);
        self.discovery = Some(discovery);
        self.server = Some(server);
        Ok(())
    }
    pub fn poll(&mut self, now: Instant) -> Result<()> {
        if self.server.is_some() && !self.running() {
            return self.stop();
        }
        if self
            .last_poll
            .is_some_and(|last| now.saturating_duration_since(last) < Duration::from_millis(200))
        {
            return Ok(());
        }
        self.last_poll = Some(now);
        if let Some(discovery) = &mut self.discovery {
            discovery.poll(Duration::from_millis(1))?;
            self.peers = discovery
                .peers()
                .iter()
                .map(|peer| peer.beacon.device_name.clone())
                .collect();
        }
        Ok(())
    }
    pub fn stop(&mut self) -> Result<()> {
        self.discovery = None;
        self.peers.clear();
        self.last_poll = None;
        if let Some(mut server) = self.server.take() {
            server.shutdown()?;
        }
        Ok(())
    }
    pub(super) fn rows(&self) -> Vec<String> {
        let Some(server) = &self.server else {
            return vec!["Start sharing saves".into(), "Offline".into()];
        };
        let mut rows = vec![
            "Stop sharing".into(),
            format!("http://{}/", server.local_addr()),
            format!("PIN   {}", server.pairing_pin().unwrap_or_default()),
            format!("Nearby devices    {}", self.peers.len()),
        ];
        rows.extend(self.peers.iter().cloned());
        rows
    }
}
