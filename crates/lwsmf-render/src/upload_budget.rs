//! Even one page larger than the frame budget must make progress.

use std::time::Duration;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct UploadBudget {
    pub limit: Duration,
}

impl Default for UploadBudget {
    fn default() -> Self {
        Self {
            limit: Duration::from_micros(1500),
        }
    }
}

impl UploadBudget {
    pub fn permits(self, elapsed: Duration, pending: usize, uploaded: usize) -> bool {
        pending > 0 && (uploaded == 0 || elapsed < self.limit)
    }
}
