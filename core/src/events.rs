//! Core → UI notifications. The UI drains them (`fd_poll_events`) on a timer, so no
//! callback ever runs on a core worker thread inside managed code.

use crate::model::Id;
use crossbeam_channel::{unbounded, Receiver, Sender};
use serde::Serialize;

#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum Event {
    TileReady {
        blob: String,
        page: u32,
        level: u8,
    },
    DocumentImported {
        doc_id: Id,
        folder_id: Id,
        name: String,
        source: String,
        elapsed_ms: f64,
    },
    TextIndexed {
        page_id: Id,
        source: String,
    },
    Changed {
        what: String,
    },
    /// Collaboration: `what` = invite | paired | declined | received | delivered | failed.
    Share {
        what: String,
        id: Id,
        name: String,
        from: String,
    },
    Error {
        message: String,
    },
}

#[derive(Clone)]
pub struct EventBus {
    tx: Sender<Event>,
    rx: Receiver<Event>,
}

impl Default for EventBus {
    fn default() -> Self {
        let (tx, rx) = unbounded();
        Self { tx, rx }
    }
}

impl EventBus {
    pub fn emit(&self, e: Event) {
        let _ = self.tx.send(e);
    }

    pub fn drain(&self, max: usize) -> Vec<Event> {
        self.rx.try_iter().take(max).collect()
    }

    /// Wait up to `timeout` for an event matching `pred` (testing helper; consumes events).
    pub fn wait_for(
        &self,
        timeout: std::time::Duration,
        mut pred: impl FnMut(&Event) -> bool,
    ) -> Option<Event> {
        let deadline = std::time::Instant::now() + timeout;
        loop {
            let left = deadline.saturating_duration_since(std::time::Instant::now());
            match self.rx.recv_timeout(left) {
                Ok(e) if pred(&e) => return Some(e),
                Ok(_) => continue,
                Err(_) => return None,
            }
        }
    }
}
