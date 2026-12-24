//! Local OCR + text indexing.
//!
//! * `TesseractCli` runs a locally installed `tesseract` (no network) — works on Windows and
//!   Linux. The Windows UI may additionally push results from `Windows.Media.Ocr` through
//!   the FFI (`set_page_text`), which lands in the same FTS5 index.
//! * `TextWorker` is a background queue: PDF text-layer extraction first (cheap), OCR for
//!   image pages or PDFs without a text layer.

use crate::error::{FdError, Result};
use crate::events::{Event, EventBus};
use crate::model::{Id, SourceKind};
use crate::pdf_engine;
use crate::recipe_db::RecipeDb;
use crate::tile_cache::SourceProvider;
use crossbeam_channel::{unbounded, Receiver, Sender};
use image::RgbaImage;
use parking_lot::Mutex;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::Arc;

pub const OCR_DPI: f64 = 300.0;

pub trait OcrEngine: Send + Sync {
    fn name(&self) -> &str;
    fn recognize(&self, img: &RgbaImage, langs: &str) -> Result<String>;
}

pub struct TesseractCli {
    exe: PathBuf,
    tmp: PathBuf,
}

impl TesseractCli {
    /// Find tesseract: explicit path, `TESSERACT_PATH`, PATH, default Windows install dir.
    pub fn detect(explicit: Option<&Path>, tmp: PathBuf) -> Option<Self> {
        let mut cands: Vec<PathBuf> = vec![];
        if let Some(p) = explicit {
            cands.push(p.to_path_buf());
        }
        if let Ok(p) = std::env::var("TESSERACT_PATH") {
            cands.push(p.into());
        }
        let exe_name = if cfg!(windows) {
            "tesseract.exe"
        } else {
            "tesseract"
        };
        if let Some(path) = std::env::var_os("PATH") {
            cands.extend(std::env::split_paths(&path).map(|d| d.join(exe_name)));
        }
        if cfg!(windows) {
            cands.push(PathBuf::from(
                r"C:\Program Files\Tesseract-OCR\tesseract.exe",
            ));
        }
        let exe = cands.into_iter().find(|p| p.is_file())?;
        std::fs::create_dir_all(&tmp).ok()?;
        Some(Self { exe, tmp })
    }

    /// Installed language packs (e.g. ["eng", "kor"]).
    pub fn languages(&self) -> Vec<String> {
        Command::new(&self.exe)
            .arg("--list-langs")
            .output()
            .map(|o| {
                String::from_utf8_lossy(&o.stdout)
                    .lines()
                    .skip(1)
                    .map(|l| l.trim().to_string())
                    .filter(|l| !l.is_empty())
                    .collect()
            })
            .unwrap_or_default()
    }
}

impl TesseractCli {
    /// Which clockwise turn (0/90/180/270) makes the page read upright: the page is read in all
    /// four directions and one must read clearly better than the others. None when unclear.
    pub fn upright_turn(&self, img: &RgbaImage, langs: &str) -> Option<i32> {
        let gray = image::DynamicImage::ImageRgba8(img.clone());
        let turned = [
            gray.clone(),
            gray.rotate90(),
            gray.rotate180(),
            gray.rotate270(),
        ];
        let scores: Vec<usize> = std::thread::scope(|sc| {
            let hs: Vec<_> = turned
                .iter()
                .map(|im| {
                    let rgba = im.to_rgba8();
                    sc.spawn(move || {
                        self.recognize(&rgba, langs)
                            .map(|t| readable_chars(&t))
                            .unwrap_or(0)
                    })
                })
                .collect();
            hs.into_iter().map(|h| h.join().unwrap_or(0)).collect()
        });
        pick_turn(&scores)
    }
}

/// Characters that look like real text: kana, kanji, Hangul, and letters in words of 2+ letters.
pub fn readable_chars(t: &str) -> usize {
    let cjk = |c: char| matches!(c as u32, 0x3040..=0x30ff | 0x4e00..=0x9fff | 0xac00..=0xd7a3);
    t.split_whitespace()
        .map(|w| {
            let k = w.chars().filter(|c| cjk(*c)).count();
            let letters = w.chars().filter(|c| c.is_alphabetic() && !cjk(*c)).count();
            k + if letters >= 2 && letters * 2 >= w.chars().count() {
                letters
            } else {
                0
            }
        })
        .sum()
}

/// The direction (index × 90°) that reads clearly best, if any.
pub fn pick_turn(scores: &[usize]) -> Option<i32> {
    let (best, &top) = scores.iter().enumerate().max_by_key(|(_, s)| **s)?;
    let second = scores
        .iter()
        .enumerate()
        .filter(|(i, _)| *i != best)
        .map(|(_, s)| *s)
        .max()
        .unwrap_or(0);
    (top >= 10 && (top as f64 + 1.0) / (second as f64 + 1.0) >= 1.6).then_some(best as i32 * 90)
}

impl OcrEngine for TesseractCli {
    fn name(&self) -> &str {
        "tesseract"
    }

    fn recognize(&self, img: &RgbaImage, langs: &str) -> Result<String> {
        let file = self.tmp.join(
            format!(
                "ocr-{}-{:?}.png",
                std::process::id(),
                std::thread::current().id()
            )
            .replace(['(', ')'], ""),
        );
        image::DynamicImage::ImageRgba8(img.clone())
            .to_luma8()
            .save(&file)?;
        let mut cmd = Command::new(&self.exe);
        cmd.arg(&file)
            .arg("stdout")
            .arg("-l")
            .arg(langs)
            .arg("--psm")
            .arg("3");
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
        }
        let out = cmd.output();
        let _ = std::fs::remove_file(&file);
        let out = out?;
        if !out.status.success() {
            return Err(FdError::Unsupported(format!(
                "tesseract failed: {}",
                String::from_utf8_lossy(&out.stderr).trim()
            )));
        }
        Ok(normalize_ocr_text(&String::from_utf8_lossy(&out.stdout)))
    }
}

/// Collapse whitespace and remove the spaces Tesseract inserts between Hangul/Kana/Han
/// glyphs of one word, so substring search on Korean/Japanese works.
pub fn normalize_ocr_text(s: &str) -> String {
    fn cjk(c: char) -> bool {
        matches!(c as u32, 0x3040..=0x30ff | 0x3400..=0x9fff | 0xac00..=0xd7af | 0xf900..=0xfaff)
    }
    let chars: Vec<char> = s.chars().collect();
    let mut out = String::with_capacity(s.len());
    let mut i = 0;
    while i < chars.len() {
        let c = chars[i];
        if c.is_whitespace() {
            let mut j = i;
            let mut newline = false;
            while j < chars.len() && chars[j].is_whitespace() {
                newline |= chars[j] == '\n';
                j += 1;
            }
            let prev = out.chars().last();
            let next = chars.get(j).copied();
            let squeeze = !newline
                && matches!((prev, next), (Some(a), Some(b)) if cjk(a) && cjk(b) && j - i == 1);
            if !squeeze && prev.is_some() && next.is_some() {
                out.push(if newline { '\n' } else { ' ' });
            }
            i = j;
        } else {
            out.push(c);
            i += 1;
        }
    }
    out
}

#[derive(Debug, Clone)]
pub struct TextJob {
    pub page_id: Id,
    pub blob: String,
    pub src_index: u32,
    pub kind: SourceKind,
    /// Run OCR even when a text layer exists.
    pub force_ocr: bool,
    /// OCR at all (false = text layer only).
    pub ocr: bool,
}

pub struct TextWorker {
    tx: Option<Sender<TextJob>>,
    handle: Option<std::thread::JoinHandle<()>>,
    pending: Arc<std::sync::atomic::AtomicUsize>,
}

impl TextWorker {
    pub fn start(
        db: Arc<Mutex<RecipeDb>>,
        sources: Arc<dyn SourceProvider>,
        engine: Option<Arc<dyn OcrEngine>>,
        langs: Arc<Mutex<String>>,
        events: EventBus,
    ) -> Self {
        let (tx, rx): (Sender<TextJob>, Receiver<TextJob>) = unbounded();
        let pending = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let pend = pending.clone();
        let handle = std::thread::Builder::new()
            .name("fd-text".into())
            .spawn(move || {
                for job in rx {
                    if let Err(e) = run_job(
                        &db,
                        sources.as_ref(),
                        engine.as_deref(),
                        &langs.lock().clone(),
                        &events,
                        &job,
                    ) {
                        events.emit(Event::Error {
                            message: format!("text page {}: {e}", job.page_id),
                        });
                    }
                    pend.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
                }
            })
            .expect("spawn text worker");
        Self {
            tx: Some(tx),
            handle: Some(handle),
            pending,
        }
    }

    pub fn submit(&self, job: TextJob) {
        if let Some(tx) = &self.tx {
            self.pending
                .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            let _ = tx.send(job);
        }
    }

    pub fn pending(&self) -> usize {
        self.pending.load(std::sync::atomic::Ordering::SeqCst)
    }
}

impl Drop for TextWorker {
    fn drop(&mut self) {
        self.tx.take();
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
    }
}

fn run_job(
    db: &Mutex<RecipeDb>,
    sources: &dyn SourceProvider,
    engine: Option<&dyn OcrEngine>,
    langs: &str,
    events: &EventBus,
    job: &TextJob,
) -> Result<()> {
    let (kind, bytes) = sources.source(&job.blob)?;
    if kind == SourceKind::Pdf && !job.force_ocr {
        let text = pdf_engine::extract_text(&bytes, job.src_index)?;
        if text.trim().chars().count() >= 4 {
            db.lock().set_page_text(job.page_id, "pdf", None, &text)?;
            events.emit(Event::TextIndexed {
                page_id: job.page_id,
                source: "pdf".into(),
            });
            return Ok(());
        }
    }
    if !job.ocr {
        return Ok(());
    }
    let Some(engine) = engine else {
        return Err(FdError::Unsupported(
            "no OCR engine available (install Tesseract or use Windows OCR)".into(),
        ));
    };
    let img =
        pdf_engine::render_page_keyed(&job.blob, &bytes, kind, job.src_index, OCR_DPI / 72.0)?;
    let text = engine.recognize(&img, langs)?;
    db.lock()
        .set_page_text(job.page_id, engine.name(), Some(langs), &text)?;
    events.emit(Event::TextIndexed {
        page_id: job.page_id,
        source: engine.name().into(),
    });
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::normalize_ocr_text;

    #[test]
    fn squeezes_cjk_spacing() {
        assert_eq!(
            normalize_ocr_text("설 계 도 면  Rev  A\n\n기 초"),
            "설계도면 Rev A\n기초"
        );
        assert_eq!(normalize_ocr_text("  hello   world  "), "hello world");
    }
}

#[cfg(test)]
mod turn_tests {
    use super::*;

    #[test]
    fn the_clearly_best_reading_direction_wins() {
        assert_eq!(readable_chars("見積書 合計 abc x 1"), 8);
        assert_eq!(pick_turn(&[3, 40, 2, 5]), Some(90));
        assert_eq!(
            pick_turn(&[30, 28, 2, 5]),
            None,
            "two directions read alike"
        );
        assert_eq!(pick_turn(&[4, 6, 2, 5]), None, "too little text");
    }
}
