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
    pub auto_bind: Option<bool>,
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
    // `printer.target_folder`); without one, or if it's gone/trash, they go to the Inbox.
    let folder = print_target_folder(d)?;
    let mut tags = info.tags.clone();
    if p.extension()
        .map(|e| e.eq_ignore_ascii_case("pdf"))
        .unwrap_or(false)
        && !tags.iter().any(|t| t == "print")
    {
        tags.push("print".into());
    }
    let opts = ImportOptions {
        folder: Some(folder),
        name: info.title.clone(),
        tags,
        auto_ocr: false,
        pos: None,
        source: Some("printer".into()),
    };
    let doc = d.import_file(p, &opts)?;
    // Default ON: print jobs are collected into the day's binder (묶음) on that desk.
    let auto_bind = info.auto_bind.unwrap_or_else(|| {
        d.db.lock()
            .setting("printer.auto_bind")
            .ok()
            .flatten()
            .as_deref()
            != Some("false")
    });
    if auto_bind {
        let mut db = d.db.lock();
        let offset: i64 = db
            .setting("tz_offset_minutes")
            .ok()
            .flatten()
            .and_then(|s| s.parse().ok())
            .unwrap_or(0);
        let name = print_binder_name(&db, crate::model::now_millis() + offset * 60_000);
        let binder = match db.find_binder_by_name(folder, &name)? {
            Some(b) => b,
            None => {
                // The binder takes the printed document's spot on the desk.
                let (x, y) = {
                    let doc = db.document(doc)?;
                    (doc.x, doc.y)
                };
                let b = db.create_empty_binder(folder, &name)?;
                db.set_positions(&[(b, x, y)])?;
                b
            }
        };
        db.append_to_binder(binder, doc)?;
        d.events.emit(Event::Changed {
            what: "desk".into(),
        });
    }
    // Originals now live in the blob store; the spool copy is no longer needed.
    let _ = std::fs::remove_file(p);
    let _ = std::fs::remove_file(sidecar);
    Ok(())
}

/// "<prefix> yyyy-mm-dd". The prefix follows the UI language (setting `printer.binder_prefix`).
pub fn print_binder_name(db: &crate::recipe_db::RecipeDb, local_ms: i64) -> String {
    let prefix = db
        .setting("printer.binder_prefix")
        .ok()
        .flatten()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "인쇄 묶음".to_string());
    format!("{} {}", prefix, date_string(local_ms))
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
                Ok(crate::model::FolderKind::Workspace
                    | crate::model::FolderKind::User
                    | crate::model::FolderKind::Inbox)
            ) =>
        {
            f
        }
        _ => sys.inbox,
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
    };
    let doc = d.import_file(p, &opts)?;
    d.db.lock().mark_imported(&key, size, mtime, doc)?;
    Ok(())
}

/// yyyy-mm-dd from unix millis (proleptic Gregorian, civil-from-days).
pub fn date_string(ms: i64) -> String {
    let days = ms.div_euclid(86_400_000);
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let dd = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    format!("{:04}-{:02}-{:02}", if m <= 2 { y + 1 } else { y }, m, dd)
}

#[cfg(test)]
mod tests {
    #[test]
    fn dates() {
        assert_eq!(super::date_string(0), "1970-01-01");
        assert_eq!(super::date_string(1_766_188_800_000), "2025-12-20");
        assert_eq!(super::date_string(951_782_400_000), "2000-02-29");
    }
}
