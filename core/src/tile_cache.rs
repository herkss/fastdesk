//! Two-tier mip-map tile cache.
//!
//! * Levels: 0 = 1/8, 1 = 1/4, 2 = 1/2, 3 = 1/1 of the base raster (`BASE_DPI`).
//! * L1: in-memory LRU bounded by a byte budget (never grows past it → no OOM).
//! * L2: on-disk tiles (lossless WebP or raw RGBA) under `<root>/tiles/…`.
//! * A pool of background workers renders/decodes; UI-facing `get` never blocks — it returns
//!   the tile if it is in memory, otherwise queues it and a `TileReady` event follows.

use crate::error::{FdError, Result};
use crate::events::{Event, EventBus};
use crate::model::SourceKind;
use crate::pdf_engine;
use image::RgbaImage;
use lru::LruCache;
use parking_lot::{Condvar, Mutex};
use std::collections::{BinaryHeap, HashMap, HashSet};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::thread::JoinHandle;

pub const BASE_DPI: f64 = 200.0;
pub const LEVELS: u8 = 4;
pub const TILE: u32 = 512;

/// Pixels per point at a level.
pub fn level_scale(level: u8) -> f64 {
    (BASE_DPI / 72.0) / f64::from(1u32 << (LEVELS - 1 - level.min(LEVELS - 1)))
}

/// (width px, height px, columns, rows) of a page at a level.
pub fn level_dims(w_pt: f64, h_pt: f64, level: u8) -> (u32, u32, u32, u32) {
    let s = level_scale(level);
    let w = (w_pt * s).round().max(1.0) as u32;
    let h = (h_pt * s).round().max(1.0) as u32;
    (w, h, w.div_ceil(TILE), h.div_ceil(TILE))
}

#[derive(Debug, Clone, PartialEq, Eq, Hash, serde::Serialize, serde::Deserialize)]
pub struct TileKey {
    pub blob: String,
    pub page: u32,
    pub level: u8,
    pub tx: u32,
    pub ty: u32,
}

#[derive(Debug)]
pub struct Tile {
    pub width: u32,
    pub height: u32,
    /// Straight (non-premultiplied) RGBA8.
    pub rgba: Vec<u8>,
}

impl Tile {
    fn bytes(&self) -> usize {
        self.rgba.len() + 64
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Priority {
    /// Background pyramid pre-generation (disk only).
    Prefetch = 0,
    /// Tiles in the current viewport.
    Visible = 1,
    /// Desk card thumbnails — first thing the user sees after import/print.
    Thumbnail = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum L2Format {
    WebP,
    Raw,
}

/// Supplies source bytes and page sizes to workers.
pub trait SourceProvider: Send + Sync {
    fn source(&self, blob: &str) -> Result<(SourceKind, Arc<Vec<u8>>)>;
    fn page_size(&self, blob: &str, page: u32) -> Result<(f64, f64)>;
}

#[derive(Debug, PartialEq, Eq)]
struct Job {
    prio: Priority,
    seq: u64,
    blob: String,
    page: u32,
    /// `None` = whole pyramid (prefetch).
    level: Option<u8>,
}

impl Ord for Job {
    fn cmp(&self, o: &Self) -> std::cmp::Ordering {
        // Higher priority first; within Visible newest first (viewport moved on), else FIFO.
        self.prio.cmp(&o.prio).then_with(|| {
            if self.prio == Priority::Visible {
                self.seq.cmp(&o.seq)
            } else {
                o.seq.cmp(&self.seq)
            }
        })
    }
}
impl PartialOrd for Job {
    fn partial_cmp(&self, o: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(o))
    }
}

struct L1 {
    lru: LruCache<TileKey, Arc<Tile>>,
    bytes: usize,
    cap: usize,
}

impl L1 {
    fn insert(&mut self, k: TileKey, t: Arc<Tile>) {
        let sz = t.bytes();
        if let Some(old) = self.lru.put(k, t) {
            self.bytes -= old.bytes();
        }
        self.bytes += sz;
        while self.bytes > self.cap {
            match self.lru.pop_lru() {
                Some((_, v)) => self.bytes -= v.bytes(),
                None => break,
            }
        }
    }
}

struct Shared {
    l1: Mutex<L1>,
    l2_dir: PathBuf,
    format: L2Format,
    queue: Mutex<BinaryHeap<Job>>,
    cv: Condvar,
    inflight: Mutex<HashSet<(String, u32, Option<u8>)>>,
    seq: AtomicU64,
    stop: AtomicBool,
    events: EventBus,
    provider: Arc<dyn SourceProvider>,
    rendered: AtomicU64,
    /// Pages whose source lives on a collaborator's desk (shared canvas): their tiles come over
    /// the network (`import_level`) and are never rendered here. Value = page size in points.
    foreign: Mutex<HashMap<(String, u32), (f64, f64)>>,
}

pub struct TileCache {
    sh: Arc<Shared>,
    workers: Vec<JoinHandle<()>>,
}

#[derive(Debug, Clone, serde::Serialize)]
pub struct CacheStats {
    pub l1_bytes: usize,
    pub l1_tiles: usize,
    pub l1_capacity: usize,
    pub queued: usize,
    pub pages_rendered: u64,
}

impl TileCache {
    pub fn new(
        l2_dir: PathBuf,
        l1_capacity: usize,
        format: L2Format,
        workers: usize,
        provider: Arc<dyn SourceProvider>,
        events: EventBus,
    ) -> Result<Self> {
        std::fs::create_dir_all(&l2_dir)?;
        let sh = Arc::new(Shared {
            l1: Mutex::new(L1 {
                lru: LruCache::unbounded(),
                bytes: 0,
                cap: l1_capacity,
            }),
            l2_dir,
            format,
            queue: Mutex::new(BinaryHeap::new()),
            cv: Condvar::new(),
            inflight: Mutex::new(HashSet::new()),
            seq: AtomicU64::new(0),
            stop: AtomicBool::new(false),
            events,
            provider,
            rendered: AtomicU64::new(0),
            foreign: Mutex::new(HashMap::new()),
        });
        let workers = (0..workers.max(1))
            .map(|i| {
                let sh = sh.clone();
                std::thread::Builder::new()
                    .name(format!("fd-tile-{i}"))
                    .spawn(move || worker(sh))
                    .expect("spawn tile worker")
            })
            .collect();
        Ok(Self { sh, workers })
    }

    /// Non-blocking: memory hit or `None` (and the tile's level is queued).
    pub fn get(&self, key: &TileKey) -> Option<Arc<Tile>> {
        if let Some(t) = self.sh.l1.lock().lru.get(key).cloned() {
            return Some(t);
        }
        let prio = if key.level == 0 {
            Priority::Thumbnail
        } else {
            Priority::Visible
        };
        self.enqueue(&key.blob, key.page, Some(key.level), prio);
        None
    }

    /// Blocking fetch (export/tests/background use only — never from the UI thread).
    pub fn get_blocking(&self, key: &TileKey) -> Result<Arc<Tile>> {
        if let Some(t) = self.sh.l1.lock().lru.get(key).cloned() {
            return Ok(t);
        }
        if let Some(t) = load_l2(&self.sh, key)? {
            let t = Arc::new(t);
            self.sh.l1.lock().insert(key.clone(), t.clone());
            return Ok(t);
        }
        // Render to L2 only, then admit just the requested tile (a whole level may exceed L1).
        render_level(&self.sh, &key.blob, key.page, key.level, false)?;
        let t = Arc::new(
            load_l2(&self.sh, key)?.ok_or_else(|| FdError::NotFound(format!("tile {key:?}")))?,
        );
        self.sh.l1.lock().insert(key.clone(), t.clone());
        Ok(t)
    }

    pub fn request(&self, blob: &str, page: u32, level: u8, prio: Priority) {
        self.enqueue(blob, page, Some(level), prio);
    }

    /// Queue thumbnails first, then (optionally) the full pyramid in the background.
    pub fn prefetch(&self, pages: &[(String, u32)], pyramid: bool) {
        for (b, p) in pages {
            self.enqueue(b, *p, Some(0), Priority::Thumbnail);
        }
        if pyramid {
            for (b, p) in pages {
                self.enqueue(b, *p, None, Priority::Prefetch);
            }
        }
    }

    fn enqueue(&self, blob: &str, page: u32, level: Option<u8>, prio: Priority) {
        if !self
            .sh
            .inflight
            .lock()
            .insert((blob.to_string(), page, level))
        {
            return;
        }
        let seq = self.sh.seq.fetch_add(1, Ordering::Relaxed);
        self.sh.queue.lock().push(Job {
            prio,
            seq,
            blob: blob.into(),
            page,
            level,
        });
        self.sh.cv.notify_one();
    }

    /// Drop queued viewport requests that are no longer visible.
    pub fn cancel_visible(&self) {
        let mut q = self.sh.queue.lock();
        let mut infl = self.sh.inflight.lock();
        let kept: Vec<Job> = q
            .drain()
            .filter(|j| {
                let keep = j.prio != Priority::Visible;
                if !keep {
                    infl.remove(&(j.blob.clone(), j.page, j.level));
                }
                keep
            })
            .collect();
        q.extend(kept);
    }

    pub fn set_capacity(&self, bytes: usize) {
        let mut l1 = self.sh.l1.lock();
        l1.cap = bytes;
        while l1.bytes > l1.cap {
            match l1.lru.pop_lru() {
                Some((_, v)) => l1.bytes -= v.bytes(),
                None => break,
            }
        }
    }

    pub fn stats(&self) -> CacheStats {
        let l1 = self.sh.l1.lock();
        CacheStats {
            l1_bytes: l1.bytes,
            l1_tiles: l1.lru.len(),
            l1_capacity: l1.cap,
            queued: self.sh.queue.lock().len(),
            pages_rendered: self.sh.rendered.load(Ordering::Relaxed),
        }
    }

    pub fn contains_l1(&self, key: &TileKey) -> bool {
        self.sh.l1.lock().lru.contains(key)
    }

    /// A page whose tiles came from a collaborator (see `import_level`).
    pub fn is_foreign(&self, blob: &str, page: u32) -> bool {
        self.sh
            .foreign
            .lock()
            .contains_key(&(blob.to_string(), page))
    }

    pub fn has_l2_level(&self, blob: &str, page: u32, level: u8) -> bool {
        level_dir(&self.sh, blob, page, level)
            .join("done")
            .is_file()
    }

    /// A level of a local page as one lossless WebP image (for a collaborator browsing this desk)
    /// and the page size in points.
    pub fn export_level(&self, blob: &str, page: u32, level: u8) -> Result<(Vec<u8>, f64, f64)> {
        let level = level.min(LEVELS - 1);
        let (w, h) = self.sh.provider.page_size(blob, page)?;
        let img = render_raster(&self.sh, blob, page, level)?;
        Ok((encode_tile(L2Format::WebP, &img)?, w, h))
    }

    /// Store a level received from a collaborator (see `export_level`) as if rendered here;
    /// a `TileReady` event follows like for any other tile.
    pub fn import_level(
        &self,
        blob: &str,
        page: u32,
        level: u8,
        webp: &[u8],
        size: (f64, f64),
    ) -> Result<()> {
        if !crate::blob_store::is_valid_hash(blob) || level >= LEVELS {
            return Err(FdError::Invalid("bad tile".into()));
        }
        let img = image::load_from_memory_with_format(webp, image::ImageFormat::WebP)?.to_rgba8();
        let (w, h, _, _) = level_dims(size.0, size.1, level);
        if img.width() != w || img.height() != h {
            return Err(FdError::Invalid("tile size does not match the page".into()));
        }
        self.sh
            .foreign
            .lock()
            .insert((blob.to_string(), page), size);
        store_level(&self.sh, blob, page, level, &img, true)?;
        self.sh.events.emit(Event::TileReady {
            blob: blob.to_string(),
            page,
            level,
        });
        Ok(())
    }

    /// Block until the queue is empty and workers are idle (tests / shutdown).
    pub fn wait_idle(&self, timeout: std::time::Duration) -> bool {
        let end = std::time::Instant::now() + timeout;
        while std::time::Instant::now() < end {
            if self.sh.queue.lock().is_empty() && self.sh.inflight.lock().is_empty() {
                return true;
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        false
    }
}

impl Drop for TileCache {
    fn drop(&mut self) {
        self.sh.stop.store(true, Ordering::SeqCst);
        self.sh.cv.notify_all();
        for w in self.workers.drain(..) {
            let _ = w.join();
        }
    }
}

fn worker(sh: Arc<Shared>) {
    loop {
        let job = {
            let mut q = sh.queue.lock();
            loop {
                if sh.stop.load(Ordering::SeqCst) {
                    return;
                }
                if let Some(j) = q.pop() {
                    break j;
                }
                sh.cv.wait(&mut q);
            }
        };
        let res = match job.level {
            Some(level) => {
                let key0 = TileKey {
                    blob: job.blob.clone(),
                    page: job.page,
                    level,
                    tx: 0,
                    ty: 0,
                };
                let to_l1 = job.prio >= Priority::Visible;
                let cached = to_l1
                    && (sh.l1.lock().lru.contains(&key0)
                        || load_level_l2_into_l1(&sh, &job.blob, job.page, level).unwrap_or(false));
                let foreign = sh
                    .foreign
                    .lock()
                    .contains_key(&(job.blob.clone(), job.page));
                if cached {
                    Ok(())
                } else if foreign {
                    // not here yet: the shared canvas fetches it from the collaborator
                    sh.inflight.lock().remove(&(job.blob, job.page, job.level));
                    continue;
                } else {
                    render_level(&sh, &job.blob, job.page, level, to_l1)
                }
                .map(|_| {
                    if to_l1 {
                        sh.events.emit(Event::TileReady {
                            blob: job.blob.clone(),
                            page: job.page,
                            level,
                        });
                    }
                })
            }
            None if sh
                .foreign
                .lock()
                .contains_key(&(job.blob.clone(), job.page)) =>
            {
                Ok(())
            }
            None => render_pyramid(&sh, &job.blob, job.page),
        };
        // NotFound = the page's source is not on this desk (a collaborator's shared canvas whose
        // tiles are still on their way, or a deleted blob): nothing to report.
        match res {
            Err(FdError::NotFound(_)) | Ok(()) => {}
            Err(e) => sh.events.emit(Event::Error {
                message: format!(
                    "tile {}#{}: {e}",
                    &job.blob[..8.min(job.blob.len())],
                    job.page
                ),
            }),
        }
        sh.inflight.lock().remove(&(job.blob, job.page, job.level));
    }
}

fn level_dir(sh: &Shared, blob: &str, page: u32, level: u8) -> PathBuf {
    sh.l2_dir
        .join(&blob[..2.min(blob.len())])
        .join(blob)
        .join(page.to_string())
        .join(level.to_string())
}

fn tile_path(sh: &Shared, k: &TileKey) -> PathBuf {
    let ext = if sh.format == L2Format::WebP {
        "webp"
    } else {
        "raw"
    };
    level_dir(sh, &k.blob, k.page, k.level).join(format!("{}_{}.{ext}", k.tx, k.ty))
}

fn load_l2(sh: &Shared, k: &TileKey) -> Result<Option<Tile>> {
    if !level_dir(sh, &k.blob, k.page, k.level)
        .join("done")
        .is_file()
    {
        return Ok(None);
    }
    let p = tile_path(sh, k);
    let bytes = match std::fs::read(&p) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.into()),
    };
    Ok(Some(decode_tile(sh.format, &bytes)?))
}

fn decode_tile(fmt: L2Format, bytes: &[u8]) -> Result<Tile> {
    match fmt {
        L2Format::Raw => {
            if bytes.len() < 8 {
                return Err(FdError::Invalid("short raw tile".into()));
            }
            let w = u32::from_le_bytes(bytes[0..4].try_into().unwrap());
            let h = u32::from_le_bytes(bytes[4..8].try_into().unwrap());
            Ok(Tile {
                width: w,
                height: h,
                rgba: bytes[8..].to_vec(),
            })
        }
        L2Format::WebP => {
            let img =
                image::load_from_memory_with_format(bytes, image::ImageFormat::WebP)?.to_rgba8();
            Ok(Tile {
                width: img.width(),
                height: img.height(),
                rgba: img.into_raw(),
            })
        }
    }
}

fn encode_tile(fmt: L2Format, img: &RgbaImage) -> Result<Vec<u8>> {
    Ok(match fmt {
        L2Format::Raw => {
            let mut v = Vec::with_capacity(8 + img.as_raw().len());
            v.extend_from_slice(&img.width().to_le_bytes());
            v.extend_from_slice(&img.height().to_le_bytes());
            v.extend_from_slice(img.as_raw());
            v
        }
        L2Format::WebP => {
            let mut buf = std::io::Cursor::new(Vec::new());
            image::codecs::webp::WebPEncoder::new_lossless(&mut buf).encode(
                img.as_raw(),
                img.width(),
                img.height(),
                image::ExtendedColorType::Rgba8,
            )?;
            buf.into_inner()
        }
    })
}

fn load_level_l2_into_l1(sh: &Shared, blob: &str, page: u32, level: u8) -> Result<bool> {
    let foreign = sh.foreign.lock().get(&(blob.to_string(), page)).copied();
    let (w_pt, h_pt) = match foreign {
        Some(s) => s,
        None => sh.provider.page_size(blob, page)?,
    };
    let (_, _, cols, rows) = level_dims(w_pt, h_pt, level);
    let mut tiles = vec![];
    for ty in 0..rows {
        for tx in 0..cols {
            let k = TileKey {
                blob: blob.into(),
                page,
                level,
                tx,
                ty,
            };
            match load_l2(sh, &k)? {
                Some(t) => tiles.push((k, Arc::new(t))),
                None => return Ok(false),
            }
        }
    }
    let mut l1 = sh.l1.lock();
    for (k, t) in tiles {
        l1.insert(k, t);
    }
    Ok(true)
}

fn render_raster(sh: &Shared, blob: &str, page: u32, level: u8) -> Result<RgbaImage> {
    let (kind, bytes) = sh.provider.source(blob)?;
    let (w_pt, h_pt) = sh.provider.page_size(blob, page)?;
    let (w, h, _, _) = level_dims(w_pt, h_pt, level);
    let mut img = pdf_engine::render_page_keyed(blob, &bytes, kind, page, level_scale(level))?;
    if img.width() != w || img.height() != h {
        img = image::imageops::resize(&img, w, h, image::imageops::FilterType::Triangle);
    }
    sh.rendered.fetch_add(1, Ordering::Relaxed);
    Ok(img)
}

fn store_level(
    sh: &Shared,
    blob: &str,
    page: u32,
    level: u8,
    img: &RgbaImage,
    to_l1: bool,
) -> Result<()> {
    let dir = level_dir(sh, blob, page, level);
    std::fs::create_dir_all(&dir)?;
    let (cols, rows) = (img.width().div_ceil(TILE), img.height().div_ceil(TILE));
    let mut fresh = vec![];
    for ty in 0..rows {
        for tx in 0..cols {
            let x = tx * TILE;
            let y = ty * TILE;
            let tw = TILE.min(img.width() - x);
            let th = TILE.min(img.height() - y);
            let sub = image::imageops::crop_imm(img, x, y, tw, th).to_image();
            let k = TileKey {
                blob: blob.into(),
                page,
                level,
                tx,
                ty,
            };
            std::fs::write(tile_path(sh, &k), encode_tile(sh.format, &sub)?)?;
            if to_l1 {
                fresh.push((
                    k,
                    Arc::new(Tile {
                        width: tw,
                        height: th,
                        rgba: sub.into_raw(),
                    }),
                ));
            }
        }
    }
    std::fs::write(dir.join("done"), b"")?;
    if to_l1 {
        let mut l1 = sh.l1.lock();
        for (k, t) in fresh {
            l1.insert(k, t);
        }
    }
    Ok(())
}

fn render_level(sh: &Shared, blob: &str, page: u32, level: u8, to_l1: bool) -> Result<()> {
    let img = render_raster(sh, blob, page, level)?;
    store_level(sh, blob, page, level, &img, to_l1)
}

/// Render the 1/1 level once and derive the lower levels by halving (mip-map).
fn render_pyramid(sh: &Shared, blob: &str, page: u32) -> Result<()> {
    let missing: Vec<u8> = (0..LEVELS)
        .filter(|l| !level_dir(sh, blob, page, *l).join("done").is_file())
        .collect();
    if missing.is_empty() {
        return Ok(());
    }
    let top = LEVELS - 1;
    let (w_pt, h_pt) = sh.provider.page_size(blob, page)?;
    let mut img = render_raster(sh, blob, page, top)?;
    for level in (0..LEVELS).rev() {
        if level != top {
            let (w, h, _, _) = level_dims(w_pt, h_pt, level);
            img = image::imageops::resize(&img, w, h, image::imageops::FilterType::Triangle);
        }
        if missing.contains(&level) {
            store_level(sh, blob, page, level, &img, false)?;
        }
    }
    Ok(())
}
