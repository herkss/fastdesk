//! Ingestion: the virtual-printer inbox spool and watched folders.
//!
//! The Windows printer agent (`printer/FastDeskPrinter`) receives the spooled PDF on a named
//! pipe and drops `<job>.pdf` (+ optional `<job>.json` sidecar) atomically into the spool
//! directory. Watched folders import new files in place (originals are left untouched).
//! File-system notifications give sub-100ms reaction; a periodic rescan is the fallback.

use crate::desk::{Desk, ImportOptions, SUPPORTED_EXT};
use crate::error::Result;
use crate::events::Event;
use crate::model::Id;
use crossbeam_channel::{unbounded, Receiver, RecvTimeoutError, Sender};
use notify::{RecommendedWatcher, RecursiveMode, Watcher};
use serde::Deserialize;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Weak;
use std::time::{Duration, Instant};

enum Msg {
    Path(PathBuf),
    Reload,
    Stop,
}

pub struct Ingestor {
    tx: Sender<Msg>,
    handle: Option<std::thread::JoinHandle<()>>,
}

/// Optional sidecar written by the printer agent next to the spooled PDF.
#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct JobInfo {
    pub title: Option<String>,
    pub tags: Vec<String>,
}

impl Ingestor {
    pub fn start(desk: Weak<Desk>, inbox: PathBuf) -> Result<Self> {
        let (tx, rx) = unbounded();
        let tx2 = tx.clone();
        let handle = std::thread::Builder::new()
            .name("fd-ingest".into())
            .spawn(move || run(desk, inbox, tx2, rx))
            .expect("spawn ingest");
        Ok(Self {
            tx,
            handle: Some(handle),
        })
    }

    pub fn reload(&self) {
        let _ = self.tx.send(Msg::Reload);
    }
}

impl Drop for Ingestor {
    fn drop(&mut self) {
        let _ = self.tx.send(Msg::Stop);
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
    }
}

fn is_candidate(p: &Path) -> bool {
    let name = p.file_name().and_then(|n| n.to_str()).unwrap_or("");
    if name.starts_with('.') || name.starts_with("~$") {
        return false;
    }
    let ext = p
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    SUPPORTED_EXT.contains(&ext.as_str()) && p.is_file()
}

fn mtime_ms(meta: &std::fs::Metadata) -> i64 {
    meta.modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

struct WatchCfg {
    target: Id,
    tags: Vec<String>,
    auto_ocr: bool,
}

fn run(desk: Weak<Desk>, inbox: PathBuf, tx: Sender<Msg>, rx: Receiver<Msg>) {
    let ntx = tx.clone();
    let mut watcher: Option<RecommendedWatcher> =
        notify::recommended_watcher(move |res: notify::Result<notify::Event>| {
            if let Ok(ev) = res {
                for p in ev.paths {
                    let _ = ntx.send(Msg::Path(p));
                }
            }
        })
        .ok();
    let mut watched: HashMap<PathBuf, WatchCfg> = HashMap::new();
    let sync = |watcher: &mut Option<RecommendedWatcher>,
                watched: &mut HashMap<PathBuf, WatchCfg>| {
        let Some(d) = desk.upgrade() else { return };
        let cfgs = d.db.lock().watched_folders().unwrap_or_default();
        if let Some(w) = watcher.as_mut() {
            for p in watched.keys() {
                let _ = w.unwatch(p);
            }
            let _ = w.watch(&inbox, RecursiveMode::NonRecursive);
        }
        watched.clear();
        for c in cfgs {
            let p = PathBuf::from(&c.path);
            if let Some(w) = watcher.as_mut() {
                let _ = w.watch(&p, RecursiveMode::NonRecursive);
            }
            watched.insert(
                p,
                WatchCfg {
                    target: c.target_folder_id,
                    tags: c.tags,
                    auto_ocr: c.auto_ocr,
                },
            );
        }
    };
    sync(&mut watcher, &mut watched);

    // path → (size, mtime, first seen) awaiting a stable size.
    let mut pending: HashMap<PathBuf, (u64, i64, Instant)> = HashMap::new();
    let mut last_scan = Instant::now() - Duration::from_secs(10);
    loop {
        let wait = if pending.is_empty() {
            Duration::from_millis(1000)
        } else {
            Duration::from_millis(25)
        };
        match rx.recv_timeout(wait) {
            Ok(Msg::Stop) | Err(RecvTimeoutError::Disconnected) => return,
            Ok(Msg::Reload) => sync(&mut watcher, &mut watched),
            Ok(Msg::Path(p)) => {
                if is_candidate(&p) {
                    pending.entry(p).or_insert((u64::MAX, 0, Instant::now()));
                }
            }
            Err(RecvTimeoutError::Timeout) => {}
        }
        // Fallback rescan (network shares, missed events).
        if last_scan.elapsed() > Duration::from_millis(1500) {
            last_scan = Instant::now();
            let dirs: Vec<PathBuf> = std::iter::once(inbox.clone())
                .chain(watched.keys().cloned())
                .collect();
            for d in dirs {
                if let Ok(rd) = std::fs::read_dir(&d) {
                    for e in rd.flatten() {
                        let p = e.path();
                        if is_candidate(&p) {
                            pending.entry(p).or_insert((u64::MAX, 0, Instant::now()));
                        }
                    }
                }
            }
        }
        let Some(d) = desk.upgrade() else { return };
        let keys: Vec<PathBuf> = pending.keys().cloned().collect();
        for p in keys {
            let Ok(meta) = std::fs::metadata(&p) else {
                pending.remove(&p);
                continue;
            };
            let (size, mtime) = (meta.len(), mtime_ms(&meta));
            let entry = pending.get_mut(&p).unwrap();
            let stable = entry.0 == size
                && entry.1 == mtime
                && size > 0
                && entry.2.elapsed() >= Duration::from_millis(20);
            if !stable {
                *entry = (
                    size,
                    mtime,
                    if entry.0 == size {
                        entry.2
                    } else {
                        Instant::now()
                    },
                );
                continue;
            }
            pending.remove(&p);
            let in_inbox = p.parent() == Some(inbox.as_path());
            let res = if in_inbox {
                import_spool(&d, &p)
            } else if let Some(cfg) = p.parent().and_then(|par| watched.get(par)) {
                import_watched(&d, &p, cfg, size, mtime)
            } else {
                Ok(())
            };
            if let Err(e) = res {
                d.events.emit(Event::Error {
                    message: format!("import {}: {e}", p.display()),
                });
            }
        }
    }
}

fn import_spool(d: &Desk, p: &Path) -> Result<()> {
    let sidecar = p.with_extension("json");
    let info: JobInfo = std::fs::read(&sidecar)
        .ok()
        .and_then(|b| serde_json::from_slice(&b).ok())
        .unwrap_or_default();
    // Printed jobs land on the desk the user is looking at (the UI records it in
    // `printer.target_folder`); without one, or if it is the inbox, gone or trash, they go onto
    // the workspace desk — never into the virtual printer inbox.
    let folder = print_target_folder(d)?;
    // A print job is simply a PDF document on the desk (no automatic tag).
    let tags = info.tags.clone();
    let opts = ImportOptions {
        folder: Some(folder),
        name: info.title.clone(),
        tags,
        auto_ocr: false,
        pos: None,
        source: Some("printer".into()),
        untracked: false,
        // the 바로 세우기 switch (on unless turned off): printouts arrive upright
        upright: d.db.lock().setting("desk.auto_upright")?.as_deref() != Some("0"),
    };
    // Every print job stays its own document — never merged into an earlier one (a stale
    // `printer.auto_bind` from older versions is ignored).
    d.import_file(p, &opts)?;
    // Originals now live in the blob store; the spool copy is no longer needed.
    let _ = std::fs::remove_file(p);
    let _ = std::fs::remove_file(sidecar);
    Ok(())
}

fn print_target_folder(d: &Desk) -> Result<crate::model::Id> {
    let db = d.db.lock();
    let sys = db.system_folders()?;
    let chosen = db
        .setting("printer.target_folder")?
        .and_then(|s| s.parse::<crate::model::Id>().ok())
        .filter(|f| *f != sys.trash && *f != sys.tags && *f != sys.links);
    Ok(match chosen {
        Some(f)
            if matches!(
                db.folder_kind(f),
                Ok(crate::model::FolderKind::Workspace | crate::model::FolderKind::User)
            ) =>
        {
            f
        }
        _ => sys.workspace,
    })
}

fn import_watched(d: &Desk, p: &Path, cfg: &WatchCfg, size: u64, mtime: i64) -> Result<()> {
    let key = p.to_string_lossy().to_string();
    if d.db.lock().was_imported(&key, size, mtime)? {
        return Ok(());
    }
    let opts = ImportOptions {
        folder: Some(cfg.target),
        name: None,
        tags: cfg.tags.clone(),
        auto_ocr: cfg.auto_ocr,
        pos: None,
        source: Some("watch".into()),
        untracked: false,
        upright: false,
    };
    let doc = d.import_file(p, &opts)?;
    d.db.lock().mark_imported(&key, size, mtime, doc)?;
    Ok(())
}
