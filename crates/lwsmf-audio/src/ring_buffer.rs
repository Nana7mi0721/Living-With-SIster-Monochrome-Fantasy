//! One producer publishes complete stereo frames; one consumer releases slots after
//! reading both channels. Acquire/release cursors keep the callback free of locks.

use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering};
use std::sync::OnceLock;

use crate::{Frame, Result};

const CAPACITY: usize = 16_384;
type Slot = [AtomicU32; 2];

pub(crate) struct Ring {
    slots: Box<[Slot]>,
    read: AtomicUsize,
    write: AtomicUsize,
    pub cancelled: AtomicBool,
    pub finished: OnceLock<Result<()>>,
}

impl Ring {
    pub fn new() -> Self {
        Self {
            slots: (0..CAPACITY).map(|_| Slot::default()).collect(),
            read: AtomicUsize::new(0),
            write: AtomicUsize::new(0),
            cancelled: AtomicBool::new(false),
            finished: OnceLock::new(),
        }
    }

    pub const BYTES: usize = size_of::<Self>() + CAPACITY * size_of::<Slot>();

    pub fn resident_bytes(&self) -> usize {
        size_of::<Self>() + size_of_val(self.slots.as_ref())
    }

    pub fn push(&self, input: &mut impl ExactSizeIterator<Item = Frame>) -> usize {
        let start = self.write.load(Ordering::Relaxed);
        let used = start.wrapping_sub(self.read.load(Ordering::Acquire));
        let count = input.len().min(CAPACITY - used);
        for (index, frame) in input.take(count).enumerate() {
            let slot = &self.slots[start.wrapping_add(index) % CAPACITY];
            slot[0].store(frame[0].to_bits(), Ordering::Relaxed);
            slot[1].store(frame[1].to_bits(), Ordering::Relaxed);
        }
        self.write
            .store(start.wrapping_add(count), Ordering::Release);
        count
    }

    pub fn available(&self) -> usize {
        self.write
            .load(Ordering::Acquire)
            .wrapping_sub(self.read.load(Ordering::Relaxed))
    }

    pub fn peek(&self, offset: usize) -> Frame {
        let index = self.read.load(Ordering::Relaxed).wrapping_add(offset);
        let slot = &self.slots[index % CAPACITY];
        [
            f32::from_bits(slot[0].load(Ordering::Relaxed)),
            f32::from_bits(slot[1].load(Ordering::Relaxed)),
        ]
    }

    pub fn advance(&self, count: usize) {
        let position = self.read.load(Ordering::Relaxed).wrapping_add(count);
        self.read.store(position, Ordering::Release);
    }
}
