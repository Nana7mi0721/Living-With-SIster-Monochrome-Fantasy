use crate::{archive::stored_zip, Error, Result};
use lwsmf_format::common::redact;
use lwsmf_vfs::atomic_io::write_bytes;
use std::{
    collections::VecDeque,
    path::Path,
    sync::{
        atomic::{AtomicU64, Ordering},
        mpsc::{self, SyncSender},
        Arc, Mutex,
    },
    thread::{self, JoinHandle},
    time::Instant,
};

const LOG: &str = "flight.jsonl";
enum Signal {
    Drain,
    Snapshot(mpsc::Sender<Result<Vec<u8>>>),
    Stop,
}
type Queue = Arc<Mutex<VecDeque<(u128, String)>>>;
pub struct FlightRecorder {
    pending: Queue,
    capacity: usize,
    sender: SyncSender<Signal>,
    dropped: AtomicU64,
    worker: Option<JoinHandle<()>>,
    start: Instant,
}
impl FlightRecorder {
    pub fn new(root: &Path, capacity: usize) -> Result<Self> {
        std::fs::create_dir_all(root)?;
        let root = root.to_owned();
        let capacity = capacity.clamp(1, 4096);
        let pending: Queue = Arc::default();
        let queue = pending.clone();
        let (sender, receiver) = mpsc::sync_channel(1);
        let worker = thread::Builder::new()
            .name("flight-recorder".into())
            .spawn(move || {
                let mut ring = VecDeque::<Vec<u8>>::new();
                while let Ok(signal) = receiver.recv() {
                    let batch = std::mem::take(&mut *queue.lock().unwrap());
                    if batch.is_empty() && matches!(signal, Signal::Drain) {
                        continue;
                    }
                    for (elapsed, message) in batch {
                        if ring.len() == capacity {
                            ring.pop_front();
                        }
                        let mut line = serde_json::json!({"ms":elapsed,"message":redact(&message)})
                            .to_string()
                            .into_bytes();
                        line.push(b'\n');
                        ring.push_back(line);
                    }
                    let data = ring.iter().flatten().copied().collect::<Vec<u8>>();
                    let result = write_bytes(&root, Path::new(LOG), &data);
                    match signal {
                        Signal::Stop => break,
                        Signal::Snapshot(reply) => {
                            let _ = reply.send(result.map(|()| data).map_err(Error::from));
                        }
                        Signal::Drain => (),
                    }
                }
            })?;
        Ok(Self {
            pending,
            capacity,
            sender,
            dropped: AtomicU64::new(0),
            worker: Some(worker),
            start: Instant::now(),
        })
    }
    pub fn record(&self, message: &str) {
        let Ok(mut queue) = self.pending.try_lock() else {
            self.dropped.fetch_add(1, Ordering::Relaxed);
            return;
        };
        if queue.len() == self.capacity {
            queue.pop_front();
            self.dropped.fetch_add(1, Ordering::Relaxed);
        }
        let text = if message.len() > 1024 {
            "<REDACTED>"
        } else {
            redact(message)
        };
        queue.push_back((self.start.elapsed().as_millis(), text.into()));
        drop(queue);
        let _ = self.sender.try_send(Signal::Drain);
    }
    pub fn dropped(&self) -> u64 {
        self.dropped.load(Ordering::Relaxed)
    }
    pub fn flush(&self) -> Result<Vec<u8>> {
        let (sender, reply) = mpsc::channel();
        self.sender
            .send(Signal::Snapshot(sender))
            .map_err(|_| Error::Invalid("recorder"))?;
        reply.recv().map_err(|_| Error::Invalid("recorder"))?
    }
    pub fn export_diagnostic_bundle(&self, out: &Path) -> Result<()> {
        let log = self.flush()?;
        let metadata = serde_json::to_vec(
            &serde_json::json!({"version":crate::version(),"dropped":self.dropped()}),
        )?;
        let files = vec![(LOG.to_owned(), log), ("summary.json".into(), metadata)];
        if out
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("zip"))
        {
            let out = std::path::absolute(out)?;
            write_bytes(
                out.parent().ok_or(Error::Invalid("export"))?,
                &out,
                &stored_zip(files),
            )?;
        } else {
            std::fs::create_dir_all(out)?;
            for (name, bytes) in files {
                write_bytes(out, Path::new(&name), &bytes)?;
            }
        }
        Ok(())
    }
}
impl Drop for FlightRecorder {
    fn drop(&mut self) {
        let _ = self.sender.send(Signal::Stop);
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}
