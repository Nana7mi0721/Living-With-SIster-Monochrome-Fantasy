//! The LRU holds at most 64 entries and 24 MiB of stereo PCM. Evicted sounds
//! retained by voices still count against the byte budget until their last release.

use std::collections::VecDeque;
use std::io::Cursor;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::{Arc, Weak};

use crate::decoder::{check_rate, Decoder};
use crate::{AudioError, Frame, MediaSource, Result};

pub const MAX_SE_ENTRIES: usize = 64;
pub const MAX_SE_BYTES: usize = 24 * 1024 * 1024;
const MAX_FRAMES: usize = MAX_SE_BYTES / size_of::<Frame>();

#[derive(Debug)]
pub struct DecodedSe {
    rate: u32,
    frames: Box<[Frame]>,
}

impl DecodedSe {
    pub fn new(rate: u32, frames: Vec<Frame>) -> Result<Self> {
        check_rate(rate)?;
        if frames.len() > MAX_FRAMES {
            return Err(AudioError::SeTooLarge);
        }
        if frames.is_empty()
            || frames
                .iter()
                .flatten()
                .any(|sample| !(-1.0..=1.0).contains(sample))
        {
            return Err(AudioError::Decode);
        }
        Ok(Self {
            rate,
            frames: frames.into_boxed_slice(),
        })
    }

    pub fn from_bytes(bytes: Arc<[u8]>) -> Result<Self> {
        Self::decode(Box::new(Cursor::new(bytes)))
    }

    pub fn decode(source: Box<dyn MediaSource>) -> Result<Self> {
        Self::decode_with(source, |_| Ok(()))
    }

    fn decode_with(
        source: Box<dyn MediaSource>,
        mut reserve: impl FnMut(usize) -> Result<()>,
    ) -> Result<Self> {
        catch_unwind(AssertUnwindSafe(|| {
            let mut decoder = Decoder::open(source)?;
            let expected = decoder.length.unwrap_or(0);
            if expected > MAX_FRAMES as u64 {
                return Err(AudioError::SeTooLarge);
            }
            let mut frames = Vec::new();
            while decoder.next()? {
                let packet = decoder.frames();
                let required = frames.len() + packet.len();
                if required > MAX_FRAMES {
                    return Err(AudioError::SeTooLarge);
                }
                if required > frames.capacity() {
                    let capacity = required
                        .max(expected as usize)
                        .max(frames.capacity() * 2)
                        .min(MAX_FRAMES);
                    reserve(capacity * size_of::<Frame>())?;
                    frames.reserve_exact(capacity - frames.len());
                }
                frames.extend(packet);
            }
            Self::new(decoder.rate(), frames)
        }))
        .unwrap_or(Err(AudioError::Decode))
    }

    pub fn sample_rate(&self) -> u32 {
        self.rate
    }

    pub fn frames(&self) -> &[Frame] {
        &self.frames
    }

    pub fn pcm_bytes(&self) -> usize {
        size_of_val(self.frames())
    }
}

#[derive(Default)]
pub struct SeCache {
    entries: VecDeque<(String, Arc<DecodedSe>)>,
    retired: Vec<(Weak<DecodedSe>, usize)>,
    bytes: usize,
}

impl SeCache {
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn resident_bytes(&self) -> usize {
        self.bytes
            + self
                .retired
                .iter()
                .filter(|(sound, _)| sound.strong_count() != 0)
                .map(|(_, bytes)| bytes)
                .sum::<usize>()
    }

    pub fn get(&mut self, key: &str) -> Option<Arc<DecodedSe>> {
        let index = self.entries.iter().position(|entry| entry.0 == key)?;
        let entry = self.entries.remove(index)?;
        let sound = entry.1.clone();
        self.entries.push_back(entry);
        Some(sound)
    }

    pub fn insert(&mut self, key: String, sound: Arc<DecodedSe>) -> Result<()> {
        if let Some(index) = self.entries.iter().position(|entry| entry.0 == key) {
            if Arc::ptr_eq(&self.entries[index].1, &sound) {
                self.entries.remove(index);
                self.entries.push_back((key, sound));
                return Ok(());
            }
            self.evict(index);
        }
        self.make_room(sound.pcm_bytes())?;
        self.bytes += sound.pcm_bytes();
        self.entries.push_back((key, sound));
        Ok(())
    }

    pub(crate) fn load(
        &mut self,
        key: &str,
        source: Box<dyn MediaSource>,
    ) -> Result<Arc<DecodedSe>> {
        let sound = Arc::new(DecodedSe::decode_with(source, |bytes| {
            self.make_room(bytes)
        })?);
        self.insert(key.to_owned(), sound.clone())?;
        Ok(sound)
    }

    fn make_room(&mut self, bytes: usize) -> Result<()> {
        self.retired.retain(|(sound, _)| sound.strong_count() != 0);
        while self.len() >= MAX_SE_ENTRIES || self.resident_bytes() + bytes > MAX_SE_BYTES {
            if self.is_empty() {
                return Err(AudioError::SeBudgetBusy);
            }
            self.evict(0);
        }
        Ok(())
    }

    fn evict(&mut self, index: usize) {
        if let Some((_, sound)) = self.entries.remove(index) {
            let bytes = sound.pcm_bytes();
            self.bytes -= bytes;
            if Arc::strong_count(&sound) > 1 {
                self.retired.push((Arc::downgrade(&sound), bytes));
            }
        }
    }
}
