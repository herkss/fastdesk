//! PDFium wrapper: probing, page rendering, and standard-PDF export with annotations
//! flattened into page content or kept as editable PDF annotations.
//!
//! PDFium is not thread-safe, so every call goes through one global lock. Rendering work is
//! still off the UI thread because callers are tile/OCR/export workers.

use crate::error::{FdError, Result};
use crate::model::*;
use image::{DynamicImage, RgbaImage};
use parking_lot::Mutex;
use pdfium_render::prelude::*;
use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};

static PDFIUM: OnceLock<Option<Pdfium>> = OnceLock::new();
/// Guards every PDFium call and holds recently opened source documents.
static PDF_LOCK: Mutex<DocCache> = Mutex::new(DocCache { docs: Vec::new() });

const DOC_CACHE_SIZE: usize = 8;
/// Renders above this many pixels are split into bands.
const BAND_PIXELS: i64 = 2_000_000;

/// Zero-copy byte source so cached documents share the blob bytes.
struct ArcBytes(Arc<Vec<u8>>);
impl AsRef<[u8]> for ArcBytes {
    fn as_ref(&self) -> &[u8] {
        self.0.as_slice()
    }
}

struct DocCache {
    /// Most recently used last.
    docs: Vec<(String, PdfDocument<'static>)>,
}

impl DocCache {
    fn get(&mut self, key: &str, bytes: &Arc<Vec<u8>>) -> Result<&PdfDocument<'static>> {
        if let Some(i) = self.docs.iter().position(|(k, _)| k == key) {
            let e = self.docs.remove(i);
            self.docs.push(e);
        } else {
            let doc = pdfium()?.load_pdf_from_reader(Cursor::new(ArcBytes(bytes.clone())), None)?;
            if self.docs.len() >= DOC_CACHE_SIZE {
                self.docs.remove(0);
            }
            self.docs.push((key.to_string(), doc));
        }
        Ok(&self.docs.last().unwrap().1)
    }
}
static EXTRA_DIRS: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());
static FONT_PATH: Mutex<Option<PathBuf>> = Mutex::new(None);

/// Points per inch.
pub const PT_PER_IN: f64 = 72.0;

/// Add a directory to search for the PDFium shared library (call before first use).
pub fn add_library_dir(dir: impl Into<PathBuf>) {
    EXTRA_DIRS.lock().push(dir.into());
}

/// Override the TrueType font used for text in exports (must cover CJK for Korean/Japanese).
pub fn set_font_path(p: Option<PathBuf>) {
    *FONT_PATH.lock() = p;
}

fn pdfium() -> Result<&'static Pdfium> {
    PDFIUM
        .get_or_init(|| {
            let mut dirs: Vec<PathBuf> = vec![];
            if let Ok(d) = std::env::var("FASTDESK_PDFIUM_DIR") {
                dirs.push(d.into());
            }
            dirs.extend(EXTRA_DIRS.lock().iter().cloned());
            if let Ok(exe) = std::env::current_exe() {
                if let Some(d) = exe.parent() {
                    dirs.push(d.to_path_buf());
                    dirs.push(d.join("pdfium"));
                }
            }
            dirs.push(PathBuf::from("."));
            for d in dirs {
                for cand in [d.clone(), d.join("lib"), d.join("bin")] {
                    let path = Pdfium::pdfium_platform_library_name_at_path(&cand);
                    if path.is_file() {
                        if let Ok(b) = Pdfium::bind_to_library(&path) {
                            return Some(Pdfium::new(b));
                        }
                    }
                }
            }
            Pdfium::bind_to_system_library().ok().map(Pdfium::new)
        })
        .as_ref()
        .ok_or_else(|| {
            FdError::Unsupported("PDFium library not found (set FASTDESK_PDFIUM_DIR)".into())
        })
}

/// True when a PDFium library could be loaded.
pub fn available() -> bool {
    pdfium().is_ok()
}

pub fn is_pdf(bytes: &[u8]) -> bool {
    bytes.len() > 5
        && bytes[..1024.min(bytes.len())]
            .windows(5)
            .any(|w| w == b"%PDF-")
}

#[derive(Debug, Clone)]
pub struct ProbeResult {
    pub kind: SourceKind,
    /// Source display size per page (points).
    pub pages: Vec<(f64, f64)>,
    /// Embedded text per page (PDF text layer), empty for images.
    pub text: Vec<String>,
}

/// Inspect a file's bytes: kind, page sizes, and (for PDFs) the text layer.
pub fn probe(bytes: &[u8], extract_text: bool) -> Result<ProbeResult> {
    if is_pdf(bytes) {
        let _g = PDF_LOCK.lock();
        let doc = pdfium()?.load_pdf_from_byte_slice(bytes, None)?;
        let mut pages = vec![];
        let mut text = vec![];
        for page in doc.pages().iter() {
            pages.push((page.width().value as f64, page.height().value as f64));
            if extract_text {
                text.push(page.text().map(|t| t.all()).unwrap_or_default());
            }
        }
        if pages.is_empty() {
            return Err(FdError::Invalid("PDF has no pages".into()));
        }
        Ok(ProbeResult {
            kind: SourceKind::Pdf,
            pages,
            text,
        })
    } else {
        let pages = image_page_dims(bytes)?
            .into_iter()
            .map(|(w, h)| image_points(w, h))
            .collect();
        Ok(ProbeResult {
            kind: SourceKind::Image,
            pages,
            text: vec![],
        })
    }
}

/// Pixel → point size heuristic for images without reliable DPI: large scans are mapped so
/// their long side is A4 (11.69in); small images keep 72 dpi (1px = 1pt).
pub fn image_points(w: u32, h: u32) -> (f64, f64) {
    let long = w.max(h) as f64;
    let dpi = if long > 1190.0 { long / 11.69 } else { 72.0 };
    (w as f64 * PT_PER_IN / dpi, h as f64 * PT_PER_IN / dpi)
}

fn is_tiff(bytes: &[u8]) -> bool {
    bytes.starts_with(b"II*\0") || bytes.starts_with(b"MM\0*")
}

/// Pixel dimensions of every page of an image file (multi-page TIFF supported).
pub fn image_page_dims(bytes: &[u8]) -> Result<Vec<(u32, u32)>> {
    if is_tiff(bytes) {
        let mut dec = tiff::decoder::Decoder::new(Cursor::new(bytes))
            .map_err(|e| FdError::Invalid(format!("tiff: {e}")))?;
        let mut v = vec![];
        loop {
            v.push(
                dec.dimensions()
                    .map_err(|e| FdError::Invalid(format!("tiff: {e}")))?,
            );
            if !dec.more_images() {
                break;
            }
            dec.next_image()
                .map_err(|e| FdError::Invalid(format!("tiff: {e}")))?;
        }
        return Ok(v);
    }
    let r = image::ImageReader::new(Cursor::new(bytes)).with_guessed_format()?;
    Ok(vec![r.into_dimensions()?])
}

/// Decode one page of an image file.
pub fn decode_image_page(bytes: &[u8], index: u32) -> Result<DynamicImage> {
    if is_tiff(bytes) && index > 0 {
        return decode_tiff_page(bytes, index);
    }
    Ok(image::load_from_memory(bytes)?)
}

fn decode_tiff_page(bytes: &[u8], index: u32) -> Result<DynamicImage> {
    use tiff::decoder::{Decoder, DecodingResult};
    use tiff::ColorType;
    let terr = |e: tiff::TiffError| FdError::Invalid(format!("tiff: {e}"));
    let mut dec = Decoder::new(Cursor::new(bytes)).map_err(terr)?;
    dec.seek_to_image(index as usize).map_err(terr)?;
    let (w, h) = dec.dimensions().map_err(terr)?;
    let ct = dec.colortype().map_err(terr)?;
    let data = match dec.read_image().map_err(terr)? {
        DecodingResult::U8(v) => v,
        DecodingResult::U16(v) => v.into_iter().map(|x| (x >> 8) as u8).collect(),
        _ => return Err(FdError::Unsupported("tiff sample format".into())),
    };
    let bad = || FdError::Invalid("tiff buffer size".into());
    Ok(match ct {
        ColorType::Gray(1) => {
            // Bilevel scans: 1 bit per pixel, rows padded to bytes, 0 = black (BlackIsZero).
            let stride = (w as usize).div_ceil(8);
            let mut g = image::GrayImage::new(w, h);
            for y in 0..h as usize {
                for x in 0..w as usize {
                    let bit = data
                        .get(y * stride + x / 8)
                        .map(|b| (b >> (7 - (x % 8))) & 1)
                        .unwrap_or(1);
                    g.put_pixel(
                        x as u32,
                        y as u32,
                        image::Luma([if bit == 1 { 255 } else { 0 }]),
                    );
                }
            }
            DynamicImage::ImageLuma8(g)
        }
        ColorType::Gray(_) => {
            DynamicImage::ImageLuma8(image::GrayImage::from_raw(w, h, data).ok_or_else(bad)?)
        }
        ColorType::RGB(_) => {
            DynamicImage::ImageRgb8(image::RgbImage::from_raw(w, h, data).ok_or_else(bad)?)
        }
        ColorType::RGBA(_) => {
            DynamicImage::ImageRgba8(RgbaImage::from_raw(w, h, data).ok_or_else(bad)?)
        }
        other => return Err(FdError::Unsupported(format!("tiff color type {other:?}"))),
    })
}

/// Render one source page at `scale` pixels per point (source display orientation,
/// no user rotation/crop — the UI applies those as a transform).
pub fn render_page(
    bytes: &[u8],
    kind: SourceKind,
    src_index: u32,
    scale: f64,
) -> Result<RgbaImage> {
    match kind {
        SourceKind::Pdf => {
            let _g = PDF_LOCK.lock();
            let doc = pdfium()?.load_pdf_from_byte_slice(bytes, None)?;
            let page = doc.pages().get(src_index as PdfPageIndex)?;
            let w = ((page.width().value as f64) * scale).round().max(1.0) as i32;
            let h = ((page.height().value as f64) * scale).round().max(1.0) as i32;
            let cfg = PdfRenderConfig::new()
                .set_target_width(w)
                .set_maximum_height(h)
                .render_form_data(true)
                .render_annotations(true);
            let bitmap = page.render_with_config(&cfg)?;
            let img = bitmap.as_image()?.to_rgba8();
            Ok(img)
        }
        SourceKind::Image => {
            let img = decode_image_page(bytes, src_index)?;
            let (wp, hp) = image_points(img.width(), img.height());
            let w = (wp * scale).round().max(1.0) as u32;
            let h = (hp * scale).round().max(1.0) as u32;
            if w == img.width() && h == img.height() {
                return Ok(img.to_rgba8());
            }
            let filter = if w * 4 < img.width() {
                image::imageops::FilterType::Triangle
            } else {
                image::imageops::FilterType::CatmullRom
            };
            Ok(img.resize_exact(w, h, filter).to_rgba8())
        }
    }
}

/// Like [`render_page`] but keeps the parsed PDF open across calls (keyed by blob hash).
pub fn render_page_keyed(
    key: &str,
    bytes: &Arc<Vec<u8>>,
    kind: SourceKind,
    src_index: u32,
    scale: f64,
) -> Result<RgbaImage> {
    if kind == SourceKind::Image {
        return render_page(bytes, kind, src_index, scale);
    }
    let (w, h) = {
        let mut cache = PDF_LOCK.lock();
        let doc = cache.get(key, bytes)?;
        let page = doc.pages().get(src_index as PdfPageIndex)?;
        (
            ((page.width().value as f64) * scale).round().max(1.0) as i32,
            ((page.height().value as f64) * scale).round().max(1.0) as i32,
        )
    };
    if (w as i64) * (h as i64) <= BAND_PIXELS {
        let mut cache = PDF_LOCK.lock();
        let doc = cache.get(key, bytes)?;
        let page = doc.pages().get(src_index as PdfPageIndex)?;
        let cfg = PdfRenderConfig::new()
            .set_target_width(w)
            .set_maximum_height(h)
            .render_form_data(true)
            .render_annotations(true);
        let bitmap = page.render_with_config(&cfg)?;
        let img = bitmap.as_image()?.to_rgba8();
        return Ok(img);
    }
    // Large raster: render horizontal bands and hand the PDFium lock to waiters between
    // bands, so a fresh thumbnail (e.g. a new print job) never waits for a whole page.
    let band = ((BAND_PIXELS / w as i64).max(64)) as i32;
    let mut out = RgbaImage::new(w as u32, h as u32);
    let mut y0 = 0;
    while y0 < h {
        let bh = band.min(h - y0);
        let mut cache = PDF_LOCK.lock();
        let doc = cache.get(key, bytes)?;
        let page = doc.pages().get(src_index as PdfPageIndex)?;
        // The matrix maps display points (y down, /Rotate applied) to device pixels:
        // scale, then shift the page up by y0; the band-sized bitmap + clip keep rows y0..y0+bh.
        let sx = w as f32 / page.width().value;
        let sy = h as f32 / page.height().value;
        let cfg = PdfRenderConfig::new()
            .set_fixed_size(w, h)
            .clip(0, 0, w, bh)
            .render_form_data(false)
            .render_annotations(true)
            .reset_matrix(PdfMatrix::new(sx, 0.0, 0.0, sy, 0.0, -(y0 as f32)))?;
        let mut bitmap = PdfBitmap::empty(w, bh, PdfBitmapFormat::BGRA)?;
        page.render_into_bitmap_with_config(&mut bitmap, &cfg)?;
        let strip = bitmap.as_image()?.to_rgba8();
        drop(page);
        parking_lot::MutexGuard::unlock_fair(cache);
        image::imageops::replace(&mut out, &strip, 0, y0 as i64);
        y0 += bh;
    }
    Ok(out)
}

/// Extract the text layer of PDF pages (used for search before/without OCR).
pub fn extract_text(bytes: &[u8], src_index: u32) -> Result<String> {
    let _g = PDF_LOCK.lock();
    let doc = pdfium()?.load_pdf_from_byte_slice(bytes, None)?;
    let page = doc.pages().get(src_index as PdfPageIndex)?;
    Ok(page.text().map(|t| t.all()).unwrap_or_default())
}

/// Which way the text of a page runs, from its text layer: the clockwise turn (0/90/180/270) that
/// makes it read upright as displayed (the page's own /Rotate included). None when the page has
/// too little text, or no clear majority direction, to tell.
pub fn upright_turn(bytes: &[u8], src_index: u32) -> Result<Option<i32>> {
    let _g = PDF_LOCK.lock();
    let doc = pdfium()?.load_pdf_from_byte_slice(bytes, None)?;
    let page = doc.pages().get(src_index as PdfPageIndex)?;
    let rot = page.rotation().map(rotation_deg).unwrap_or(0);
    let Ok(text) = page.text() else {
        return Ok(None);
    };
    let mut votes = [0usize; 4];
    for ch in text.chars().iter() {
        // glyphs without a Unicode mapping (common in Japanese CID fonts) still show the direction
        if ch
            .unicode_char()
            .is_some_and(|c| c.is_whitespace() || c.is_control())
        {
            continue;
        }
        let Ok(a) = ch.angle_degrees() else { continue };
        votes[((a as f64 / 90.0).round() as i64).rem_euclid(4) as usize] += 1;
    }
    let total: usize = votes.iter().sum();
    let (best, n) = votes
        .iter()
        .enumerate()
        .max_by_key(|(_, n)| **n)
        .map(|(i, n)| (i as i32, *n))
        .unwrap_or((0, 0));
    if total < 8 || n * 10 < total * 6 {
        return Ok(None);
    }
    // PDFium's glyph angle is clockwise as seen on screen: text at angle a on a page shown turned
    // r clockwise appears turned a + r; turning it a further −(a + r) makes it upright
    Ok(Some((-(best * 90) - rot).rem_euclid(360)))
}

/// Every page of `pdf` scaled onto paper of `short` × `long` points (A4 → A3 and back), keeping
/// each page's orientation (a landscape page goes onto landscape paper), centred, proportions kept.
/// Each page's content is copied as one form object onto a new sheet and only that object is scaled
/// and turned (an earlier version transformed the page in place, which closed the app on Windows).
pub fn fit_to_paper(pdf: &[u8], short: f64, long: f64) -> Result<Vec<u8>> {
    let _g = PDF_LOCK.lock();
    let pdfium = pdfium()?;
    let src = pdfium.load_pdf_from_byte_slice(pdf, None)?;
    // the source pages live as long as the new document (its form objects borrow them)
    let pages: Vec<PdfPage> = src.pages().iter().collect();
    let mut out = pdfium.create_new_pdf()?;
    for page in &pages {
        let rot = page.rotation().map(rotation_deg).unwrap_or(0);
        let bb = page
            .boundaries()
            .crop()
            .or_else(|_| page.boundaries().media())?
            .bounds;
        let (l, b) = (bb.left().value as f64, bb.bottom().value as f64);
        let (r, t) = (bb.right().value as f64, bb.top().value as f64);
        let (bw, bh) = (r - l, t - b);
        let turned = rot % 180 != 0;
        let (dw, dh) = if turned { (bh, bw) } else { (bw, bh) };
        let (pw, ph) = if dw > dh {
            (long, short)
        } else {
            (short, long)
        };
        let s = (pw / dw).min(ph / dh);
        let (ox, oy) = ((pw - dw * s) / 2.0, (ph - dh * s) / 2.0);
        // the copied page already shows its /Rotate turn (PDFium bakes it into the form object):
        // only scale it and centre it on the sheet
        let (a, bm, c, d, e, f) = (s, 0.0, 0.0, s, -s * l + ox, -s * b + oy);
        let mut obj = page.objects().copy_into_x_object_form_object(&mut out)?;
        obj.transform(a as f32, bm as f32, c as f32, d as f32, e as f32, f as f32)?;
        let idx = out.pages().len();
        let mut sheet = out
            .pages_mut()
            .create_page_at_index(PdfPagePaperSize::Custom(pts(pw), pts(ph)), idx)?;
        sheet.objects_mut().add_object(obj)?;
        sheet.regenerate_content()?;
    }
    Ok(out.save_to_bytes()?)
}

// --------------------------------------------------------------------------- export

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum AnnotationMode {
    /// Burn annotations into page content (what you see is what everyone gets).
    Flatten,
    /// Keep them as standard PDF annotations editable in Acrobat (masks are always flattened).
    Editable,
}

pub struct ExportPage<'a> {
    pub page: &'a Page,
    pub kind: SourceKind,
    pub bytes: &'a [u8],
    pub annotations: &'a [Annotation],
    /// Page number label (already formatted) and its settings.
    pub number: Option<(String, &'a PageNumbering)>,
    /// Resolver for image-stamp blobs.
    pub stamp_image: &'a dyn Fn(&str) -> Option<Vec<u8>>,
}

/// Affine map from a top-left/y-down display space to PDF user space.
#[derive(Debug, Clone, Copy)]
struct Affine {
    a: f64,
    b: f64,
    c: f64,
    d: f64,
    e: f64,
    f: f64,
}

impl Affine {
    /// `bx` = (left, bottom, right, top) in user space, `rot` = clockwise display rotation.
    fn display_to_user(bx: (f64, f64, f64, f64), rot: i32) -> Self {
        let (l, b, r, t) = bx;
        match rot.rem_euclid(360) {
            90 => Affine {
                a: 0.0,
                b: 1.0,
                c: 1.0,
                d: 0.0,
                e: l,
                f: b,
            },
            180 => Affine {
                a: -1.0,
                b: 0.0,
                c: 0.0,
                d: 1.0,
                e: r,
                f: b,
            },
            270 => Affine {
                a: 0.0,
                b: -1.0,
                c: -1.0,
                d: 0.0,
                e: r,
                f: t,
            },
            _ => Affine {
                a: 1.0,
                b: 0.0,
                c: 0.0,
                d: -1.0,
                e: l,
                f: t,
            },
        }
    }
    fn map(&self, x: f64, y: f64) -> (f64, f64) {
        (
            self.a * x + self.c * y + self.e,
            self.b * x + self.d * y + self.f,
        )
    }
    /// This mapping applied after turning display space `deg` degrees clockwise about (cx, cy)
    /// (a turned stamp).
    fn rotated_about(&self, cx: f64, cy: f64, deg: f64) -> Self {
        let (s, c) = deg.to_radians().sin_cos();
        // display y points down, so the usual rotation matrix turns clockwise as seen
        let (tx, ty) = (cx - (c * cx - s * cy), cy - (s * cx + c * cy));
        Affine {
            a: self.a * c + self.c * s,
            b: self.b * c + self.d * s,
            c: -self.a * s + self.c * c,
            d: -self.b * s + self.d * c,
            e: self.a * tx + self.c * ty + self.e,
            f: self.b * tx + self.d * ty + self.f,
        }
    }
    /// Matrix for an object whose local space is y-up, placed with local origin at display (x, y)
    /// and local axes scaled by (sx, sy).
    fn local_matrix(&self, x: f64, y: f64, sx: f64, sy: f64) -> [f32; 6] {
        // display = (x + sx*lx, y - sy*ly) → user = A·(sx*lx, -sy*ly) + map(x, y)
        let (e, f) = self.map(x, y);
        [
            (self.a * sx) as f32,
            (self.b * sx) as f32,
            (-self.c * sy) as f32,
            (-self.d * sy) as f32,
            e as f32,
            f as f32,
        ]
    }
    fn map_rect(&self, r: &Rect) -> PdfRect {
        let (x0, y0) = self.map(r.x, r.y);
        let (x1, y1) = self.map(r.x + r.w, r.y + r.h);
        PdfRect::new_from_values(
            y0.min(y1) as f32,
            x0.min(x1) as f32,
            y0.max(y1) as f32,
            x0.max(x1) as f32,
        )
    }
}

/// Backend-neutral drawing primitive in display space.
enum Prim {
    Path {
        subpaths: Vec<Sub>,
        stroke: Option<(String, f64)>,
        fill: Option<String>,
        multiply: bool,
        round: bool,
    },
    Text {
        x: f64,
        baseline: f64,
        text: String,
        size: f64,
        color: String,
        /// Font family chosen for the text (installed on this PC); None = the standard fonts.
        font: Option<String>,
    },
    Image {
        rect: Rect,
        image: DynamicImage,
    },
}

#[derive(Clone)]
struct Sub {
    start: (f64, f64),
    segs: Vec<Seg>,
    close: bool,
}

#[derive(Clone, Copy)]
enum Seg {
    Line(f64, f64),
    Bezier(f64, f64, f64, f64, f64, f64),
}

fn rect_sub(r: &Rect) -> Sub {
    Sub {
        start: (r.x, r.y),
        segs: vec![
            Seg::Line(r.x + r.w, r.y),
            Seg::Line(r.x + r.w, r.y + r.h),
            Seg::Line(r.x, r.y + r.h),
        ],
        close: true,
    }
}

fn ellipse_sub(r: &Rect) -> Sub {
    const K: f64 = 0.552_284_75;
    let (cx, cy, rx, ry) = (r.x + r.w / 2.0, r.y + r.h / 2.0, r.w / 2.0, r.h / 2.0);
    let (ox, oy) = (rx * K, ry * K);
    Sub {
        start: (cx + rx, cy),
        segs: vec![
            Seg::Bezier(cx + rx, cy + oy, cx + ox, cy + ry, cx, cy + ry),
            Seg::Bezier(cx - ox, cy + ry, cx - rx, cy + oy, cx - rx, cy),
            Seg::Bezier(cx - rx, cy - oy, cx - ox, cy - ry, cx, cy - ry),
            Seg::Bezier(cx + ox, cy - ry, cx + rx, cy - oy, cx + rx, cy),
        ],
        close: true,
    }
}

/// Rectangle with rounded corners (radius clamped to half the shorter side).
fn rounded_rect_sub(r: &Rect, radius: f64) -> Sub {
    let k = radius.min(r.w / 2.0).min(r.h / 2.0).max(0.0);
    if k <= 0.0 {
        return rect_sub(r);
    }
    let c = k * (1.0 - 0.552_284_75);
    let (x0, y0, x1, y1) = (r.x, r.y, r.x + r.w, r.y + r.h);
    Sub {
        start: (x0 + k, y0),
        segs: vec![
            Seg::Line(x1 - k, y0),
            Seg::Bezier(x1 - c, y0, x1, y0 + c, x1, y0 + k),
            Seg::Line(x1, y1 - k),
            Seg::Bezier(x1, y1 - c, x1 - c, y1, x1 - k, y1),
            Seg::Line(x0 + k, y1),
            Seg::Bezier(x0 + c, y1, x0, y1 - c, x0, y1 - k),
            Seg::Line(x0, y0 + k),
            Seg::Bezier(x0, y0 + c, x0 + c, y0, x0 + k, y0),
        ],
        close: true,
    }
}

/// Post-it outline for a shape name: square (default), rounded, folded (dog-ear corner).
fn sticky_sub(r: &Rect, shape: Option<&str>) -> Sub {
    match shape {
        Some("rounded") => rounded_rect_sub(r, r.w.min(r.h) * 0.12),
        Some("folded") => {
            let f = (r.w.min(r.h) * 0.2).min(18.0);
            Sub {
                start: (r.x, r.y),
                segs: vec![
                    Seg::Line(r.x + r.w, r.y),
                    Seg::Line(r.x + r.w, r.y + r.h - f),
                    Seg::Line(r.x + r.w - f, r.y + r.h),
                    Seg::Line(r.x, r.y + r.h),
                ],
                close: true,
            }
        }
        _ => rect_sub(r),
    }
}

/// Dash pattern (on, off) in multiples of the line width: "dash" or "dot".
fn dash_pattern(dash: Option<&str>, width: f64) -> Option<(f64, f64)> {
    let w = width.max(0.5);
    match dash {
        Some("dash") => Some((w * 4.0, w * 2.5)),
        Some("dot") => Some((w * 0.01, w * 2.0)),
        _ => None,
    }
}

/// Polyline approximation of a subpath (beziers sampled).
fn flatten_sub(sub: &Sub) -> Vec<(f64, f64)> {
    let mut pts = vec![sub.start];
    let mut cur = sub.start;
    for seg in &sub.segs {
        match *seg {
            Seg::Line(x, y) => {
                pts.push((x, y));
                cur = (x, y);
            }
            Seg::Bezier(x1, y1, x2, y2, x, y) => {
                for i in 1..=16 {
                    let t = i as f64 / 16.0;
                    let u = 1.0 - t;
                    let (a, b, c, d) = (u * u * u, 3.0 * u * u * t, 3.0 * u * t * t, t * t * t);
                    pts.push((
                        a * cur.0 + b * x1 + c * x2 + d * x,
                        a * cur.1 + b * y1 + c * y2 + d * y,
                    ));
                }
                cur = (x, y);
            }
        }
    }
    if sub.close {
        pts.push(sub.start);
    }
    pts
}

/// Split subpaths into dash pieces (PDF path objects are stroked solid).
fn dashed(subs: Vec<Sub>, on: f64, off: f64) -> Vec<Sub> {
    let mut out = vec![];
    for sub in &subs {
        let pts = flatten_sub(sub);
        let (mut drawing, mut left) = (true, on);
        let mut piece: Vec<(f64, f64)> = vec![pts[0]];
        for w in pts.windows(2) {
            let (mut a, b) = (w[0], w[1]);
            let mut len = ((b.0 - a.0).powi(2) + (b.1 - a.1).powi(2)).sqrt();
            while len > 1e-9 {
                let step = left.min(len);
                let t = step / len;
                let p = (a.0 + (b.0 - a.0) * t, a.1 + (b.1 - a.1) * t);
                if drawing {
                    piece.push(p);
                }
                left -= step;
                len -= step;
                a = p;
                if left <= 1e-9 {
                    if drawing && piece.len() > 1 {
                        out.push(Sub {
                            start: piece[0],
                            segs: piece[1..].iter().map(|q| Seg::Line(q.0, q.1)).collect(),
                            close: false,
                        });
                    }
                    drawing = !drawing;
                    left = if drawing { on } else { off };
                    piece = vec![a];
                }
            }
        }
        if drawing && piece.len() > 1 {
            out.push(Sub {
                start: piece[0],
                segs: piece[1..].iter().map(|q| Seg::Line(q.0, q.1)).collect(),
                close: false,
            });
        }
    }
    out
}

fn visible(color: &str) -> bool {
    parse_color(color).3 > 0
}

/// Filled + stroked outline, honouring a dash style and invisible (alpha 0) colours.
fn shape_prims(
    p: &mut Vec<Prim>,
    sub: Sub,
    stroke: &str,
    width: f64,
    fill: Option<&String>,
    dash: Option<&str>,
    round: bool,
) {
    let fill = fill.filter(|f| visible(f)).cloned();
    let stroke_on = visible(stroke) && width > 0.0;
    match dash_pattern(dash, width).filter(|_| stroke_on) {
        Some((on, off)) => {
            if let Some(f) = fill {
                p.push(Prim::Path {
                    subpaths: vec![Sub {
                        start: sub.start,
                        segs: sub.segs.clone(),
                        close: sub.close,
                    }],
                    stroke: None,
                    fill: Some(f),
                    multiply: false,
                    round: false,
                });
            }
            p.push(Prim::Path {
                subpaths: dashed(vec![sub], on, off),
                stroke: Some((stroke.to_string(), width)),
                fill: None,
                multiply: false,
                round: true,
            });
        }
        None => {
            if fill.is_none() && !stroke_on {
                return;
            }
            p.push(Prim::Path {
                subpaths: vec![sub],
                stroke: stroke_on.then(|| (stroke.to_string(), width)),
                fill,
                multiply: false,
                round,
            });
        }
    }
}

fn arrow_head(tip: (f64, f64), from: (f64, f64), width: f64) -> Sub {
    let (dx, dy) = (tip.0 - from.0, tip.1 - from.1);
    let len = (dx * dx + dy * dy).sqrt().max(1e-6);
    let (ux, uy) = (dx / len, dy / len);
    let l = (width * 4.0).max(8.0);
    let hw = l * 0.45;
    let base = (tip.0 - ux * l, tip.1 - uy * l);
    Sub {
        start: tip,
        segs: vec![
            Seg::Line(base.0 - uy * hw, base.1 + ux * hw),
            Seg::Line(base.0 + uy * hw, base.1 - ux * hw),
        ],
        close: true,
    }
}

/// Rough glyph advance for wrapping (CJK full-width, Latin ~0.55em).
pub fn estimate_width(s: &str, size: f64) -> f64 {
    // Helvetica-like averages: capitals are wider than lower case.
    s.chars()
        .map(|c| {
            size * if (c as u32) >= 0x1100 && !c.is_whitespace() {
                1.0
            } else if c == ' ' {
                0.278
            } else if c.is_ascii_uppercase() || c == 'm' || c == 'w' {
                0.72
            } else if c.is_ascii_digit() {
                0.556
            } else if "iljtf.,:;'!|".contains(c) {
                0.3
            } else {
                0.53
            }
        })
        .sum()
}

/// Greedy line wrapping by estimated width; honours explicit newlines.
pub fn wrap_text(text: &str, size: f64, max_w: f64) -> Vec<String> {
    let mut lines = vec![];
    for para in text.split('\n') {
        let mut cur = String::new();
        for ch in para.chars() {
            cur.push(ch);
            if estimate_width(&cur, size) > max_w && cur.chars().count() > 1 {
                let last = cur.pop().unwrap();
                // break at last space when possible
                if let Some(sp) = cur.rfind(' ') {
                    let rest = cur[sp + 1..].to_string();
                    cur.truncate(sp);
                    lines.push(std::mem::take(&mut cur));
                    cur = rest;
                } else {
                    lines.push(std::mem::take(&mut cur));
                }
                cur.push(last);
            }
        }
        lines.push(cur);
    }
    lines
}

fn text_block(
    prims: &mut Vec<Prim>,
    r: &Rect,
    text: &str,
    size: f64,
    color: &str,
    pad: f64,
    font: Option<&str>,
) {
    let lh = size * 1.25;
    for (i, line) in wrap_text(text, size, (r.w - 2.0 * pad).max(size))
        .into_iter()
        .enumerate()
    {
        let baseline = r.y + pad + size * 0.88 + i as f64 * lh;
        if baseline > r.y + r.h + size * 0.2 {
            break;
        }
        if !line.trim().is_empty() {
            prims.push(Prim::Text {
                x: r.x + pad,
                baseline,
                text: line,
                size,
                color: color.into(),
                font: font.map(str::to_string),
            });
        }
    }
}

pub fn stamp_label(style: StampStyle, text: &str) -> String {
    if !text.is_empty() {
        return text.to_string();
    }
    match style {
        StampStyle::Approved => "APPROVED",
        StampStyle::Rejected => "REJECTED",
        StampStyle::Received => "RECEIVED",
        StampStyle::Confidential => "CONFIDENTIAL",
        StampStyle::Date | StampStyle::Custom | StampStyle::Image => "",
    }
    .to_string()
}

fn annotation_prims(
    a: &AnnotationKind,
    stamp_image: &dyn Fn(&str) -> Option<Vec<u8>>,
) -> Vec<Prim> {
    let mut p = vec![];
    match a {
        AnnotationKind::Sticky {
            x,
            y,
            w,
            h,
            color,
            text,
            collapsed,
            shape,
            text_color,
            size,
            border,
            ..
        } => {
            let r = if *collapsed {
                Rect {
                    x: *x,
                    y: *y,
                    w: 18.0,
                    h: 18.0,
                }
            } else {
                Rect {
                    x: *x,
                    y: *y,
                    w: *w,
                    h: *h,
                }
            };
            let outline = if *collapsed {
                rect_sub(&r)
            } else {
                sticky_sub(&r, shape.as_deref())
            };
            let border = border.clone().unwrap_or_else(|| "#9e9d24ff".into());
            shape_prims(&mut p, outline, &border, 0.5, Some(color), None, false);
            if !*collapsed {
                let tc = text_color.clone().unwrap_or_else(|| "#212121ff".into());
                text_block(&mut p, &r, text, size.unwrap_or(9.0), &tc, 4.0, None);
            }
        }
        AnnotationKind::Highlight {
            points,
            color,
            width,
        } => {
            if let Some(first) = points.first() {
                let segs = points[1..].iter().map(|q| Seg::Line(q[0], q[1])).collect();
                p.push(Prim::Path {
                    subpaths: vec![Sub {
                        start: (first[0], first[1]),
                        segs,
                        close: false,
                    }],
                    stroke: Some((color.clone(), *width)),
                    fill: None,
                    multiply: true,
                    round: true,
                });
            }
        }
        AnnotationKind::Text {
            x,
            y,
            w,
            h,
            text,
            size,
            color,
            background,
            border,
            font,
            ..
        } => {
            let r = Rect {
                x: *x,
                y: *y,
                w: *w,
                h: *h,
            };
            if background.is_some() || border.is_some() {
                let b = border.clone().unwrap_or_else(|| "#00000000".into());
                shape_prims(
                    &mut p,
                    rect_sub(&r),
                    &b,
                    0.8,
                    background.as_ref(),
                    None,
                    false,
                );
            }
            text_block(&mut p, &r, text, *size, color, 2.0, font.as_deref());
        }
        AnnotationKind::Rect {
            x,
            y,
            w,
            h,
            stroke,
            width,
            fill,
            radius,
            dash,
        } => {
            let r = Rect {
                x: *x,
                y: *y,
                w: *w,
                h: *h,
            };
            shape_prims(
                &mut p,
                rounded_rect_sub(&r, radius.unwrap_or(0.0)),
                stroke,
                *width,
                fill.as_ref(),
                dash.as_deref(),
                false,
            );
        }
        AnnotationKind::Ellipse {
            x,
            y,
            w,
            h,
            stroke,
            width,
            fill,
            dash,
        } => {
            let r = Rect {
                x: *x,
                y: *y,
                w: *w,
                h: *h,
            };
            shape_prims(
                &mut p,
                ellipse_sub(&r),
                stroke,
                *width,
                fill.as_ref(),
                dash.as_deref(),
                false,
            );
        }
        AnnotationKind::Line {
            x1,
            y1,
            x2,
            y2,
            stroke,
            width,
            arrow_start,
            arrow_end,
            dash,
        } => {
            let line = Sub {
                start: (*x1, *y1),
                segs: vec![Seg::Line(*x2, *y2)],
                close: false,
            };
            shape_prims(&mut p, line, stroke, *width, None, dash.as_deref(), true);
            let mut heads = vec![];
            if *arrow_end {
                heads.push(arrow_head((*x2, *y2), (*x1, *y1), *width));
            }
            if *arrow_start {
                heads.push(arrow_head((*x1, *y1), (*x2, *y2), *width));
            }
            if !heads.is_empty() {
                p.push(Prim::Path {
                    subpaths: heads,
                    stroke: None,
                    fill: Some(stroke.clone()),
                    multiply: false,
                    round: false,
                });
            }
        }
        AnnotationKind::Stamp {
            x,
            y,
            w,
            h,
            style,
            text,
            date,
            color,
            image_blob,
            ..
        } => {
            let r = Rect {
                x: *x,
                y: *y,
                w: *w,
                h: *h,
            };
            if *style == StampStyle::Image {
                if let Some(mut img) = image_blob
                    .as_deref()
                    .and_then(stamp_image)
                    .and_then(|b| image::load_from_memory(&b).ok())
                {
                    // 투명도 of a picture stamp / pasted picture = the alpha of its colour
                    let (_, _, _, alpha) = parse_color(color);
                    if alpha < 255 {
                        let mut rgba = img.to_rgba8();
                        for px in rgba.pixels_mut() {
                            px[3] = ((px[3] as u16 * alpha as u16) / 255) as u8;
                        }
                        img = DynamicImage::ImageRgba8(rgba);
                    }
                    p.push(Prim::Image {
                        rect: r,
                        image: img,
                    });
                }
                return p;
            }
            let inner = Rect {
                x: r.x + 3.0,
                y: r.y + 3.0,
                w: r.w - 6.0,
                h: r.h - 6.0,
            };
            p.push(Prim::Path {
                subpaths: vec![rect_sub(&r), rect_sub(&inner)],
                stroke: Some((color.clone(), 1.5)),
                fill: None,
                multiply: false,
                round: false,
            });
            let label = stamp_label(*style, text);
            let date_s = date.clone().unwrap_or_default();
            let lines: Vec<&str> = [label.as_str(), date_s.as_str()]
                .into_iter()
                .filter(|s| !s.is_empty())
                .collect();
            if !lines.is_empty() {
                let size = (r.h * 0.8 / (lines.len() as f64 * 1.2)).min(
                    r.w * 0.9
                        / lines
                            .iter()
                            .map(|l| estimate_width(l, 1.0))
                            .fold(0.1, f64::max),
                );
                let total_h = lines.len() as f64 * size * 1.2;
                for (i, l) in lines.iter().enumerate() {
                    let tw = estimate_width(l, size);
                    let baseline = r.y + (r.h - total_h) / 2.0 + size * (0.95 + 1.2 * i as f64);
                    p.push(Prim::Text {
                        x: r.x + (r.w - tw) / 2.0,
                        baseline,
                        text: l.to_string(),
                        size,
                        color: color.clone(),
                        font: None,
                    });
                }
            }
        }
        AnnotationKind::Mask { x, y, w, h, color } => {
            p.push(Prim::Path {
                subpaths: vec![rect_sub(&Rect {
                    x: *x,
                    y: *y,
                    w: *w,
                    h: *h,
                })],
                stroke: None,
                fill: Some(color.clone()),
                multiply: false,
                round: false,
            });
        }
    }
    p
}

fn pdf_color(s: &str) -> PdfColor {
    let (r, g, b, a) = parse_color(s);
    PdfColor::new(r, g, b, a)
}

fn pts(v: f64) -> PdfPoints {
    PdfPoints::new(v as f32)
}

/// TrueType fonts for non-ASCII text, in fallback order (max 3 loaded per export).
fn load_font_candidates() -> Vec<Vec<u8>> {
    let mut cands: Vec<PathBuf> = vec![];
    if let Some(p) = FONT_PATH.lock().clone() {
        cands.push(p);
    }
    if let Ok(p) = std::env::var("FASTDESK_FONT") {
        cands.push(p.into());
    }
    if let Ok(windir) = std::env::var("WINDIR") {
        let f = Path::new(&windir).join("Fonts");
        // TrueType collections (.ttc) cannot be embedded as-is; Malgun Gothic covers
        // Hangul, Kana, Hanja and Latin.
        cands.extend(
            [
                "malgun.ttf",
                "malgunsl.ttf",
                "batang.ttf",
                "gulim.ttf",
                "simsun.ttf",
            ]
            .iter()
            .map(|n| f.join(n)),
        );
    }
    cands.extend(
        [
            "/usr/share/fonts/truetype/nanum/NanumGothic.ttf",
            "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
            "/usr/share/fonts/truetype/unfonts-core/UnDotum.ttf",
            "/usr/share/fonts/truetype/baekmuk/gulim.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        ]
        .iter()
        .map(PathBuf::from),
    );
    let mut seen = std::collections::HashSet::new();
    cands
        .into_iter()
        .filter(|p| {
            p.extension()
                .map(|e| e.eq_ignore_ascii_case("ttf"))
                .unwrap_or(false)
                && seen.insert(p.clone())
        })
        .filter_map(|p| std::fs::read(p).ok())
        .take(3)
        .collect()
}

/// CID font maps with CID = Unicode code point (BMP): a CIDToGIDMap built from the font's
/// cmap and an identity ToUnicode CMap. PDFium's generic `FPDFText_LoadFont` drops most
/// glyphs of large CJK fonts; this path keeps every Hangul/Kana/Han glyph addressable.
fn cid_maps(font: &[u8]) -> Option<(String, Vec<u8>)> {
    let face = ttf_parser::Face::parse(font, 0).ok()?;
    let mut map = vec![0u8; 0x10000 * 2];
    let mut found = 0usize;
    for cp in 0..=0xFFFFu32 {
        if let Some(g) = char::from_u32(cp).and_then(|c| face.glyph_index(c)) {
            map[cp as usize * 2] = (g.0 >> 8) as u8;
            map[cp as usize * 2 + 1] = g.0 as u8;
            found += 1;
        }
    }
    if found == 0 {
        return None;
    }
    let mut cmap = String::from(
        "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n\
         /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n\
         /CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n\
         1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n",
    );
    for chunk in (0..256u32).collect::<Vec<_>>().chunks(100) {
        cmap += &format!("{} beginbfrange\n", chunk.len());
        for hi in chunk {
            cmap += &format!("<{hi:02X}00> <{hi:02X}FF> <{hi:02X}00>\n");
        }
        cmap += "endbfrange\n";
    }
    cmap += "endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n";
    Some((cmap, map))
}

fn load_unicode_font(
    doc: &mut PdfDocument<'static>,
    bytes: &[u8],
) -> Option<(PdfFontToken, Vec<u8>)> {
    let (cmap, map) = cid_maps(bytes)?;
    let token = doc
        .fonts_mut()
        .load_cid_type2_from_bytes(bytes, &cmap, &map)
        .ok()?;
    Some((token, map))
}

/// Installed font files by family name (lower case), found once: Windows' font folders (machine and
/// user), or `FASTDESK_FONT_DIR`. Collections (.ttc) are left out — they cannot be embedded as-is.
fn font_files() -> &'static std::collections::HashMap<String, PathBuf> {
    static FILES: std::sync::OnceLock<std::collections::HashMap<String, PathBuf>> =
        std::sync::OnceLock::new();
    FILES.get_or_init(|| {
        let mut dirs: Vec<PathBuf> = vec![];
        if let Ok(d) = std::env::var("FASTDESK_FONT_DIR") {
            dirs.push(d.into());
        }
        if let Ok(w) = std::env::var("WINDIR") {
            dirs.push(Path::new(&w).join("Fonts"));
        }
        if let Ok(l) = std::env::var("LOCALAPPDATA") {
            dirs.push(
                Path::new(&l)
                    .join("Microsoft")
                    .join("Windows")
                    .join("Fonts"),
            );
        }
        let mut map = std::collections::HashMap::new();
        for d in dirs {
            let Ok(rd) = std::fs::read_dir(&d) else {
                continue;
            };
            for e in rd.flatten() {
                let p = e.path();
                let ext = p
                    .extension()
                    .and_then(|x| x.to_str())
                    .unwrap_or("")
                    .to_ascii_lowercase();
                if ext != "ttf" && ext != "otf" {
                    continue;
                }
                let Ok(bytes) = std::fs::read(&p) else {
                    continue;
                };
                let Ok(face) = ttf_parser::Face::parse(&bytes, 0) else {
                    continue;
                };
                for n in face.names() {
                    // 1 = family, 16 = typographic family, 4 = full name
                    if matches!(n.name_id, 1 | 4 | 16) {
                        if let Some(s) = n.to_string() {
                            map.entry(s.to_lowercase()).or_insert_with(|| p.clone());
                        }
                    }
                }
            }
        }
        map
    })
}

/// Helvetica for ASCII plus embedded Unicode TrueType fonts for everything else, and the fonts
/// chosen for text annotations (by family name).
struct FontSet {
    helvetica: PdfFontToken,
    /// (font, CID→GID map) in fallback order.
    unicode: Vec<(PdfFontToken, Vec<u8>)>,
    /// Chosen fonts: (family lower case, font, CID→GID map).
    named: Vec<(String, PdfFontToken, Vec<u8>)>,
}

impl FontSet {
    fn load(doc: &mut PdfDocument<'static>, need_unicode: bool) -> Self {
        Self::load_with(doc, need_unicode, &[])
    }

    fn load_with(doc: &mut PdfDocument<'static>, need_unicode: bool, families: &[String]) -> Self {
        let helvetica = doc.fonts_mut().helvetica();
        let unicode = if need_unicode || !families.is_empty() {
            load_font_candidates()
                .iter()
                .filter_map(|b| load_unicode_font(doc, b))
                .collect()
        } else {
            vec![]
        };
        let mut named = vec![];
        for f in families {
            let key = f.to_lowercase();
            if named.iter().any(|(k, _, _): &(String, _, _)| *k == key) {
                continue;
            }
            if let Some(bytes) = font_files().get(&key).and_then(|p| std::fs::read(p).ok()) {
                if let Some((t, m)) = load_unicode_font(doc, &bytes) {
                    named.push((key, t, m));
                }
            }
        }
        Self {
            helvetica,
            unicode,
            named,
        }
    }

    /// Runs for text set in a chosen font: its own glyphs where it has them, the standard
    /// fonts for the rest.
    fn runs_in(&self, text: &str, family: Option<&str>) -> Vec<(PdfFontToken, String)> {
        let Some((_, tok, map)) = family.and_then(|f| {
            let k = f.to_lowercase();
            self.named.iter().find(|(n, _, _)| *n == k)
        }) else {
            return self.runs(text);
        };
        let has = |c: char| {
            let cp = c as usize;
            cp < 0x10000 && (map[cp * 2] != 0 || map[cp * 2 + 1] != 0)
        };
        let mut out: Vec<(Option<PdfFontToken>, String)> = vec![];
        for c in text.chars() {
            let t = if c == ' ' || has(c) { Some(*tok) } else { None };
            match out.last_mut() {
                Some((lt, s)) if *lt == t => s.push(c),
                _ => out.push((t, c.to_string())),
            }
        }
        out.into_iter()
            .flat_map(|(t, s)| match t {
                Some(t) => vec![(t, s)],
                None => self.runs(&s),
            })
            .collect()
    }

    fn font_index(&self, c: char) -> usize {
        if c.is_ascii() || self.unicode.is_empty() {
            return 0;
        }
        let cp = c as usize;
        let has = |m: &Vec<u8>| cp < 0x10000 && (m[cp * 2] != 0 || m[cp * 2 + 1] != 0);
        self.unicode
            .iter()
            .position(|(_, m)| has(m))
            .map(|i| i + 1)
            .unwrap_or(1)
    }

    fn token(&self, i: usize) -> PdfFontToken {
        if i == 0 {
            self.helvetica
        } else {
            self.unicode[i - 1].0
        }
    }

    /// Split text into runs that share a font.
    fn runs(&self, text: &str) -> Vec<(PdfFontToken, String)> {
        let mut out: Vec<(usize, String)> = vec![];
        for c in text.chars() {
            let i = if c == ' ' {
                out.last().map(|r| r.0).unwrap_or(0)
            } else {
                self.font_index(c)
            };
            match out.last_mut() {
                Some((li, s)) if *li == i => s.push(c),
                _ => out.push((i, c.to_string())),
            }
        }
        out.into_iter().map(|(i, s)| (self.token(i), s)).collect()
    }
}

fn prims_need_unicode(p: &[Prim]) -> bool {
    p.iter()
        .any(|x| matches!(x, Prim::Text { text, .. } if !text.is_ascii()))
}

struct Emitter<'d> {
    doc: &'d PdfDocument<'static>,
    fonts: &'d FontSet,
}

impl<'d> Emitter<'d> {
    fn build(&self, prim: &Prim, m: &Affine) -> Result<Vec<PdfPageObject<'static>>> {
        Ok(vec![match prim {
            Prim::Path {
                subpaths,
                stroke,
                fill,
                multiply,
                round,
            } => {
                let first = subpaths
                    .first()
                    .map(|s| m.map(s.start.0, s.start.1))
                    .unwrap_or((0.0, 0.0));
                let mut path = PdfPagePathObject::new(
                    self.doc,
                    pts(first.0),
                    pts(first.1),
                    stroke.as_ref().map(|(c, _)| pdf_color(c)),
                    stroke.as_ref().map(|(_, w)| pts(*w)),
                    fill.as_ref().map(|c| pdf_color(c)),
                )?;
                for (i, s) in subpaths.iter().enumerate() {
                    if i > 0 {
                        let (x, y) = m.map(s.start.0, s.start.1);
                        path.move_to(pts(x), pts(y))?;
                    }
                    for seg in &s.segs {
                        match *seg {
                            Seg::Line(x, y) => {
                                let (x, y) = m.map(x, y);
                                path.line_to(pts(x), pts(y))?;
                            }
                            Seg::Bezier(x1, y1, x2, y2, x, y) => {
                                let (x1, y1) = m.map(x1, y1);
                                let (x2, y2) = m.map(x2, y2);
                                let (x, y) = m.map(x, y);
                                path.bezier_to(pts(x), pts(y), pts(x1), pts(y1), pts(x2), pts(y2))?;
                            }
                        }
                    }
                    if s.close {
                        path.close_path()?;
                    }
                }
                let fill_mode = if fill.is_some() {
                    PdfPathFillMode::Winding
                } else {
                    PdfPathFillMode::None
                };
                path.set_fill_and_stroke_mode(fill_mode, stroke.is_some())?;
                let mut obj = PdfPageObject::Path(path);
                if *round {
                    obj.set_line_cap(PdfPageObjectLineCap::Round)?;
                    obj.set_line_join(PdfPageObjectLineJoin::Round)?;
                }
                if *multiply {
                    obj.set_blend_mode(PdfPageObjectBlendMode::Multiply)?;
                }
                obj
            }
            Prim::Text {
                x,
                baseline,
                text,
                size,
                color,
                font,
            } => {
                let mut objs = vec![];
                let mut adv = 0.0;
                for (font, run) in self.fonts.runs_in(text, font.as_deref()) {
                    let trailing = run.len() - run.trim_end_matches(' ').len();
                    if run.trim().is_empty() {
                        adv += trailing as f64 * size * 0.278;
                        continue;
                    }
                    let mut t = PdfPageTextObject::new(self.doc, &run, font, pts(*size))?;
                    t.set_fill_color(pdf_color(color))?;
                    let width = t
                        .bounds()
                        .map(|b| (b.right().value - b.left().value) as f64)
                        .unwrap_or_else(|_| estimate_width(&run, *size));
                    let mx = m.local_matrix(*x + adv, *baseline, 1.0, 1.0);
                    t.transform(mx[0], mx[1], mx[2], mx[3], mx[4], mx[5])?;
                    objs.push(PdfPageObject::Text(t));
                    adv += width + trailing as f64 * size * 0.278;
                }
                return Ok(objs);
            }
            Prim::Image { rect, image } => {
                let mut o = PdfPageImageObject::new(self.doc, image)?;
                let mx = m.local_matrix(rect.x, rect.y + rect.h, rect.w, rect.h);
                o.transform(mx[0], mx[1], mx[2], mx[3], mx[4], mx[5])?;
                PdfPageObject::Image(o)
            }
        }])
    }
}

fn rotation_enum(r: i32) -> PdfPageRenderRotation {
    match r.rem_euclid(360) {
        90 => PdfPageRenderRotation::Degrees90,
        180 => PdfPageRenderRotation::Degrees180,
        270 => PdfPageRenderRotation::Degrees270,
        _ => PdfPageRenderRotation::None,
    }
}

fn rotation_deg(r: PdfPageRenderRotation) -> i32 {
    match r {
        PdfPageRenderRotation::Degrees90 => 90,
        PdfPageRenderRotation::Degrees180 => 180,
        PdfPageRenderRotation::Degrees270 => 270,
        PdfPageRenderRotation::None => 0,
    }
}

fn number_rect(n: &PageNumbering, label: &str, dw: f64, dh: f64) -> (f64, f64) {
    let tw = estimate_width(label, n.font_size);
    let x = match n.position {
        NumberPosition::TopLeft | NumberPosition::BottomLeft => n.margin,
        NumberPosition::TopCenter | NumberPosition::BottomCenter => (dw - tw) / 2.0,
        NumberPosition::TopRight | NumberPosition::BottomRight => dw - n.margin - tw,
    };
    let baseline = match n.position {
        NumberPosition::TopLeft | NumberPosition::TopCenter | NumberPosition::TopRight => {
            n.margin + n.font_size
        }
        _ => dh - n.margin,
    };
    (x, baseline)
}

/// Build a standard PDF from recipe pages. Source bytes are only read.
pub fn export_pdf(pages: &[ExportPage], mode: AnnotationMode) -> Result<Vec<u8>> {
    let mut guard = PDF_LOCK.lock();
    let pdfium = pdfium()?;
    let mut out = pdfium.create_new_pdf()?;
    // Only embed CJK fonts when some text actually needs them.
    let need_unicode = pages.iter().any(|ep| {
        ep.number
            .as_ref()
            .map(|(l, _)| !l.is_ascii())
            .unwrap_or(false)
            || ep
                .annotations
                .iter()
                .any(|a| prims_need_unicode(&annotation_prims(&a.kind, &|_| None)))
    });
    // fonts chosen for text annotations
    let families: Vec<String> = pages
        .iter()
        .flat_map(|ep| ep.annotations.iter())
        .filter_map(|a| match &a.kind {
            AnnotationKind::Text { font: Some(f), .. } if !f.is_empty() => Some(f.clone()),
            _ => None,
        })
        .collect();
    let fonts = FontSet::load_with(&mut out, need_unicode, &families);
    // Keep loaded sources alive for the whole export (PDFium copies objects lazily).
    let mut sources: Vec<(usize, PdfDocument<'static>)> = vec![];

    for (i, ep) in pages.iter().enumerate() {
        // Let short jobs (probes, thumbnails) interleave with long ones.
        parking_lot::MutexGuard::bump(&mut guard);
        let idx = i as PdfPageIndex;
        match ep.kind {
            SourceKind::Pdf => {
                let key = ep.bytes.as_ptr() as usize;
                if !sources.iter().any(|(k, _)| *k == key) {
                    sources.push((key, pdfium.load_pdf_from_byte_vec(ep.bytes.to_vec(), None)?));
                }
                let src = &sources.iter().find(|(k, _)| *k == key).unwrap().1;
                out.pages_mut().copy_page_from_document(
                    src,
                    ep.page.src_index as PdfPageIndex,
                    idx,
                )?;
            }
            SourceKind::Image => {
                let (w, h) = (ep.page.width, ep.page.height);
                let mut page = out
                    .pages_mut()
                    .create_page_at_index(PdfPagePaperSize::Custom(pts(w), pts(h)), idx)?;
                let img = decode_image_page(ep.bytes, ep.page.src_index)?;
                let mut o = PdfPageImageObject::new(&out, &img)?;
                o.transform(w as f32, 0.0, 0.0, h as f32, 0.0, 0.0)?;
                page.objects_mut().add_image_object(o)?;
            }
        }
        let emitter = Emitter {
            doc: &out,
            fonts: &fonts,
        };
        let mut page = out.pages().get(idx)?;
        let r0 = page.rotation().map(rotation_deg).unwrap_or(0);
        let bb = page
            .boundaries()
            .crop()
            .or_else(|_| page.boundaries().media())?
            .bounds;
        let full_box = (
            bb.left().value as f64,
            bb.bottom().value as f64,
            bb.right().value as f64,
            bb.top().value as f64,
        );
        let src_map = Affine::display_to_user(full_box, r0);

        // Annotations live in source display space.
        for an in ep.annotations {
            let prims = annotation_prims(&an.kind, ep.stamp_image);
            // a turned stamp: drawn through a turned mapping, always burned in (a PDF stamp
            // annotation has no turn of its own)
            let turned = an
                .kind
                .turn()
                .map(|(cx, cy, deg)| src_map.rotated_about(cx, cy, deg));
            let flatten = mode == AnnotationMode::Flatten
                || turned.is_some()
                || matches!(an.kind, AnnotationKind::Mask { .. });
            let map = turned.as_ref().unwrap_or(&src_map);
            if flatten {
                for pr in &prims {
                    for obj in emitter.build(pr, map)? {
                        page.objects_mut().add_object(obj)?;
                    }
                }
            } else {
                add_editable_annotation(&mut page, &emitter, &an.kind, &prims, &src_map)?;
            }
        }

        // User crop → crop box (in user space).
        let crop_box = match &ep.page.crop {
            Some(c) => {
                let r = src_map.map_rect(c);
                page.boundaries_mut().set_crop(r)?;
                (
                    r.left().value as f64,
                    r.bottom().value as f64,
                    r.right().value as f64,
                    r.top().value as f64,
                )
            }
            None => full_box,
        };
        let total_rot = r0 + ep.page.rotation;

        // Page numbers are positioned in the final (cropped, rotated) view.
        if let Some((label, n)) = &ep.number {
            let (bw, bh) = (crop_box.2 - crop_box.0, crop_box.3 - crop_box.1);
            let (dw, dh) = if total_rot % 180 == 0 {
                (bw, bh)
            } else {
                (bh, bw)
            };
            let (x, baseline) = number_rect(n, label, dw, dh);
            let final_map = Affine::display_to_user(crop_box, total_rot);
            for obj in emitter.build(
                &Prim::Text {
                    x,
                    baseline,
                    text: label.clone(),
                    size: n.font_size,
                    color: n.color.clone(),
                    font: None,
                },
                &final_map,
            )? {
                page.objects_mut().add_object(obj)?;
            }
        }
        page.set_rotation(rotation_enum(total_rot));
        page.regenerate_content()?;
    }
    Ok(out.save_to_bytes()?)
}

fn add_editable_annotation(
    page: &mut PdfPage<'static>,
    em: &Emitter,
    a: &AnnotationKind,
    prims: &[Prim],
    m: &Affine,
) -> Result<()> {
    let bounds = m.map_rect(&a.bounds());
    match a {
        AnnotationKind::Sticky { text, color, .. } => {
            let mut an = page.annotations_mut().create_text_annotation(text)?;
            an.set_bounds(bounds)?;
            an.set_fill_color(pdf_color(color))?;
            an.set_creator("FastDesk")?;
        }
        AnnotationKind::Highlight { .. } => {
            let mut an = page.annotations_mut().create_ink_annotation()?;
            an.set_bounds(bounds)?;
            an.set_creator("FastDesk")?;
            for pr in prims {
                for o in em.build(pr, m)? {
                    an.objects_mut().add_object(o)?;
                }
            }
        }
        _ => {
            let mut an = page.annotations_mut().create_stamp_annotation()?;
            an.set_bounds(bounds)?;
            an.set_creator("FastDesk")?;
            let contents = match a {
                AnnotationKind::Text { text, .. } => text.clone(),
                AnnotationKind::Stamp {
                    style, text, date, ..
                } => format!(
                    "{} {}",
                    stamp_label(*style, text),
                    date.clone().unwrap_or_default()
                )
                .trim()
                .to_string(),
                other => other.kind_name().to_string(),
            };
            an.set_contents(&contents)?;
            for pr in prims {
                for o in em.build(pr, m)? {
                    an.objects_mut().add_object(o)?;
                }
            }
        }
    }
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ImageFormat {
    Png,
    Jpeg,
    Tiff,
}

impl ImageFormat {
    pub fn ext(self) -> &'static str {
        match self {
            ImageFormat::Png => "png",
            ImageFormat::Jpeg => "jpg",
            ImageFormat::Tiff => "tif",
        }
    }
}

/// Name of the FastDesk package embedded in "editable PDFs": the PDF opens anywhere as a
/// normal document, and importing it back into FastDesk restores the editable recipe.
pub const EMBEDDED_PACKAGE: &str = "FastDesk.fdesk";

/// Add a file attachment to a PDF.
pub fn attach_file(pdf: &[u8], name: &str, data: &[u8]) -> Result<Vec<u8>> {
    let _guard = PDF_LOCK.lock();
    let mut doc = pdfium()?.load_pdf_from_byte_slice(pdf, None)?;
    doc.attachments_mut()
        .create_attachment_from_bytes(name, data)?;
    Ok(doc.save_to_bytes()?)
}

/// Bytes of the named file attachment, if the PDF has one.
pub fn attachment(pdf: &[u8], name: &str) -> Result<Option<Vec<u8>>> {
    let _guard = PDF_LOCK.lock();
    let doc = pdfium()?.load_pdf_from_byte_slice(pdf, None)?;
    for a in doc.attachments().iter() {
        if a.name() == name {
            return Ok(Some(a.save_to_bytes()?));
        }
    }
    Ok(None)
}

/// Render every page of a (flattened) exported PDF to images.
pub fn render_pdf_pages(pdf: &[u8], dpi: f64) -> Result<Vec<RgbaImage>> {
    render_pdf_page_range(pdf, dpi, None)
}

/// Render all pages, or only page `only` (0-based).
pub fn render_pdf_page_range(pdf: &[u8], dpi: f64, only: Option<usize>) -> Result<Vec<RgbaImage>> {
    let mut guard = PDF_LOCK.lock();
    let doc = pdfium()?.load_pdf_from_byte_slice(pdf, None)?;
    let mut out = vec![];
    for (i, page) in doc.pages().iter().enumerate() {
        if only.is_some_and(|o| o != i) {
            continue;
        }
        // Let short jobs (probes, thumbnails) interleave with long ones.
        parking_lot::MutexGuard::bump(&mut guard);
        let w = (page.width().value as f64 * dpi / PT_PER_IN)
            .round()
            .max(1.0) as i32;
        let h = (page.height().value as f64 * dpi / PT_PER_IN)
            .round()
            .max(1.0) as i32;
        let cfg = PdfRenderConfig::new()
            .set_target_width(w)
            .set_maximum_height(h)
            .render_annotations(true)
            .render_form_data(true);
        let bitmap = page.render_with_config(&cfg)?;
        out.push(bitmap.as_image()?.to_rgba8());
    }
    Ok(out)
}

pub fn encode_image(img: &RgbaImage, fmt: ImageFormat) -> Result<Vec<u8>> {
    let mut buf = Cursor::new(Vec::new());
    match fmt {
        ImageFormat::Png => img.write_to(&mut buf, image::ImageFormat::Png)?,
        ImageFormat::Tiff => DynamicImage::ImageRgba8(img.clone())
            .to_rgb8()
            .write_to(&mut buf, image::ImageFormat::Tiff)?,
        ImageFormat::Jpeg => {
            let rgb = DynamicImage::ImageRgba8(img.clone()).to_rgb8();
            let mut enc = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut buf, 90);
            enc.encode_image(&rgb)?;
        }
    }
    Ok(buf.into_inner())
}

/// Fixture generator used by tests/benchmarks: each page gets a black box over its top
/// half, a text label, and optionally a large embedded raster (to mimic scanned drawings).
#[doc(hidden)]
/// A PDF of empty white pages of the given sizes in points (for "new blank page").
pub fn blank_pdf(pages: &[(f64, f64)]) -> Result<Vec<u8>> {
    if pages.is_empty() {
        return Err(FdError::Invalid("no pages".into()));
    }
    let _guard = PDF_LOCK.lock();
    let mut doc = pdfium()?.create_new_pdf()?;
    for (w, h) in pages {
        if !(36.0..=14400.0).contains(w) || !(36.0..=14400.0).contains(h) {
            return Err(FdError::Invalid(format!(
                "page size {w}x{h} pt out of range"
            )));
        }
        doc.pages_mut()
            .create_page_at_end(PdfPagePaperSize::Custom(pts(*w), pts(*h)))?;
    }
    Ok(doc.save_to_bytes()?)
}

pub fn sample_pdf(
    pages: &[(f64, f64)],
    label: &str,
    big_image: Option<(u32, u32)>,
    rotate_first: i32,
) -> Result<Vec<u8>> {
    let mut guard = PDF_LOCK.lock();
    let pdfium = pdfium()?;
    let mut doc = pdfium.create_new_pdf()?;
    let fonts = FontSet::load(&mut doc, !label.is_ascii());
    let img = big_image.map(|(w, h)| {
        let mut im = RgbaImage::new(w, h);
        let mut seed = 0x1234_5678u32;
        for p in im.pixels_mut() {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            let v = (seed & 0xff) as u8;
            *p = image::Rgba([v, v / 2 + 64, 255 - v, 255]);
        }
        DynamicImage::ImageRgba8(im)
    });
    for (i, (w, h)) in pages.iter().enumerate() {
        // Let short jobs (probes, thumbnails) interleave with long ones.
        parking_lot::MutexGuard::bump(&mut guard);
        let mut page = doc
            .pages_mut()
            .create_page_at_end(PdfPagePaperSize::Custom(pts(*w), pts(*h)))?;
        if let Some(im) = &img {
            let mut o = PdfPageImageObject::new(&doc, im)?;
            o.transform(*w as f32, 0.0, 0.0, (*h / 2.0) as f32, 0.0, 0.0)?;
            page.objects_mut().add_image_object(o)?;
        }
        page.objects_mut().create_path_object_rect(
            PdfRect::new_from_values((*h / 2.0) as f32, 0.0, *h as f32, *w as f32),
            None,
            None,
            Some(PdfColor::new(0, 0, 0, 255)),
        )?;
        let txt = format!("{label} {}", i + 1);
        let m = Affine::display_to_user((0.0, 0.0, *w, *h), 0);
        for o in (Emitter {
            doc: &doc,
            fonts: &fonts,
        })
        .build(
            &Prim::Text {
                x: 40.0,
                baseline: *h * 0.75,
                text: txt,
                size: 24.0,
                color: "#000000ff".into(),
                font: None,
            },
            &m,
        )? {
            page.objects_mut().add_object(o)?;
        }
        if i == 0 && rotate_first != 0 {
            page.set_rotation(rotation_enum(rotate_first));
        }
        page.regenerate_content()?;
    }
    Ok(doc.save_to_bytes()?)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A page (no /Rotate) whose text is drawn turned `rot` degrees clockwise on screen.
    fn sideways_text_pdf(rot: i32) -> Vec<u8> {
        let _g = PDF_LOCK.lock();
        let pdfium = pdfium().unwrap();
        let mut doc = pdfium.create_new_pdf().unwrap();
        let fonts = FontSet::load(&mut doc, false);
        let (w, h) = (595.0, 842.0);
        let mut page = doc
            .pages_mut()
            .create_page_at_end(PdfPagePaperSize::Custom(pts(w), pts(h)))
            .unwrap();
        // text laid out upright for a page shown turned (360 − rot): on this unturned page it
        // therefore appears turned `rot` clockwise
        let m = Affine::display_to_user((0.0, 0.0, w, h), (360 - rot).rem_euclid(360));
        let dh = if rot % 180 == 0 { h } else { w };
        for line in 0..6 {
            for o in (Emitter {
                doc: &doc,
                fonts: &fonts,
            })
            .build(
                &Prim::Text {
                    x: 40.0,
                    baseline: dh * 0.2 + line as f64 * 40.0,
                    text: format!("Sideways text line number {line} for direction"),
                    size: 18.0,
                    color: "#000000ff".into(),
                    font: None,
                },
                &m,
            )
            .unwrap()
            {
                page.objects_mut().add_object(o).unwrap();
            }
        }
        page.regenerate_content().unwrap();
        doc.save_to_bytes().unwrap()
    }

    #[test]
    fn text_drawn_sideways_turns_the_right_way() {
        if !available() {
            return;
        }
        for rot in [90, 180, 270] {
            let pdf = sideways_text_pdf(rot);
            // shown turned `rot` clockwise: turning a further 360 − rot clockwise makes it upright
            assert_eq!(
                upright_turn(&pdf, 0).unwrap(),
                Some((360 - rot) % 360),
                "text turned {rot}° clockwise"
            );
        }
    }

    #[test]
    fn banded_render_matches_full_render() {
        if !available() {
            return;
        }
        for rot in [0, 90] {
            let pdf =
                Arc::new(sample_pdf(&[(595.0, 842.0)], "Band", Some((800, 600)), rot).unwrap());
            let scale = 400.0 / 72.0; // ~10 MP → banded
            let banded =
                render_page_keyed(&format!("band-test-{rot}"), &pdf, SourceKind::Pdf, 0, scale)
                    .unwrap();
            let full = render_page(&pdf, SourceKind::Pdf, 0, scale).unwrap();
            if let Ok(d) = std::env::var("FD_DEBUG_DIR") {
                banded.save(format!("{d}/banded.png")).unwrap();
                full.save(format!("{d}/full.png")).unwrap();
            }
            assert_eq!(banded.dimensions(), full.dimensions());
            let diff: u64 = banded
                .as_raw()
                .iter()
                .zip(full.as_raw())
                .map(|(a, b)| (*a as i32 - *b as i32).unsigned_abs() as u64)
                .sum();
            let mean = diff as f64 / full.as_raw().len() as f64;
            assert!(mean < 1.0, "rotation {rot}: mean abs diff {mean}");
        }
    }

    #[test]
    fn affine_maps_corners() {
        let bx = (0.0, 0.0, 100.0, 200.0);
        let m = Affine::display_to_user(bx, 0);
        assert_eq!(m.map(0.0, 0.0), (0.0, 200.0));
        // r=90: displayed size 200x100; displayed top-left = user bottom-left
        let m = Affine::display_to_user(bx, 90);
        assert_eq!(m.map(0.0, 0.0), (0.0, 0.0));
        assert_eq!(m.map(200.0, 100.0), (100.0, 200.0));
        let m = Affine::display_to_user(bx, 180);
        assert_eq!(m.map(0.0, 0.0), (100.0, 0.0));
        let m = Affine::display_to_user(bx, 270);
        assert_eq!(m.map(0.0, 0.0), (100.0, 200.0));
        assert_eq!(m.map(200.0, 100.0), (0.0, 0.0));
    }

    #[test]
    fn wrapping() {
        let lines = wrap_text("hello world foo bar", 10.0, 40.0);
        assert!(lines.len() > 1);
        assert!(lines.iter().all(|l| estimate_width(l, 10.0) <= 45.0));
        assert_eq!(wrap_text("가나\n다", 10.0, 100.0), vec!["가나", "다"]);
    }

    #[test]
    fn image_point_heuristic() {
        let (w, h) = image_points(2480, 3508);
        assert!((w - 595.0).abs() < 2.0 && (h - 842.0).abs() < 2.0);
        assert_eq!(image_points(800, 600), (800.0, 600.0));
    }
}
