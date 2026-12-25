//! `Desk` — the engine facade used by the FFI layer and tests.

use crate::blob_store::BlobStore;
use crate::error::{FdError, Result};
use crate::events::{Event, EventBus};
use crate::ingest::Ingestor;
use crate::model::*;
use crate::ocr_engine::{OcrEngine, TesseractCli, TextJob, TextWorker};
use crate::package;
use crate::pdf_engine::{self, AnnotationMode, ExportPage, ImageFormat};
use crate::recipe_db::{RecipeDb, RestoreDoc, RestorePage};
use crate::tile_cache::{L2Format, Priority, SourceProvider, Tile, TileCache, TileKey};
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Instant;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct DeskOptions {
    /// L1 tile memory budget in bytes.
    pub l1_bytes: usize,
    pub tile_workers: usize,
    /// Store L2 tiles as raw RGBA instead of lossless WebP (faster, larger).
    pub raw_tiles: bool,
    /// Pre-generate every pyramid level in the background after import.
    pub pyramid: bool,
    pub pdfium_dir: Option<PathBuf>,
    pub font_path: Option<PathBuf>,
    pub tesseract_path: Option<PathBuf>,
    pub ocr_langs: String,
    /// Inbox spool directory (virtual printer drop). Defaults to `<root>/Inbox`.
    pub inbox_dir: Option<PathBuf>,
    /// Start inbox/watched-folder monitoring on open.
    pub start_ingest: bool,
}

impl Default for DeskOptions {
    fn default() -> Self {
        Self {
            l1_bytes: 512 << 20,
            tile_workers: std::thread::available_parallelism()
                .map(|n| n.get().saturating_sub(1).clamp(1, 4))
                .unwrap_or(2),
            raw_tiles: false,
            pyramid: true,
            pdfium_dir: None,
            font_path: None,
            tesseract_path: None,
            ocr_langs: "kor+jpn+eng".into(),
            inbox_dir: None,
            start_ingest: false,
        }
    }
}

type CachedSource = (String, SourceKind, Arc<Vec<u8>>);
/// Everything needed to export one page.
type ExportRow = (
    Page,
    SourceKind,
    Arc<Vec<u8>>,
    Vec<Annotation>,
    Option<(String, PageNumbering)>,
);

/// Blob bytes + page sizes for workers, with a small byte cache.
pub struct Sources {
    blobs: BlobStore,
    db: Arc<Mutex<RecipeDb>>,
    cache: Mutex<Vec<CachedSource>>,
    sizes: Mutex<HashMap<(String, u32), (f64, f64)>>,
}

impl SourceProvider for Sources {
    fn source(&self, blob: &str) -> Result<(SourceKind, Arc<Vec<u8>>)> {
        {
            let mut c = self.cache.lock();
            if let Some(i) = c.iter().position(|(k, _, _)| k == blob) {
                let e = c.remove(i);
                let out = (e.1, e.2.clone());
                c.push(e);
                return Ok(out);
            }
        }
        let kind = self.db.lock().blob_kind(blob)?;
        let bytes = Arc::new(self.blobs.read(blob)?);
        let mut c = self.cache.lock();
        // Keep at most ~256MB of hot source bytes.
        while c.len() > 1 && c.iter().map(|e| e.2.len()).sum::<usize>() + bytes.len() > 256 << 20 {
            c.remove(0);
        }
        c.push((blob.to_string(), kind, bytes.clone()));
        Ok((kind, bytes))
    }

    fn page_size(&self, blob: &str, page: u32) -> Result<(f64, f64)> {
        if let Some(s) = self.sizes.lock().get(&(blob.to_string(), page)) {
            return Ok(*s);
        }
        let sizes = self.db.lock().blob_pages(blob)?;
        let mut m = self.sizes.lock();
        for (i, s) in sizes.iter().enumerate() {
            m.insert((blob.to_string(), i as u32), *s);
        }
        m.get(&(blob.to_string(), page))
            .copied()
            .ok_or_else(|| FdError::NotFound(format!("page {page} of blob {blob}")))
    }
}

pub struct Desk {
    root: PathBuf,
    pub db: Arc<Mutex<RecipeDb>>,
    pub blobs: BlobStore,
    pub events: EventBus,
    pub tiles: TileCache,
    sources: Arc<Sources>,
    text: TextWorker,
    /// Tesseract, when installed (also used to tell which way up a scan is).
    tesseract: Option<Arc<TesseractCli>>,
    ocr_available: bool,
    ocr_langs: Arc<Mutex<String>>,
    pyramid: bool,
    inbox_dir: PathBuf,
    ingest: Mutex<Option<Ingestor>>,
    /// Collaboration service (LAN discovery, encrypted transfers), started by `share.start`.
    pub(crate) share: Mutex<Option<Arc<crate::share::ShareService>>>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(default)]
pub struct ImportOptions {
    pub folder: Option<Id>,
    pub name: Option<String>,
    pub tags: Vec<String>,
    pub auto_ocr: bool,
    pub pos: Option<(f64, f64)>,
    /// Origin label for the `DocumentImported` event (file, printer, watch, scan, …).
    pub source: Option<String>,
    /// Not an undoable step (documents received from collaborators).
    #[serde(skip)]
    pub untracked: bool,
    /// Turn pages upright by their text direction while the document is created (print jobs, while
    /// the 바로 세우기 switch is on) — it appears on the desk already upright.
    #[serde(default)]
    pub upright: bool,
}

#[derive(Debug, Clone, Serialize)]
pub struct Status {
    pub root: String,
    pub pdfium: bool,
    pub ocr: bool,
    pub ocr_langs: String,
    pub inbox_dir: String,
    pub text_pending: usize,
    pub tiles: crate::tile_cache::CacheStats,
}

pub const SUPPORTED_EXT: &[&str] = &[
    "pdf", "png", "jpg", "jpeg", "tif", "tiff", "bmp", "gif", "webp",
];

impl Desk {
    pub fn open(root: impl Into<PathBuf>, opts: DeskOptions) -> Result<Arc<Self>> {
        let root = root.into();
        std::fs::create_dir_all(&root)?;
        if let Some(d) = &opts.pdfium_dir {
            pdf_engine::add_library_dir(d);
        }
        if opts.font_path.is_some() {
            pdf_engine::set_font_path(opts.font_path.clone());
        }
        let db = Arc::new(Mutex::new(RecipeDb::open(&root.join("recipe.db"))?));
        let blobs = BlobStore::open(root.join("blobs"))?;
        let events = EventBus::default();
        let sources = Arc::new(Sources {
            blobs: blobs.clone(),
            db: db.clone(),
            cache: Mutex::new(vec![]),
            sizes: Mutex::new(HashMap::new()),
        });
        let tiles = TileCache::new(
            root.join("tiles"),
            opts.l1_bytes,
            if opts.raw_tiles {
                L2Format::Raw
            } else {
                L2Format::WebP
            },
            opts.tile_workers,
            sources.clone(),
            events.clone(),
        )?;
        let tesseract =
            TesseractCli::detect(opts.tesseract_path.as_deref(), root.join("tmp")).map(Arc::new);
        let engine: Option<Arc<dyn OcrEngine>> = tesseract.clone().map(|t| t as Arc<dyn OcrEngine>);
        let ocr_available = engine.is_some();
        let ocr_langs = Arc::new(Mutex::new(opts.ocr_langs.clone()));
        let text = TextWorker::start(
            db.clone(),
            sources.clone(),
            engine,
            ocr_langs.clone(),
            events.clone(),
        );
        let inbox_dir = opts.inbox_dir.clone().unwrap_or_else(|| root.join("Inbox"));
        std::fs::create_dir_all(&inbox_dir)?;
        let desk = Arc::new(Self {
            root,
            db,
            blobs,
            events,
            tiles,
            sources,
            text,
            tesseract,
            ocr_available,
            ocr_langs,
            pyramid: opts.pyramid,
            inbox_dir,
            ingest: Mutex::new(None),
            share: Mutex::new(None),
        });
        if opts.start_ingest {
            desk.start_ingest()?;
        }
        Ok(desk)
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn inbox_dir(&self) -> &Path {
        &self.inbox_dir
    }

    pub fn status(&self) -> Status {
        Status {
            root: self.root.to_string_lossy().into(),
            pdfium: pdf_engine::available(),
            ocr: self.ocr_available,
            ocr_langs: self.ocr_langs.lock().clone(),
            inbox_dir: self.inbox_dir.to_string_lossy().into(),
            text_pending: self.text.pending(),
            tiles: self.tiles.stats(),
        }
    }

    pub fn set_ocr_langs(&self, langs: &str) {
        *self.ocr_langs.lock() = langs.to_string();
    }

    // ------------------------------------------------------------------ ingestion

    pub fn start_ingest(self: &Arc<Self>) -> Result<()> {
        let mut g = self.ingest.lock();
        if g.is_none() {
            *g = Some(Ingestor::start(
                Arc::downgrade(self),
                self.inbox_dir.clone(),
            )?);
        }
        Ok(())
    }

    pub fn stop_ingest(&self) {
        self.ingest.lock().take();
    }

    /// Re-read watched folder configuration (after add/remove).
    pub fn reload_watches(&self) {
        if let Some(i) = self.ingest.lock().as_ref() {
            i.reload();
        }
    }

    /// Turn the pages of these documents so their content reads upright (used after unbinding /
    /// splitting). Pages whose direction the text layer shows are turned here as one undo step;
    /// the rest (scans without text) are returned for the caller to check by OCR.
    pub fn upright_pages(&self, doc_ids: &[Id]) -> Result<UprightResult> {
        let mut set = vec![];
        let mut unknown = vec![];
        let pages: Vec<Page> = {
            let db = self.db.lock();
            let mut v = vec![];
            for id in doc_ids {
                v.extend(db.pages(*id)?);
            }
            v
        };
        for p in pages {
            let turn = match self.sources.source(&p.blob) {
                Ok((SourceKind::Pdf, bytes)) => pdf_engine::upright_turn(&bytes, p.src_index)?,
                _ => None,
            };
            match turn {
                Some(t) if t != p.rotation.rem_euclid(360) => set.push((p.id, t)),
                Some(_) => {}
                None => unknown.push(p.id),
            }
        }
        // scans: Tesseract (when installed) reads each page in all four directions
        if let Some(tess) = &self.tesseract {
            let langs = self.ocr_langs.lock().clone();
            let mut still = vec![];
            for id in unknown {
                let p = self.db.lock().page(id)?;
                let turn = self.sources.source(&p.blob).ok().and_then(|(kind, bytes)| {
                    let img = pdf_engine::render_page_keyed(
                        &p.blob,
                        &bytes,
                        kind,
                        p.src_index,
                        150.0 / 72.0,
                    )
                    .ok()?;
                    tess.upright_turn(&img, &langs)
                });
                match turn {
                    Some(t) if t != p.rotation.rem_euclid(360) => set.push((p.id, t)),
                    Some(_) => {}
                    None => still.push(id),
                }
            }
            unknown = still;
        }
        let rotated = set.len();
        if rotated > 0 {
            self.db.lock().set_rotations("Turn upright", &set)?;
        }
        Ok(UprightResult { rotated, unknown })
    }

    /// Open a file from this PC in the viewer without putting it on any desk: it is imported
    /// outside undo into the hidden Links root and removed again by [`Desk::close_viewing`].
    pub fn open_for_viewing(&self, path: &Path) -> Result<Id> {
        let links = self.db.lock().system_folders()?.links;
        self.import_file(
            path,
            &ImportOptions {
                folder: Some(links),
                source: Some("view".into()),
                untracked: true,
                ..Default::default()
            },
        )
    }

    /// Drop documents opened with [`Desk::open_for_viewing`] (None = all of them).
    pub fn close_viewing(&self, ids: Option<&[Id]>) -> Result<usize> {
        let n = self.db.lock().discard_viewing(ids)?;
        let _ = self.collect_garbage();
        Ok(n)
    }

    pub fn import_file(&self, path: &Path, opts: &ImportOptions) -> Result<Id> {
        let ext = path
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        if ext == "xps" || ext == "oxps" {
            return Err(FdError::Unsupported(
                "XPS spool files are not supported; print with the FastDesk (PDF) printer".into(),
            ));
        }
        let bytes = std::fs::read(path)?;
        if pdf_engine::is_pdf(&bytes) {
            if let Some(id) = self.restore_embedded_package(&bytes, opts)? {
                return Ok(id);
            }
        }
        let mut o = opts.clone();
        if o.name.is_none() {
            o.name = Some(
                path.file_stem()
                    .map(|s| s.to_string_lossy().to_string())
                    .unwrap_or_else(|| "Untitled".into()),
            );
        }
        let orig = path
            .file_name()
            .map(|s| s.to_string_lossy().to_string())
            .unwrap_or_default();
        self.import_bytes(&bytes, &orig, &o)
    }

    /// Import bytes: store the original once (dedupe), create the recipe, queue thumbnails
    /// and text extraction. Returns as soon as the card can be shown.
    pub fn import_bytes(&self, bytes: &[u8], orig_name: &str, opts: &ImportOptions) -> Result<Id> {
        let t0 = Instant::now();
        let probe = pdf_engine::probe(bytes, false)?;
        let put = self.blobs.put_bytes(bytes)?;
        let name = opts.name.clone().unwrap_or_else(|| {
            Path::new(orig_name)
                .file_stem()
                .map(|s| s.to_string_lossy().to_string())
                .unwrap_or_else(|| "Untitled".into())
        });
        let pages: Vec<NewPage> = probe
            .pages
            .iter()
            .enumerate()
            .map(|(i, (w, h))| NewPage {
                blob: put.sha256.clone(),
                src_index: i as u32,
                width: *w,
                height: *h,
            })
            .collect();
        // read before the desk is locked: the clockwise turn that makes each page read upright
        let turns: Vec<Option<i32>> = if opts.upright && probe.kind == SourceKind::Pdf {
            (0..pages.len() as u32)
                .map(|i| pdf_engine::upright_turn(bytes, i).ok().flatten())
                .collect()
        } else {
            vec![]
        };
        let (doc, folder, page_rows) = {
            let mut db = self.db.lock();
            db.register_blob(
                &put.sha256,
                put.size,
                probe.kind,
                orig_name,
                pages.len() as u32,
            )?;
            db.register_blob_pages(&put.sha256, &probe.pages)?;
            let folder = match opts.folder {
                Some(f) => f,
                None => db.system_folders()?.workspace,
            };
            let doc = if opts.untracked {
                db.untracked(|db| db.create_document(folder, &name, &pages, opts.pos))?
            } else {
                db.create_document(folder, &name, &pages, opts.pos)?
            };
            if !opts.tags.is_empty() {
                db.tag_quiet(&[doc], &opts.tags)?;
            }
            if turns.iter().any(|t| t.is_some_and(|t| t != 0)) {
                let rows = db.pages(doc)?;
                let set: Vec<(Id, i32)> = rows
                    .iter()
                    .zip(&turns)
                    .filter_map(|(p, t)| t.filter(|t| *t != 0).map(|t| (p.id, t)))
                    .collect();
                // part of adding the document (its undo removes the document altogether)
                db.untracked(|db| db.set_rotations("Turn upright", &set))?;
            }
            (doc, folder, db.pages(doc)?)
        };
        // Cover thumbnail first, then the remaining thumbnails, then the pyramid.
        let keys: Vec<(String, u32)> = page_rows
            .iter()
            .map(|p| (p.blob.clone(), p.src_index))
            .collect();
        self.tiles.prefetch(&keys, self.pyramid);
        for p in &page_rows {
            self.text.submit(TextJob {
                page_id: p.id,
                blob: p.blob.clone(),
                src_index: p.src_index,
                kind: probe.kind,
                force_ocr: false,
                ocr: opts.auto_ocr,
            });
        }
        self.events.emit(Event::DocumentImported {
            doc_id: doc,
            folder_id: folder,
            name,
            source: opts.source.clone().unwrap_or_else(|| "file".into()),
            elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
        });
        Ok(doc)
    }

    /// Import scanned images (WIA/TWAIN front-ends hand over files) as one document.
    pub fn import_scan(&self, files: &[PathBuf], name: Option<&str>, auto_ocr: bool) -> Result<Id> {
        if files.is_empty() {
            return Err(FdError::Invalid("no scanned pages".into()));
        }
        let inbox = self.db.lock().system_folders()?.inbox;
        let opts = ImportOptions {
            folder: Some(inbox),
            name: name.map(str::to_string),
            tags: vec!["scan".into()],
            auto_ocr,
            pos: None,
            source: Some("scan".into()),
            untracked: false,
            upright: false,
        };
        let first = self.import_file(&files[0], &opts)?;
        if files.len() > 1 {
            let mut more = vec![];
            for f in &files[1..] {
                more.push(self.import_file(
                    f,
                    &ImportOptions {
                        folder: Some(inbox),
                        auto_ocr,
                        source: Some("scan".into()),
                        untracked: false,
                        ..Default::default()
                    },
                )?);
            }
            let mut all = vec![first];
            all.extend(more);
            let mut db = self.db.lock();
            let merged = db.merge(&all, Some(name.unwrap_or("Scan")))?;
            db.tag_quiet(&[merged], &["scan".to_string()])?;
            return Ok(merged);
        }
        Ok(first)
    }

    // ------------------------------------------------------------------ text / OCR

    /// Queue OCR for pages (or a whole document) without text.
    pub fn ocr_document(&self, doc: Id, force: bool) -> Result<usize> {
        let pages = self.db.lock().pages(doc)?;
        let mut n = 0;
        for p in pages {
            if !force
                && self
                    .db
                    .lock()
                    .page_text(p.id)?
                    .map(|(_, t)| !t.trim().is_empty())
                    .unwrap_or(false)
            {
                continue;
            }
            let kind = self.db.lock().blob_kind(&p.blob)?;
            self.text.submit(TextJob {
                page_id: p.id,
                blob: p.blob.clone(),
                src_index: p.src_index,
                kind,
                force_ocr: force,
                ocr: true,
            });
            n += 1;
        }
        Ok(n)
    }

    pub fn text_pending(&self) -> usize {
        self.text.pending()
    }

    // ------------------------------------------------------------------ tiles

    pub fn tile(&self, key: &TileKey) -> Option<Arc<Tile>> {
        self.tiles.get(key)
    }

    pub fn request_tiles(&self, keys: &[(String, u32, u8)]) {
        for (b, p, l) in keys {
            self.tiles.request(
                b,
                *p,
                *l,
                if *l == 0 {
                    Priority::Thumbnail
                } else {
                    Priority::Visible
                },
            );
        }
    }

    // ------------------------------------------------------------------ export

    fn export_pages(&self, doc_ids: &[Id]) -> Result<Vec<ExportRow>> {
        let mut rows = vec![];
        {
            let db = self.db.lock();
            for id in doc_ids {
                let d = db.document(*id)?;
                let pages = db.pages(*id)?;
                let total = pages.len() as i64;
                for (i, p) in pages.into_iter().enumerate() {
                    let anns = db.annotations(p.id)?;
                    let number = d
                        .page_numbering
                        .as_ref()
                        .and_then(|n| n.label(i as i64, total).map(|l| (l, n.clone())));
                    rows.push((p, anns, number));
                }
            }
        }
        // Sources takes the DB lock itself — fetch bytes only after releasing ours.
        let mut out = Vec::with_capacity(rows.len());
        for (p, anns, number) in rows {
            let (kind, bytes) = self.sources.source(&p.blob)?;
            out.push((p, kind, bytes, anns, number));
        }
        Ok(out)
    }

    /// New document of blank pages (paper size in points) on a desk, e.g. to write on with
    /// annotations. Imported like any PDF (one undo step).
    pub fn create_blank(
        &self,
        name: &str,
        size: (f64, f64),
        count: usize,
        opts: &ImportOptions,
    ) -> Result<Id> {
        let pdf = pdf_engine::blank_pdf(&vec![size; count.clamp(1, 500)])?;
        let mut o = opts.clone();
        o.name = Some(name.to_string());
        o.source.get_or_insert_with(|| "blank".into());
        self.import_bytes(&pdf, &format!("{}.pdf", sanitize_file_name(name)), &o)
    }

    /// Standard PDF of the given desk items (in order).
    pub fn export_pdf_bytes(&self, doc_ids: &[Id], mode: AnnotationMode) -> Result<Vec<u8>> {
        let data = self.export_pages(doc_ids)?;
        if data.is_empty() {
            return Err(FdError::Invalid("nothing to export".into()));
        }
        let blobs = self.blobs.clone();
        let resolver = move |sha: &str| blobs.read(sha).ok();
        let eps: Vec<ExportPage> = data
            .iter()
            .map(|(p, k, b, a, n)| ExportPage {
                page: p,
                kind: *k,
                bytes: b.as_slice(),
                annotations: a,
                number: n.as_ref().map(|(l, n)| (l.clone(), n)),
                stamp_image: &resolver,
            })
            .collect();
        pdf_engine::export_pdf(&eps, mode)
    }

    /// "Editable PDF": a flattened standard PDF that also carries the .fdesk package of the
    /// items, so dragging it back into FastDesk restores pages, annotations and binders.
    pub fn export_pdf_editable_package(&self, doc_ids: &[Id], path: &Path) -> Result<()> {
        let pdf = self.export_pdf_bytes(doc_ids, AnnotationMode::Flatten)?;
        let tmp = self.temp_path("fdesk");
        self.save_package(doc_ids, &tmp)?;
        let pkg = std::fs::read(&tmp);
        let _ = std::fs::remove_file(&tmp);
        let out = pdf_engine::attach_file(&pdf, pdf_engine::EMBEDDED_PACKAGE, &pkg?)?;
        write_atomic(path, &out)
    }

    /// Import side of [`Self::export_pdf_editable_package`]. Returns the restored desk item.
    fn restore_embedded_package(&self, pdf: &[u8], opts: &ImportOptions) -> Result<Option<Id>> {
        let Ok(Some(pkg)) = pdf_engine::attachment(pdf, pdf_engine::EMBEDDED_PACKAGE) else {
            return Ok(None);
        };
        let tmp = self.temp_path("fdesk");
        std::fs::write(&tmp, &pkg)?;
        let restored = self.restore_package(&tmp, opts.folder);
        let _ = std::fs::remove_file(&tmp);
        let ids = match restored {
            Ok(ids) if !ids.is_empty() => ids,
            // Not a valid package after all: import the PDF normally.
            _ => return Ok(None),
        };
        if let Some((x, y)) = opts.pos {
            let moves: Vec<(Id, f64, f64)> = ids
                .iter()
                .enumerate()
                .map(|(i, id)| (*id, x + i as f64 * 34.0, y + i as f64 * 30.0))
                .collect();
            self.db.lock().set_positions(&moves)?;
        }
        Ok(Some(ids[0]))
    }

    pub(crate) fn temp_path(&self, ext: &str) -> PathBuf {
        let dir = self.root.join("tmp");
        let _ = std::fs::create_dir_all(&dir);
        let n = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        dir.join(
            format!("t{n}-{:?}.{ext}", std::thread::current().id()).replace(['(', ')', ' '], ""),
        )
    }

    pub fn export_pdf(&self, doc_ids: &[Id], path: &Path, mode: AnnotationMode) -> Result<()> {
        let bytes = self.export_pdf_bytes(doc_ids, mode)?;
        write_atomic(path, &bytes)
    }

    /// One image per page: `<dir>/<name>_<nnn>.<ext>`. Returns written paths.
    pub fn export_images(
        &self,
        doc_ids: &[Id],
        dir: &Path,
        fmt: ImageFormat,
        dpi: f64,
    ) -> Result<Vec<PathBuf>> {
        std::fs::create_dir_all(dir)?;
        let mut out = vec![];
        for id in doc_ids {
            let name = sanitize_file_name(&self.db.lock().document(*id)?.name);
            let pdf = self.export_pdf_bytes(&[*id], AnnotationMode::Flatten)?;
            for (i, img) in pdf_engine::render_pdf_pages(&pdf, dpi)?.iter().enumerate() {
                let p = dir.join(format!("{name}_{:03}.{}", i + 1, fmt.ext()));
                write_atomic(&p, &pdf_engine::encode_image(img, fmt)?)?;
                out.push(p);
            }
        }
        Ok(out)
    }

    pub fn save_package(&self, doc_ids: &[Id], path: &Path) -> Result<()> {
        let db = self.db.lock();
        package::save(&db, &self.blobs, doc_ids, path)?;
        Ok(())
    }

    pub fn restore_package(&self, path: &Path, folder: Option<Id>) -> Result<Vec<Id>> {
        self.restore_package_with(path, folder, false)
    }

    pub(crate) fn restore_package_with(
        &self,
        path: &Path,
        folder: Option<Id>,
        untracked: bool,
    ) -> Result<Vec<Id>> {
        let ids = {
            let mut db = self.db.lock();
            let folder = match folder {
                Some(f) => f,
                None => db.system_folders()?.workspace,
            };
            if untracked {
                db.untracked(|db| package::restore(db, &self.blobs, path, folder))?
            } else {
                package::restore(&mut db, &self.blobs, path, folder)?
            }
        };
        let pages: Vec<(String, u32)> = {
            let db = self.db.lock();
            let mut v = vec![];
            for id in &ids {
                v.extend(db.pages(*id)?.into_iter().map(|p| (p.blob, p.src_index)));
            }
            v
        };
        self.tiles.prefetch(&pages, self.pyramid);
        Ok(ids)
    }

    /// "Print to FastDesk": render a desk item exactly as displayed (annotations, masks,
    /// rotation, crop, page numbers burned in) into a new standard PDF original and place the
    /// result on the desk next to it as one PDF document (a binder prints all its pages).
    /// The whole operation is one undo step.
    pub fn print_to_desk(&self, id: Id, folder: Option<Id>) -> Result<Id> {
        self.print_to_desk_on(id, folder, None)
    }

    /// FastDesk로 인쇄, optionally onto other paper: `paper` = (short side, long side, name) — every
    /// page scaled to fit it (A4 ↔ A3), the copy named 「name (A3)」.
    pub fn print_to_desk_on(
        &self,
        id: Id,
        folder: Option<Id>,
        paper: Option<(f64, f64, &str)>,
    ) -> Result<Id> {
        let t0 = Instant::now();
        let (mut doc, sys) = {
            let db = self.db.lock();
            (db.document(id)?, db.system_folders()?)
        };
        let mut pdf = self.export_pdf_bytes(&[id], AnnotationMode::Flatten)?;
        if let Some((short, long, name)) = paper {
            pdf = pdf_engine::fit_to_paper(&pdf, short, long)?;
            doc.name = format!("{} ({name})", doc.name);
        }
        let probe = pdf_engine::probe(&pdf, false)?;
        let put = self.blobs.put_bytes(&pdf)?;
        let folder = match folder.or(doc.folder_id) {
            Some(f) if f != sys.trash => f,
            _ => sys.workspace,
        };
        // One standard PDF document on the desk, right next to the original (a binder prints
        // as one PDF of all its pages) — no print binder, no tag.
        let pages: Vec<RestorePage> = (0..probe.pages.len())
            .map(|i| RestorePage {
                blob: put.sha256.clone(),
                src_index: i as u32,
                width: probe.pages[i].0,
                height: probe.pages[i].1,
                ..Default::default()
            })
            .collect();
        let printed = RestoreDoc {
            name: doc.name.clone(),
            pos: Some((doc.x + 40.0, doc.y + 40.0)),
            pages,
            ..Default::default()
        };
        let (ids, page_ids) = {
            let mut db = self.db.lock();
            db.register_blob(
                &put.sha256,
                put.size,
                SourceKind::Pdf,
                &format!("{}.pdf", sanitize_file_name(&doc.name)),
                probe.pages.len() as u32,
            )?;
            db.register_blob_pages(&put.sha256, &probe.pages)?;
            db.restore_documents(folder, &[printed])?
        };
        let keys: Vec<(String, u32)> = (0..probe.pages.len() as u32)
            .map(|i| (put.sha256.clone(), i))
            .collect();
        self.tiles.prefetch(&keys, self.pyramid);
        for (i, pid) in page_ids.iter().enumerate() {
            self.text.submit(TextJob {
                page_id: *pid,
                blob: put.sha256.clone(),
                src_index: i as u32,
                kind: SourceKind::Pdf,
                force_ocr: false,
                ocr: false,
            });
        }
        let new_id = ids[0];
        self.events.emit(Event::DocumentImported {
            doc_id: new_id,
            folder_id: folder,
            name: doc.name,
            source: "print".into(),
            elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
        });
        Ok(new_id)
    }

    /// Remove blobs (and their tiles) no page references any more.
    pub fn collect_garbage(&self) -> Result<usize> {
        let referenced = self.db.lock().referenced_blobs()?;
        self.blobs.gc(&referenced)
    }

    /// Render one page (source orientation, no user rotation/crop) for external OCR engines.
    /// One page exactly as displayed (annotations, masks, rotation, crop, page number).
    pub fn render_page_png_annotated(
        &self,
        page_id: Id,
        dpi: f64,
        path: &Path,
    ) -> Result<(u32, u32)> {
        let page = self.db.lock().page(page_id)?;
        let pdf = self.export_pdf_bytes(&[page.doc_id], AnnotationMode::Flatten)?;
        let img = pdf_engine::render_pdf_page_range(&pdf, dpi, Some(page.ord as usize))?
            .pop()
            .ok_or_else(|| FdError::NotFound(format!("page {page_id}")))?;
        write_atomic(path, &pdf_engine::encode_image(&img, ImageFormat::Png)?)?;
        Ok((img.width(), img.height()))
    }

    /// Pages of one document exactly as displayed, each at its own dpi, as PNG files in `dir`
    /// (for printing). The document is flattened once for all of them.
    pub fn render_pages_png(
        &self,
        doc_id: Id,
        pages: &[(Id, f64)],
        dir: &Path,
    ) -> Result<Vec<(PathBuf, u32, u32)>> {
        std::fs::create_dir_all(dir)?;
        let ords = {
            let db = self.db.lock();
            pages
                .iter()
                .map(|(id, _)| {
                    let p = db.page(*id)?;
                    if p.doc_id != doc_id {
                        return Err(FdError::NotFound(format!("page {id} in document {doc_id}")));
                    }
                    Ok(p.ord as usize)
                })
                .collect::<Result<Vec<_>>>()?
        };
        let pdf = self.export_pdf_bytes(&[doc_id], AnnotationMode::Flatten)?;
        let mut out = vec![];
        for (i, (ord, (_, dpi))) in ords.iter().zip(pages).enumerate() {
            let img = pdf_engine::render_pdf_page_range(&pdf, dpi.clamp(36.0, 600.0), Some(*ord))?
                .pop()
                .ok_or_else(|| FdError::NotFound(format!("page {}", ord + 1)))?;
            let path = dir.join(format!("{:04}.png", i + 1));
            write_atomic(&path, &pdf_engine::encode_image(&img, ImageFormat::Png)?)?;
            out.push((path, img.width(), img.height()));
        }
        Ok(out)
    }

    /// A rectangle of one page exactly as displayed (annotations, rotation, crop, number), as PNG.
    /// `rect` = (x, y, w, h) in displayed page points from the top-left corner.
    pub fn render_region_png(
        &self,
        page_id: Id,
        dpi: f64,
        rect: (f64, f64, f64, f64),
        path: &Path,
    ) -> Result<(u32, u32)> {
        let page = self.db.lock().page(page_id)?;
        let pdf = self.export_pdf_bytes(&[page.doc_id], AnnotationMode::Flatten)?;
        let img = pdf_engine::render_pdf_page_range(&pdf, dpi, Some(page.ord as usize))?
            .pop()
            .ok_or_else(|| FdError::NotFound(format!("page {page_id}")))?;
        let s = dpi / 72.0;
        let (iw, ih) = (img.width() as f64, img.height() as f64);
        let x0 = (rect.0 * s).floor().clamp(0.0, iw - 1.0);
        let y0 = (rect.1 * s).floor().clamp(0.0, ih - 1.0);
        let x1 = ((rect.0 + rect.2) * s).ceil().clamp(x0 + 1.0, iw);
        let y1 = ((rect.1 + rect.3) * s).ceil().clamp(y0 + 1.0, ih);
        let cut = image::imageops::crop_imm(
            &img,
            x0 as u32,
            y0 as u32,
            (x1 - x0) as u32,
            (y1 - y0) as u32,
        )
        .to_image();
        write_atomic(path, &pdf_engine::encode_image(&cut, ImageFormat::Png)?)?;
        Ok((cut.width(), cut.height()))
    }

    pub fn render_page_png(&self, page_id: Id, dpi: f64, path: &Path) -> Result<(u32, u32)> {
        let page = self.db.lock().page(page_id)?;
        let (kind, bytes) = self.sources.source(&page.blob)?;
        let img =
            pdf_engine::render_page_keyed(&page.blob, &bytes, kind, page.src_index, dpi / 72.0)?;
        let png = pdf_engine::encode_image(&img, ImageFormat::Png)?;
        write_atomic(path, &png)?;
        Ok((img.width(), img.height()))
    }

    /// Entries of a link folder (an external directory shown in the tree).
    pub fn list_link_folder(&self, folder: Id) -> Result<Vec<LinkEntry>> {
        let path = self
            .db
            .lock()
            .list_folders()?
            .into_iter()
            .find(|f| f.id == folder)
            .and_then(|f| f.link_path)
            .ok_or_else(|| FdError::Invalid("not a link folder".into()))?;
        list_dir(Path::new(&path))
    }
}

/// Entries of any directory on this PC (folders first, natural order), for the 내 PC tree and
/// link folders. Entries that cannot be read (no permission, gone meanwhile) are skipped.
pub fn list_dir(path: &Path) -> Result<Vec<LinkEntry>> {
    let mut v = vec![];
    for e in std::fs::read_dir(path)? {
        let Ok(e) = e else { continue };
        let Ok(meta) = e.metadata() else { continue };
        let name = e.file_name().to_string_lossy().to_string();
        let ext = Path::new(&name)
            .extension()
            .and_then(|x| x.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        v.push(LinkEntry {
            path: e.path().to_string_lossy().into(),
            name,
            is_dir: meta.is_dir(),
            size: meta.len(),
            modified: meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|d| d.as_millis() as i64)
                .unwrap_or(0),
            supported: SUPPORTED_EXT.contains(&ext.as_str()),
        });
    }
    v.sort_by(|a, b| {
        b.is_dir
            .cmp(&a.is_dir)
            .then(crate::recipe_db::natural_cmp(&a.name, &b.name))
    });
    Ok(v)
}

/// Result of [`Desk::upright_pages`].
#[derive(Debug, Clone, Serialize)]
pub struct UprightResult {
    pub rotated: usize,
    /// Pages without enough text to tell their direction (scans, drawings).
    pub unknown: Vec<Id>,
}

#[derive(Debug, Clone, Serialize)]
pub struct LinkEntry {
    pub path: String,
    pub name: String,
    pub is_dir: bool,
    pub size: u64,
    pub modified: i64,
    pub supported: bool,
}

pub fn sanitize_file_name(s: &str) -> String {
    let t: String = s
        .chars()
        .map(|c| {
            if r#"<>:"/\|?*"#.contains(c) || c.is_control() {
                '_'
            } else {
                c
            }
        })
        .collect();
    let t = t.trim().trim_end_matches('.').to_string();
    if t.is_empty() {
        "document".into()
    } else {
        t
    }
}

pub(crate) fn write_atomic(path: &Path, bytes: &[u8]) -> Result<()> {
    if let Some(p) = path.parent() {
        if !p.as_os_str().is_empty() {
            std::fs::create_dir_all(p)?;
        }
    }
    let tmp = path.with_extension("fdtmp");
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, path)?;
    Ok(())
}
