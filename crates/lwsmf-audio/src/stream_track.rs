//! The fixed ring and packet scratch stay below 2 MiB regardless of track length.
//! Only offline rendering waits for data. Cancelling never joins a decoder in I/O.

use std::io::Cursor;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::{atomic::Ordering, mpsc, Arc};
use std::thread;
use std::time::Duration;

use crate::decoder::{Decoder, SCRATCH_BYTES};
use crate::ring_buffer::Ring;
use crate::{AudioError, Frame, LoopPoint, MediaSource, Result};

const _: () = assert!(Ring::BYTES + SCRATCH_BYTES < 2 * 1024 * 1024);
const OFFLINE_POLL: Duration = Duration::from_micros(500);
const FULL_RING_BACKOFF: Duration = Duration::from_millis(5);

pub struct StreamTrack {
    ring: Arc<Ring>,
    rate: u32,
    pending_skip: usize,
}

impl StreamTrack {
    pub fn from_bytes(bytes: Arc<[u8]>, loop_point: LoopPoint) -> Result<Self> {
        Self::open(Box::new(Cursor::new(bytes)), loop_point)
    }

    pub fn open(source: Box<dyn MediaSource>, loop_point: LoopPoint) -> Result<Self> {
        if loop_point != LoopPoint::Once && !source.is_seekable() {
            return Err(AudioError::LoopPoint);
        }
        let ring = Arc::new(Ring::new());
        let producer = ring.clone();
        let (ready, startup) = mpsc::sync_channel(1);
        thread::Builder::new()
            .name("audio-decoder".into())
            .spawn(move || {
                let result = catch_unwind(AssertUnwindSafe(|| {
                    produce(source, loop_point, &producer, &ready)
                }))
                .unwrap_or(Err(AudioError::Decode));
                let _ = producer.finished.set(result);
                if let Err(error) = result {
                    let _ = ready.try_send(Err(error));
                }
            })
            .map_err(|_| AudioError::Worker)?;
        let rate = startup.recv().map_err(|_| AudioError::Worker)??;
        Ok(Self {
            ring,
            rate,
            pending_skip: 0,
        })
    }

    pub fn sample_rate(&self) -> u32 {
        self.rate
    }

    /// Conservative capacity including the current packet, excluding source and codec state.
    pub fn resident_stream_buffer_bytes(&self) -> usize {
        self.ring.resident_bytes() + SCRATCH_BYTES
    }

    pub fn error(&self) -> Option<AudioError> {
        self.ring.finished.get().copied().and_then(Result::err)
    }

    pub(crate) fn exhausted(&self) -> bool {
        self.ring.finished.get().is_some() && self.ring.available() == 0
    }

    pub(crate) fn cancel(&self) {
        self.ring.cancelled.store(true, Ordering::Relaxed);
    }

    pub(crate) fn sample(&mut self, fraction: f32, advance: usize, offline: bool) -> Option<Frame> {
        loop {
            let finished = self.ring.finished.get().is_some();
            let available = self.ring.available();
            let index = self.pending_skip;
            if available > index + 1 || finished {
                if available <= index {
                    self.ring.advance(available);
                    return None;
                }
                let first = self.ring.peek(index);
                let next = self.ring.peek((index + 1).min(available - 1));
                let sample = interpolate(first, next, fraction);
                let consumed = (index + advance).min(available);
                self.ring.advance(consumed);
                self.pending_skip = index + advance - consumed;
                return Some(sample);
            }
            if !offline {
                return None;
            }
            thread::sleep(OFFLINE_POLL);
        }
    }
}

impl Drop for StreamTrack {
    fn drop(&mut self) {
        self.cancel();
    }
}

pub(crate) fn interpolate(first: Frame, next: Frame, fraction: f32) -> Frame {
    [
        first[0] + fraction * (next[0] - first[0]),
        first[1] + fraction * (next[1] - first[1]),
    ]
}

fn produce(
    source: Box<dyn MediaSource>,
    loop_point: LoopPoint,
    ring: &Ring,
    ready: &mpsc::SyncSender<Result<u32>>,
) -> Result<()> {
    let mut decoder = Decoder::open(source)?;
    let offset = loop_point.offset(decoder.rate());
    if offset
        .zip(decoder.length)
        .is_some_and(|(start, end)| start >= end)
    {
        return Err(AudioError::LoopPoint);
    }
    let mut started = false;
    let mut position = 0;
    loop {
        if ring.cancelled.load(Ordering::Relaxed) {
            return Ok(());
        }
        let eof = !decoder.next()?;
        if !eof {
            let mut frames = decoder.frames();
            position += frames.len() as u64;
            while frames.len() != 0 {
                if ring.cancelled.load(Ordering::Relaxed) {
                    return Ok(());
                }
                if ring.push(&mut frames) == 0 {
                    thread::sleep(FULL_RING_BACKOFF);
                }
            }
        }
        if eof && position == 0 {
            return Err(AudioError::Decode);
        }
        if eof && offset.is_some_and(|start| position <= start) {
            return Err(AudioError::LoopPoint);
        }
        if !started && (eof || position >= 4096) {
            ready
                .send(Ok(decoder.rate()))
                .map_err(|_| AudioError::Worker)?;
            started = true;
        }
        if eof {
            let Some(start) = offset else { return Ok(()) };
            decoder.seek(start)?;
            position = start;
        }
    }
}
