//! Phase 2/4/5/6 acceptance tests (need PDFium: set FASTDESK_PDFIUM_DIR).
//!
//! * high-res PDF import keeps the original byte-identical, tiles render in the background
//! * LRU stays within its byte budget (no OOM) and evicts oldest tiles
//! * annotations never alter source pixels; export reproduces rotation/crop/mask/numbering
//! * PNG/JPEG/TIFF export, `.fdesk` round trip (rename to .zip → original PDF)
//! * inbox/watched-folder card latency < 0.5 s; Korean/English text search via FTS5

use fastdesk_core::blob_store::sha256_hex;
use fastdesk_core::events::Event;
use fastdesk_core::model::*;
use fastdesk_core::ocr_engine::{OcrEngine, TextJob, TextWorker};
use fastdesk_core::pdf_engine::{self, AnnotationMode, ImageFormat};
use fastdesk_core::tile_cache::{level_dims, L2Format, SourceProvider, TileCache, TileKey};
use fastdesk_core::{Desk, DeskOptions, ImportOptions};
use image::GenericImageView;
use std::sync::Arc;
use std::time::{Duration, Instant};

/// PDFium is one process-global, lock-guarded library; latency assertions are only
/// meaningful when heavy fixture generation in other tests isn't hogging it, so the
/// tests in this file run one at a time.
static SERIAL: std::sync::Mutex<()> = std::sync::Mutex::new(());

macro_rules! require_pdfium {
    () => {
        let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
        if !pdf_engine::available() {
            eprintln!("SKIPPED: PDFium not found (set FASTDESK_PDFIUM_DIR)");
            return;
        }
    };
}

fn open_desk(dir: &std::path::Path) -> Arc<Desk> {
    Desk::open(
        dir,
        DeskOptions {
            tile_workers: 2,
            ..Default::default()
        },
    )
    .unwrap()
}

const A4: (f64, f64) = (595.0, 842.0);

#[test]
fn high_res_import_preserves_original_and_tiles_async() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Drawing", Some((3000, 2100)), 0).unwrap();
    let t = Instant::now();
    let doc = desk
        .import_bytes(&pdf, "drawing.pdf", &ImportOptions::default())
        .unwrap();
    let import_time = t.elapsed();
    println!(
        "import of {} KB high-res PDF: {import_time:?}",
        pdf.len() / 1024
    );
    assert!(
        import_time < Duration::from_millis(500),
        "import must return fast; heavy work is async"
    );

    let pages = desk.db.lock().pages(doc).unwrap();
    // Original preserved byte-for-byte under its hash.
    assert_eq!(pages[0].blob, sha256_hex(&pdf));
    assert_eq!(desk.blobs.read(&pages[0].blob).unwrap(), pdf);

    // Thumbnail arrives via event from a background worker.
    let key = TileKey {
        blob: pages[0].blob.clone(),
        page: 0,
        level: 0,
        tx: 0,
        ty: 0,
    };
    let ev = desk.events.wait_for(Duration::from_secs(10), |e| {
        matches!(
            e,
            Event::TileReady {
                level: 0,
                page: 0,
                ..
            }
        )
    });
    assert!(ev.is_some(), "thumbnail never became ready");
    let thumb = desk.tile(&key).expect("thumbnail in L1");
    let (w, h, _, _) = level_dims(A4.0, A4.1, 0);
    assert_eq!((thumb.width, thumb.height), (w, h));
    // Top half is black (box), bottom half is the colourful raster.
    let px = |x: u32, y: u32| &thumb.rgba[((y * thumb.width + x) * 4) as usize..][..3];
    assert_eq!(px(w / 2, h / 8), &[0, 0, 0]);
    assert_ne!(px(w / 2, h * 7 / 8), &[0, 0, 0]);

    // Full pyramid lands in L2 in the background.
    assert!(desk.tiles.wait_idle(Duration::from_secs(60)));
    for level in 0..4 {
        assert!(
            desk.tiles.has_l2_level(&pages[0].blob, 0, level),
            "level {level} missing on disk"
        );
    }
    // Non-blocking get of an uncached tile returns None, then becomes available.
    let k3 = TileKey {
        blob: pages[1].blob.clone(),
        page: 1,
        level: 3,
        tx: 1,
        ty: 1,
    };
    let _ = desk.tile(&k3);
    assert!(desk
        .events
        .wait_for(Duration::from_secs(10), |e| matches!(
            e,
            Event::TileReady {
                level: 3,
                page: 1,
                ..
            }
        ))
        .is_some());
    assert!(desk.tile(&k3).is_some());
    // Original still untouched after all that work.
    assert!(desk.blobs.verify(&pages[0].blob).unwrap());
}

struct FakeSource {
    pdf: Arc<Vec<u8>>,
}
impl SourceProvider for FakeSource {
    fn source(&self, _: &str) -> fastdesk_core::Result<(SourceKind, Arc<Vec<u8>>)> {
        Ok((SourceKind::Pdf, self.pdf.clone()))
    }
    fn page_size(&self, _: &str, _: u32) -> fastdesk_core::Result<(f64, f64)> {
        Ok(A4)
    }
}

#[test]
fn lru_respects_budget_and_evicts_oldest() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let pdf = Arc::new(pdf_engine::sample_pdf(&[A4; 6], "P", None, 0).unwrap());
    let cap = 3 << 20; // 3 MB ≈ 3 full 512² tiles
    let cache = TileCache::new(
        dir.path().join("t"),
        cap,
        L2Format::Raw,
        2,
        Arc::new(FakeSource { pdf }),
        Default::default(),
    )
    .unwrap();
    let (_, _, cols, rows) = level_dims(A4.0, A4.1, 3);
    let mut order = vec![];
    for page in 0..6 {
        for ty in 0..rows {
            for tx in 0..cols {
                let k = TileKey {
                    blob: "b".repeat(64),
                    page,
                    level: 3,
                    tx,
                    ty,
                };
                cache.get_blocking(&k).unwrap();
                order.push(k);
                let s = cache.stats();
                assert!(s.l1_bytes <= cap, "L1 {} exceeds cap {cap}", s.l1_bytes);
            }
        }
    }
    assert!(!cache.contains_l1(&order[0]), "oldest tile must be evicted");
    assert!(
        cache.contains_l1(order.last().unwrap()),
        "newest tile must be resident"
    );
    // Evicted tiles come back from L2 without re-rendering.
    let rendered = cache.stats().pages_rendered;
    cache.get_blocking(&order[0]).unwrap();
    assert_eq!(cache.stats().pages_rendered, rendered, "served from L2");
    // Shrinking the budget evicts immediately.
    cache.set_capacity(1 << 20);
    assert!(cache.stats().l1_bytes <= 1 << 20);
}

fn render_doc(
    desk: &Desk,
    doc: Id,
    mode: AnnotationMode,
    dpi: f64,
) -> (Vec<u8>, Vec<image::RgbaImage>) {
    let pdf = desk.export_pdf_bytes(&[doc], mode).unwrap();
    let imgs = pdf_engine::render_pdf_pages(&pdf, dpi).unwrap();
    (pdf, imgs)
}

#[test]
fn annotations_do_not_touch_source_and_export_matches() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Sheet", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "sheet.pdf", &ImportOptions::default())
        .unwrap();
    let pages = desk.db.lock().pages(doc).unwrap();
    let p0 = pages[0].id;
    {
        let mut db = desk.db.lock();
        // White-out over the black top half, at display (100..200, 100..200)
        db.add_annotation(
            p0,
            &AnnotationKind::Mask {
                x: 100.0,
                y: 100.0,
                w: 100.0,
                h: 100.0,
                color: "#ffffffff".into(),
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Rect {
                x: 300.0,
                y: 500.0,
                w: 100.0,
                h: 80.0,
                stroke: "#ff0000ff".into(),
                width: 4.0,
                fill: Some("#0000ffff".into()),
                radius: None,
                dash: None,
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Highlight {
                points: vec![[50.0, 700.0], [500.0, 700.0]],
                color: "#ffeb3b80".into(),
                width: 20.0,
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Line {
                x1: 50.0,
                y1: 600.0,
                x2: 250.0,
                y2: 650.0,
                stroke: "#00aa00ff".into(),
                width: 3.0,
                arrow_start: false,
                arrow_end: true,
                dash: None,
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Sticky {
                x: 420.0,
                y: 450.0,
                w: 120.0,
                h: 80.0,
                color: "#fff176ff".into(),
                text: "check".into(),
                collapsed: false,
                shape: None,
                text_color: None,
                size: None,
                border: None,
                angle: 0.0,
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Stamp {
                x: 400.0,
                y: 720.0,
                w: 140.0,
                h: 60.0,
                style: StampStyle::Approved,
                text: String::new(),
                date: Some("2026-12-20".into()),
                color: "#e53935ff".into(),
                image_blob: None,
                angle: 0.0,
            },
        )
        .unwrap();
        db.add_annotation(
            p0,
            &AnnotationKind::Text {
                x: 60.0,
                y: 760.0,
                w: 300.0,
                h: 40.0,
                text: "검토 완료 Reviewed".into(),
                font: None,
                size: 14.0,
                color: "#000000ff".into(),
                background: None,
                border: None,
                angle: 0.0,
            },
        )
        .unwrap();
        db.set_page_numbering(
            doc,
            Some(&PageNumbering {
                position: NumberPosition::BottomCenter,
                start: 1,
                format: "- {n} -".into(),
                font_size: 12.0,
                margin: 20.0,
                skip_first: 0,
                color: "#000000ff".into(),
            }),
        )
        .unwrap();
    }
    // Source pixels unchanged: original blob identical.
    assert_eq!(desk.blobs.read(&pages[0].blob).unwrap(), pdf);
    assert_eq!(desk.db.lock().annotations(p0).unwrap().len(), 7);

    let (_, imgs) = render_doc(&desk, doc, AnnotationMode::Flatten, 72.0);
    let im = &imgs[0];
    assert_eq!(im.dimensions(), (595, 842));
    let rgb = |x: u32, y: u32| {
        let p = im.get_pixel(x, y);
        [p[0], p[1], p[2]]
    };
    assert_eq!(rgb(150, 150), [255, 255, 255], "mask covers black box");
    assert_eq!(rgb(50, 50), [0, 0, 0], "outside mask stays black");
    let blue = rgb(350, 540);
    assert!(blue[2] > 200 && blue[0] < 60, "rect fill drawn: {blue:?}");
    let hl = rgb(300, 700);
    assert!(
        hl[0] > 200 && hl[1] > 200 && hl[2] < 200,
        "highlighter visible: {hl:?}"
    );

    // Page numbers and Korean text are real text in the flattened PDF.
    let (pdf_f, _) = render_doc(&desk, doc, AnnotationMode::Flatten, 72.0);
    let t1 = pdf_engine::extract_text(&pdf_f, 1).unwrap();
    assert!(t1.contains("- 2 -"), "page number on page 2: {t1:?}");
    let t0 = pdf_engine::extract_text(&pdf_f, 0).unwrap();
    assert!(t0.contains("Reviewed") && t0.contains("APPROVED"), "{t0:?}");
    if t0.contains("검토") {
        println!("CJK font embedded OK");
    } else {
        eprintln!("NOTE: no CJK TrueType font found; Korean text could not be embedded");
    }

    // Rotate 90° + crop to the top half: output size swaps and content follows.
    {
        let mut db = desk.db.lock();
        db.rotate_pages(&[p0], 90).unwrap();
        db.crop_page(
            p0,
            Some(Rect {
                x: 0.0,
                y: 0.0,
                w: 595.0,
                h: 421.0,
            }),
        )
        .unwrap();
    }
    let (_, imgs) = render_doc(&desk, doc, AnnotationMode::Flatten, 72.0);
    let im = &imgs[0];
    assert_eq!(im.dimensions(), (421, 595), "rotated + cropped size");
    // Display point (150,150) of the source → after 90° CW in a 421-tall crop: (421-150, 150)
    let p = im.get_pixel(421 - 150, 150);
    assert_eq!(
        [p[0], p[1], p[2]],
        [255, 255, 255],
        "mask rotated with page"
    );
    let p = im.get_pixel(421 - 50, 50);
    assert_eq!([p[0], p[1], p[2]], [0, 0, 0]);
    // Page 2 untouched by page-1 edits
    assert_eq!(imgs[1].dimensions(), (595, 842));

    // Editable mode keeps standard annotations (mask still burned in).
    let (pdf_e, imgs_e) = render_doc(&desk, doc, AnnotationMode::Editable, 72.0);
    let s = String::from_utf8_lossy(&pdf_e);
    assert!(s.contains("/Annot"), "annotations present");
    assert!(s.contains("/Stamp") && s.contains("/Ink") && s.contains("/Text"));
    let p = imgs_e[0].get_pixel(421 - 150, 150);
    assert_eq!(
        [p[0], p[1], p[2]],
        [255, 255, 255],
        "mask flattened in editable mode too"
    );

    // Undo restores the previous recipe instantly; export reflects it.
    desk.db.lock().undo().unwrap(); // crop
    desk.db.lock().undo().unwrap(); // rotate
    let (_, imgs) = render_doc(&desk, doc, AnnotationMode::Flatten, 72.0);
    assert_eq!(imgs[0].dimensions(), (595, 842));
}

#[test]
fn pdf_with_intrinsic_rotation_and_image_pages() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    // Source page with its own /Rotate 90: displayed landscape.
    let pdf = pdf_engine::sample_pdf(&[A4], "R", None, 90).unwrap();
    let doc = desk
        .import_bytes(&pdf, "rot.pdf", &ImportOptions::default())
        .unwrap();
    let pg = desk.db.lock().pages(doc).unwrap()[0].clone();
    assert_eq!(
        (pg.width.round(), pg.height.round()),
        (842.0, 595.0),
        "display size honours /Rotate"
    );
    desk.db
        .lock()
        .add_annotation(
            pg.id,
            &AnnotationKind::Rect {
                x: 10.0,
                y: 10.0,
                w: 60.0,
                h: 40.0,
                stroke: "#ff0000ff".into(),
                width: 1.0,
                fill: Some("#ff0000ff".into()),
                radius: None,
                dash: None,
            },
        )
        .unwrap();
    let (_, imgs) = render_doc(&desk, doc, AnnotationMode::Flatten, 72.0);
    assert_eq!(imgs[0].dimensions(), (842, 595));
    let p = imgs[0].get_pixel(40, 30);
    assert!(
        p[0] > 200 && p[1] < 60,
        "annotation drawn where it was placed on the displayed page: {p:?}"
    );

    // PNG image page → PDF page, exported with annotations.
    let mut png = Vec::new();
    image::DynamicImage::ImageRgb8(image::RgbImage::from_pixel(
        400,
        300,
        image::Rgb([0, 128, 0]),
    ))
    .write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png)
    .unwrap();
    let idoc = desk
        .import_bytes(&png, "photo.png", &ImportOptions::default())
        .unwrap();
    let ip = desk.db.lock().pages(idoc).unwrap()[0].clone();
    assert_eq!((ip.width, ip.height), (400.0, 300.0));
    desk.db
        .lock()
        .add_annotation(
            ip.id,
            &AnnotationKind::Mask {
                x: 0.0,
                y: 0.0,
                w: 100.0,
                h: 100.0,
                color: "#ffffffff".into(),
            },
        )
        .unwrap();
    let (_, imgs) = render_doc(&desk, idoc, AnnotationMode::Flatten, 72.0);
    assert_eq!(imgs[0].dimensions(), (400, 300));
    let a = imgs[0].get_pixel(50, 50);
    let b = imgs[0].get_pixel(300, 200);
    assert_eq!([a[0], a[1], a[2]], [255, 255, 255]);
    assert!(b[1] > 100 && b[0] < 30, "image content: {b:?}");
}

#[test]
fn image_export_png_jpeg_tiff() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4, A4], "Img", None, 0).unwrap();
    let doc = desk
        .import_bytes(
            &pdf,
            "img.pdf",
            &ImportOptions {
                name: Some("도면/견적:v1".into()),
                ..Default::default()
            },
        )
        .unwrap();
    for fmt in [ImageFormat::Png, ImageFormat::Jpeg, ImageFormat::Tiff] {
        let out = dir.path().join(format!("out-{}", fmt.ext()));
        let files = desk.export_images(&[doc], &out, fmt, 100.0).unwrap();
        assert_eq!(files.len(), 3);
        assert!(files[0]
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("도면_견적_v1_001"));
        let img = image::open(&files[2]).unwrap();
        assert_eq!(
            img.dimensions(),
            (
                (595.0f64 * 100.0 / 72.0).round() as u32,
                (842.0f64 * 100.0 / 72.0).round() as u32
            )
        );
    }
}

#[test]
fn fdesk_package_roundtrip_and_zip_compat() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(&dir.path().join("a"));
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Pkg", None, 0).unwrap();
    let pdf2 = pdf_engine::sample_pdf(&[A4], "Other", None, 0).unwrap();
    let d1 = desk
        .import_bytes(
            &pdf,
            "契約書.pdf",
            &ImportOptions {
                tags: vec!["계약".into()],
                ..Default::default()
            },
        )
        .unwrap();
    let d2 = desk
        .import_bytes(&pdf2, "other.pdf", &ImportOptions::default())
        .unwrap();
    let binder = {
        let mut db = desk.db.lock();
        let p = db.pages(d1).unwrap();
        db.rotate_pages(&[p[1].id], 180).unwrap();
        db.add_annotation(
            p[0].id,
            &AnnotationKind::Sticky {
                x: 1.0,
                y: 2.0,
                w: 50.0,
                h: 50.0,
                color: "#fff176ff".into(),
                text: "메모".into(),
                collapsed: true,
                shape: None,
                text_color: None,
                size: None,
                border: None,
                angle: 0.0,
            },
        )
        .unwrap();
        db.bind(&[d1, d2], Some("묶음")).unwrap()
    };
    let pkg = dir.path().join("work.fdesk");
    desk.save_package(&[binder], &pkg).unwrap();

    // Renamed to .zip it is an ordinary archive with the untouched original PDFs.
    let zip_path = dir.path().join("work.zip");
    std::fs::copy(&pkg, &zip_path).unwrap();
    let mut zip = zip::ZipArchive::new(std::fs::File::open(&zip_path).unwrap()).unwrap();
    let names: Vec<String> = zip.file_names().map(|n| n.unwrap().to_string()).collect();
    assert!(
        names.contains(&"manifest.json".to_string())
            && names.contains(&"annotations.json".to_string())
    );
    let orig = format!("originals/{}.pdf", sha256_hex(&pdf));
    let mut buf = vec![];
    std::io::Read::read_to_end(&mut zip.by_name(&orig).unwrap(), &mut buf).unwrap();
    assert_eq!(buf, pdf, "original PDF extractable byte-for-byte");

    // Restore into a fresh desk.
    let desk2 = open_desk(&dir.path().join("b"));
    let ids = desk2.restore_package(&pkg, None).unwrap();
    assert_eq!(ids.len(), 1);
    let db = desk2.db.lock();
    let b = db.document(ids[0]).unwrap();
    assert_eq!(
        (b.kind, b.name.as_str(), b.page_count),
        (DocKind::Binder, "묶음", 3)
    );
    let kids = db.binder_children(ids[0]).unwrap();
    assert_eq!(kids[0].tags, vec!["계약".to_string()]);
    let pages = db.pages(ids[0]).unwrap();
    assert_eq!(pages[1].rotation, 180);
    let ann = db.annotations(pages[0].id).unwrap();
    assert!(
        matches!(&ann[0].kind, AnnotationKind::Sticky { text, collapsed: true, .. } if text == "메모")
    );
    assert!(desk2.blobs.verify(&pages[0].blob).unwrap());
    // Restore is one undo step.
    drop(db);
    desk2.db.lock().undo().unwrap();
    assert!(desk2.db.lock().document(ids[0]).is_err());
}

fn drop_file(dir: &std::path::Path, name: &str, bytes: &[u8]) -> Instant {
    let tmp = dir.join(format!("{name}.tmp"));
    std::fs::write(&tmp, bytes).unwrap();
    let t = Instant::now();
    std::fs::rename(&tmp, dir.join(name)).unwrap();
    t
}

#[test]
fn inbox_and_watched_folder_cards_under_half_second() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = Desk::open(
        dir.path().join("desk"),
        DeskOptions {
            start_ingest: true,
            tile_workers: 2,
            ..Default::default()
        },
    )
    .unwrap();
    std::thread::sleep(Duration::from_millis(200)); // watcher up
    let sys = desk.db.lock().system_folders().unwrap();
    // The user is looking at this desk; the UI records it as the print target.
    let current = desk
        .db
        .lock()
        .create_folder(Some(sys.workspace), "현장 업무", FolderKind::User, None)
        .unwrap();
    desk.db
        .lock()
        .set_setting("printer.target_folder", &current.to_string())
        .unwrap();

    // "Print" a 20-page job into the spool with a sidecar title.
    let job = pdf_engine::sample_pdf(&[A4; 20], "Printed", None, 0).unwrap();
    std::fs::write(
        desk.inbox_dir().join("job1.json"),
        r#"{"title":"견적서 인쇄"}"#,
    )
    .unwrap();
    let t0 = drop_file(desk.inbox_dir(), "job1.pdf", &job);
    let ev = desk
        .events
        .wait_for(Duration::from_secs(5), |e| {
            matches!(e, Event::DocumentImported { .. })
        })
        .expect("imported");
    let card = t0.elapsed();
    let Event::DocumentImported {
        doc_id,
        folder_id,
        name,
        source,
        ..
    } = ev
    else {
        unreachable!()
    };
    assert_eq!(
        (folder_id, name.as_str(), source.as_str()),
        (current, "견적서 인쇄", "printer")
    );
    let blob = desk.db.lock().pages(doc_id).unwrap()[0].blob.clone();
    desk.events
        .wait_for(
            Duration::from_secs(5),
            |e| matches!(e, Event::TileReady { level: 0, page: 0, blob: b } if *b == blob),
        )
        .expect("thumb");
    let thumb = t0.elapsed();
    println!("print → desk card record {card:?}, low-res thumbnail {thumb:?}");
    assert!(card < Duration::from_millis(500), "card took {card:?}");
    assert!(
        thumb < Duration::from_millis(500),
        "thumbnail took {thumb:?}"
    );
    assert!(
        !desk.inbox_dir().join("job1.pdf").exists(),
        "spool file consumed"
    );

    // Default: the job is simply a PDF document on the current desk (no binder, no tag).
    {
        let db = desk.db.lock();
        let items = db.list_documents(current).unwrap();
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].id, doc_id);
        assert_eq!(items[0].kind, DocKind::Doc);
        assert!(items[0].tags.is_empty(), "no automatic tag");
        assert!(
            db.list_documents(sys.inbox).unwrap().is_empty(),
            "not in the inbox"
        );
    }

    // Each print job is its own document, even with the old daily-binder setting left on.
    desk.db
        .lock()
        .set_setting("printer.auto_bind", "true")
        .unwrap();
    for (i, title) in ["웹 페이지", "견적서"].iter().enumerate() {
        std::fs::write(
            desk.inbox_dir().join(format!("job{}.json", i + 2)),
            format!(r#"{{"title":"{title}"}}"#),
        )
        .unwrap();
        drop_file(
            desk.inbox_dir(),
            &format!("job{}.pdf", i + 2),
            &pdf_engine::sample_pdf(&[A4; 2], "Web", None, 0).unwrap(),
        );
    }
    let t = Instant::now();
    loop {
        let items = desk.db.lock().list_documents(current).unwrap();
        if items.len() == 3 {
            assert!(items.iter().all(|d| d.kind == DocKind::Doc), "{items:?}");
            assert!(items
                .iter()
                .any(|d| d.name == "웹 페이지" && d.page_count == 2));
            assert!(items
                .iter()
                .any(|d| d.name == "견적서" && d.page_count == 2));
            break;
        }
        assert!(
            t.elapsed() < Duration::from_secs(5),
            "print jobs never appeared: {items:?}"
        );
        std::thread::sleep(Duration::from_millis(20));
    }
    std::thread::sleep(Duration::from_millis(200));
    assert_eq!(
        desk.db.lock().list_documents(current).unwrap().len(),
        3,
        "no binder appears later"
    );

    // Target unusable (trash) or the inbox → the workspace desk, never the inbox.
    for (n, target) in [sys.trash, sys.inbox].into_iter().enumerate() {
        desk.db
            .lock()
            .set_setting("printer.target_folder", &target.to_string())
            .unwrap();
        drop_file(
            desk.inbox_dir(),
            &format!("job{}.pdf", n + 3),
            &pdf_engine::sample_pdf(&[A4], "X", None, 0).unwrap(),
        );
        let t = Instant::now();
        while desk.db.lock().list_documents(sys.workspace).unwrap().len() < n + 1 {
            assert!(
                t.elapsed() < Duration::from_secs(5),
                "fallback to the workspace"
            );
            std::thread::sleep(Duration::from_millis(20));
        }
    }
    assert!(desk.db.lock().list_documents(sys.inbox).unwrap().is_empty());

    // Watched folder with initial tags.
    let watch = dir.path().join("scans");
    std::fs::create_dir_all(&watch).unwrap();
    desk.db
        .lock()
        .add_watched_folder(
            &watch.to_string_lossy(),
            sys.workspace,
            &["현장".into()],
            false,
        )
        .unwrap();
    desk.reload_watches();
    std::thread::sleep(Duration::from_millis(200));
    let t1 = drop_file(
        &watch,
        "site.pdf",
        &pdf_engine::sample_pdf(&[A4], "Site", None, 0).unwrap(),
    );
    let ev = desk
        .events
        .wait_for(
            Duration::from_secs(5),
            |e| matches!(e, Event::DocumentImported { source, .. } if source == "watch"),
        )
        .expect("watched import");
    println!("watched folder → card {:?}", t1.elapsed());
    assert!(t1.elapsed() < Duration::from_millis(500));
    let Event::DocumentImported { doc_id, .. } = ev else {
        unreachable!()
    };
    assert_eq!(
        desk.db.lock().document(doc_id).unwrap().tags,
        vec!["현장".to_string()]
    );
    assert!(
        watch.join("site.pdf").exists(),
        "watched originals are left in place"
    );
    // Not imported twice (the workspace also holds the two print jobs above).
    std::thread::sleep(Duration::from_millis(1800));
    assert_eq!(
        desk.db.lock().list_documents(sys.workspace).unwrap().len(),
        3
    );
    desk.stop_ingest();
}

struct FakeOcr;
impl OcrEngine for FakeOcr {
    fn name(&self) -> &str {
        "fake-ocr"
    }
    fn recognize(&self, img: &image::RgbaImage, _: &str) -> fastdesk_core::Result<String> {
        assert!(img.width() > 1000, "OCR renders at 300 dpi");
        Ok("배관 평면도 Piping layout drawing 第3版".into())
    }
}

#[test]
fn ocr_and_pdf_text_are_searchable() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());

    // 1) PDF text layer (no OCR needed) is indexed automatically after import.
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Invoice", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "a.pdf", &ImportOptions::default())
        .unwrap();
    let t = Instant::now();
    while desk.text_pending() > 0 && t.elapsed() < Duration::from_secs(10) {
        std::thread::sleep(Duration::from_millis(10));
    }
    let hits = desk.db.lock().search("Invoice 2", 10).unwrap();
    assert!(
        hits.iter()
            .any(|h| h.doc_id == doc && h.page_index == Some(1) && h.field == "ocr"),
        "{hits:?}"
    );

    // 2) Scanned image page → OCR engine → FTS5 (Korean + English + Japanese).
    let mut png = Vec::new();
    image::DynamicImage::ImageRgb8(image::RgbImage::from_pixel(
        2480,
        3508,
        image::Rgb([250, 250, 250]),
    ))
    .write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png)
    .unwrap();
    let scan = desk
        .import_bytes(&png, "scan.png", &ImportOptions::default())
        .unwrap();
    let page = desk.db.lock().pages(scan).unwrap()[0].clone();
    struct Src(Arc<Desk>);
    impl SourceProvider for Src {
        fn source(&self, b: &str) -> fastdesk_core::Result<(SourceKind, Arc<Vec<u8>>)> {
            Ok((
                self.0.db.lock().blob_kind(b)?,
                Arc::new(self.0.blobs.read(b)?),
            ))
        }
        fn page_size(&self, b: &str, p: u32) -> fastdesk_core::Result<(f64, f64)> {
            Ok(self.0.db.lock().blob_pages(b)?[p as usize])
        }
    }
    let worker = TextWorker::start(
        desk.db.clone(),
        Arc::new(Src(desk.clone())),
        Some(Arc::new(FakeOcr)),
        Arc::new(parking_lot::Mutex::new("kor+eng".into())),
        desk.events.clone(),
    );
    worker.submit(TextJob {
        page_id: page.id,
        blob: page.blob.clone(),
        src_index: 0,
        kind: SourceKind::Image,
        force_ocr: true,
        ocr: true,
    });
    drop(worker); // joins after finishing the queue
    let db = desk.db.lock();
    for q in ["평면도", "배관", "piping LAYOUT", "第3版"] {
        let t = Instant::now();
        let hits = db.search(q, 10).unwrap();
        println!("search {q:?}: {} hit(s) in {:?}", hits.len(), t.elapsed());
        assert!(
            hits.iter().any(|h| h.doc_id == scan),
            "query {q:?} → {hits:?}"
        );
    }
    assert_eq!(db.page_text(page.id).unwrap().unwrap().0, "fake-ocr");
}

#[test]
fn real_tesseract_if_installed() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let Some(t) = fastdesk_core::ocr_engine::TesseractCli::detect(None, dir.path().to_path_buf())
    else {
        eprintln!("SKIPPED: tesseract not installed");
        return;
    };
    let pdf = pdf_engine::sample_pdf(&[A4], "HELLO", None, 0).unwrap();
    let img = pdf_engine::render_page(&pdf, SourceKind::Pdf, 0, 300.0 / 72.0).unwrap();
    let text = t.recognize(&img, "eng").unwrap();
    assert!(text.to_uppercase().contains("HELLO"), "{text:?}");
}

#[test]
fn print_to_fastdesk_makes_one_pdf_on_the_desk_with_overlays_burned_in() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let ws = desk.db.lock().system_folders().unwrap().workspace;
    let a_pdf = pdf_engine::sample_pdf(&[A4, A4], "A", None, 0).unwrap();
    let b_pdf = pdf_engine::sample_pdf(&[A4], "B", None, 0).unwrap();
    let a = desk
        .import_bytes(&a_pdf, "견적서.pdf", &ImportOptions::default())
        .unwrap();
    let b = desk
        .import_bytes(&b_pdf, "도면.pdf", &ImportOptions::default())
        .unwrap();
    let binder = {
        let mut db = desk.db.lock();
        let p = db.pages(a).unwrap();
        db.add_annotation(
            p[0].id,
            &AnnotationKind::Mask {
                x: 100.0,
                y: 100.0,
                w: 100.0,
                h: 100.0,
                color: "#ffffffff".into(),
            },
        )
        .unwrap();
        let bp = db.pages(b).unwrap()[0].id;
        db.rotate_pages(&[bp], 90).unwrap();
        let binder = db.bind(&[a, b], Some("묶음")).unwrap();
        db.set_page_numbering(
            binder,
            Some(&PageNumbering {
                position: NumberPosition::BottomCenter,
                start: 1,
                format: "{n}".into(),
                font_size: 10.0,
                margin: 20.0,
                skip_first: 0,
                color: "#000000ff".into(),
            }),
        )
        .unwrap();
        binder
    };
    let before = desk.db.lock().list_documents(ws).unwrap().len();

    let t = Instant::now();
    let printed = desk.print_to_desk(binder, None).unwrap();
    println!("print to FastDesk (binder, 3 pages): {:?}", t.elapsed());

    let db = desk.db.lock();
    let p = db.document(printed).unwrap();
    // One PDF document on the current desk, next to the original — no print binder, no tag.
    assert_eq!(
        (p.kind, p.folder_id, p.page_count),
        (DocKind::Doc, Some(ws), 3)
    );
    assert_eq!(p.name, "묶음");
    assert!(p.tags.is_empty(), "no 'print' tag");
    let src = db.document(binder).unwrap();
    assert_eq!((p.x, p.y), (src.x + 40.0, src.y + 40.0));
    assert_eq!(
        db.list_documents(ws).unwrap().len(),
        before + 1,
        "lands on the current desk"
    );
    let pages = db.pages(printed).unwrap();
    assert!(
        pages.iter().all(|pg| pg.rotation == 0 && pg.crop.is_none()),
        "rotation baked into the print"
    );
    assert!(
        pages
            .iter()
            .all(|pg| db.annotations(pg.id).unwrap().is_empty()),
        "overlays are flattened, not copied"
    );
    assert_eq!(
        (pages[2].width.round(), pages[2].height.round()),
        (842.0, 595.0),
        "rotated page prints landscape"
    );
    let blob = pages[0].blob.clone();
    drop(db);

    // Burned-in content: mask is white, page number is text.
    let printed_pdf = desk.blobs.read(&blob).unwrap();
    let img = &pdf_engine::render_pdf_pages(&printed_pdf, 72.0).unwrap()[0];
    let px = img.get_pixel(150, 150);
    assert_eq!([px[0], px[1], px[2]], [255, 255, 255]);
    assert!(
        pdf_engine::extract_text(&printed_pdf, 2)
            .unwrap()
            .contains('3'),
        "binder-wide page number printed"
    );
    // Originals untouched.
    assert_eq!(
        desk.blobs
            .read(&desk.db.lock().pages(a).unwrap()[0].blob)
            .unwrap(),
        a_pdf
    );

    // A single document prints as its own PDF; printing is one undo step.
    let c_pdf = pdf_engine::sample_pdf(&[A4], "C", None, 0).unwrap();
    let c = desk
        .import_bytes(&c_pdf, "메모.pdf", &ImportOptions::default())
        .unwrap();
    let pc = desk.print_to_desk(c, None).unwrap();
    assert_ne!(pc, printed);
    assert_eq!(desk.db.lock().document(pc).unwrap().name, "메모");
    desk.db.lock().undo().unwrap(); // removes only the last print
    assert!(desk.db.lock().document(pc).is_err());
    assert!(desk.db.lock().document(printed).is_ok());
    desk.db.lock().undo().unwrap(); // import of 메모
    desk.db.lock().undo().unwrap();
    assert!(
        desk.db.lock().document(printed).is_err(),
        "printing is one undo step"
    );
    assert_eq!(desk.db.lock().list_documents(ws).unwrap().len(), before);
}

#[test]
fn mixed_paper_sizes_survive_bind_merge_print_and_export() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    const A3_LANDSCAPE: (f64, f64) = (1191.0, 842.0);
    const LETTER: (f64, f64) = (612.0, 792.0);
    const B5: (f64, f64) = (516.0, 729.0);
    // One source PDF already mixes sizes; a second document adds another size.
    let mixed = pdf_engine::sample_pdf(&[A4, A3_LANDSCAPE, LETTER], "Mixed", None, 0).unwrap();
    let small = pdf_engine::sample_pdf(&[B5], "Small", None, 0).unwrap();
    let a = desk
        .import_bytes(&mixed, "mixed.pdf", &ImportOptions::default())
        .unwrap();
    let b = desk
        .import_bytes(&small, "b5.pdf", &ImportOptions::default())
        .unwrap();
    let expected = vec![A4, A3_LANDSCAPE, LETTER, B5];
    let sizes = |pdf: &[u8]| -> Vec<(f64, f64)> {
        pdf_engine::render_pdf_pages(pdf, 72.0)
            .unwrap()
            .iter()
            .map(|i| (i.width() as f64, i.height() as f64))
            .collect()
    };
    let round = |v: Vec<(f64, f64)>| -> Vec<(f64, f64)> {
        v.into_iter().map(|(w, h)| (w.round(), h.round())).collect()
    };

    // Bind (binder) → each page keeps its own paper size.
    let binder = desk.db.lock().bind(&[a, b], Some("혼합 용지")).unwrap();
    let recipe: Vec<(f64, f64)> = desk
        .db
        .lock()
        .pages(binder)
        .unwrap()
        .iter()
        .map(|p| (p.width, p.height))
        .collect();
    assert_eq!(round(recipe), expected);

    // Export PDF and Print to FastDesk → same sizes page by page.
    assert_eq!(
        sizes(
            &desk
                .export_pdf_bytes(&[binder], AnnotationMode::Flatten)
                .unwrap()
        ),
        expected,
        "export"
    );
    let printed = desk.print_to_desk(binder, None).unwrap();
    let blob = desk.db.lock().pages(printed).unwrap()[0].blob.clone();
    assert_eq!(
        sizes(&desk.blobs.read(&blob).unwrap()),
        expected,
        "print to FastDesk"
    );
    let printed_recipe: Vec<(f64, f64)> = desk
        .db
        .lock()
        .pages(printed)
        .unwrap()
        .iter()
        .map(|p| (p.width, p.height))
        .collect();
    assert_eq!(round(printed_recipe), expected);

    // Merge into one document → still mixed, then print/export again.
    desk.db.lock().unbind(binder).unwrap();
    let merged = desk.db.lock().merge(&[a, b], Some("합침")).unwrap();
    assert_eq!(
        sizes(
            &desk
                .export_pdf_bytes(&[merged], AnnotationMode::Flatten)
                .unwrap()
        ),
        expected,
        "merged export"
    );
    let pm = desk.print_to_desk(merged, None).unwrap();
    let blob = desk
        .db
        .lock()
        .pages(pm)
        .unwrap()
        .last()
        .unwrap()
        .blob
        .clone();
    assert_eq!(
        sizes(&desk.blobs.read(&blob).unwrap()),
        expected,
        "merged print"
    );
}

#[test]
fn editable_pdf_drag_out_and_back_restores_annotations() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(&dir.path().join("desk"));
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Hybrid", None, 0).unwrap();
    let d = desk
        .import_bytes(&pdf, "hybrid.pdf", &ImportOptions::default())
        .unwrap();
    {
        let mut db = desk.db.lock();
        let p = db.pages(d).unwrap();
        db.add_annotation(
            p[0].id,
            &AnnotationKind::Rect {
                x: 10.0,
                y: 10.0,
                w: 100.0,
                h: 60.0,
                stroke: "#0a84ffff".into(),
                width: 2.0,
                fill: Some("#ffcc0040".into()),
                radius: Some(8.0),
                dash: Some("dash".into()),
            },
        )
        .unwrap();
    }
    let out = dir.path().join("out.pdf");
    desk.export_pdf_editable_package(&[d], &out).unwrap();
    // Still a normal PDF with two pages …
    let bytes = std::fs::read(&out).unwrap();
    assert_eq!(pdf_engine::probe(&bytes, false).unwrap().pages.len(), 2);
    // … and importing it brings the editable recipe back (annotation is not burned in).
    let back = desk.import_file(&out, &ImportOptions::default()).unwrap();
    assert_ne!(back, d);
    let db = desk.db.lock();
    let pages = db.pages(back).unwrap();
    assert_eq!(pages.len(), 2);
    let anns = db.annotations(pages[0].id).unwrap();
    assert_eq!(anns.len(), 1);
    assert!(
        matches!(&anns[0].kind, AnnotationKind::Rect { dash: Some(s), radius: Some(_), .. } if s == "dash")
    );
    // the page source is the original PDF, not the flattened export
    assert_eq!(pages[0].blob, db.pages(d).unwrap()[0].blob);
}

#[test]
fn editable_pdf_of_a_binder_comes_back_as_a_binder() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(&dir.path().join("desk"));
    let a = pdf_engine::sample_pdf(&[A4], "A", None, 0).unwrap();
    let b = pdf_engine::sample_pdf(&[A4, A4], "B", None, 0).unwrap();
    let da = desk
        .import_bytes(&a, "a.pdf", &ImportOptions::default())
        .unwrap();
    let db_ = desk
        .import_bytes(&b, "b.pdf", &ImportOptions::default())
        .unwrap();
    let binder = desk.db.lock().bind(&[da, db_], Some("묶음")).unwrap();
    let out = dir.path().join("binder.pdf");
    desk.export_pdf_editable_package(&[binder], &out).unwrap();
    let back = desk.import_file(&out, &ImportOptions::default()).unwrap();
    let db = desk.db.lock();
    let doc = db.document(back).unwrap();
    assert_eq!(doc.kind, DocKind::Binder, "binder must stay a binder");
    assert_eq!(doc.name, "묶음");
    assert_eq!(db.binder_children(back).unwrap().len(), 2);
    assert_eq!(db.pages(back).unwrap().len(), 3);
}

#[test]
fn blank_document_has_the_chosen_paper_size() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(&dir.path().join("desk"));
    let ws = desk.db.lock().system_folders().unwrap().workspace;
    // A3 landscape, 3 pages, at a given spot
    let id = desk
        .create_blank(
            "빈 문서",
            (1190.55, 841.89),
            3,
            &ImportOptions {
                folder: Some(ws),
                pos: Some((300.0, 120.0)),
                ..Default::default()
            },
        )
        .unwrap();
    let db = desk.db.lock();
    let d = db.document(id).unwrap();
    assert_eq!(
        (d.name.as_str(), d.page_count, d.x, d.y),
        ("빈 문서", 3, 300.0, 120.0)
    );
    let p = db.pages(id).unwrap();
    assert!((p[0].width - 1190.55).abs() < 0.5 && (p[0].height - 841.89).abs() < 0.5);
    drop(db);
    assert!(desk
        .create_blank("x", (1.0, 1.0), 1, &ImportOptions::default())
        .is_err());
}

#[test]
fn stamp_library_images_survive_garbage_collection() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let kept = desk
        .blobs
        .put_bytes(b"stamp image kept by the library")
        .unwrap()
        .sha256;
    let loose = desk
        .blobs
        .put_bytes(b"an image nobody uses")
        .unwrap()
        .sha256;
    desk.db
        .lock()
        .set_setting(
            "stamps.library",
            &format!(r#"[{{"id":"a","name":"내 도장","blob":"{kept}","w":120,"h":120}}]"#),
        )
        .unwrap();
    desk.collect_garbage().unwrap();
    assert!(
        desk.blobs.contains(&kept),
        "a library stamp keeps its image"
    );
    assert!(
        !desk.blobs.contains(&loose),
        "unused images are still collected"
    );
}

#[test]
fn a_region_of_a_page_renders_as_displayed() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4], "Region", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "region.pdf", &ImportOptions::default())
        .unwrap();
    let page = desk.db.lock().pages(doc).unwrap()[0].id;
    // a red mask in the top-left corner of the region, as an annotation
    desk.db
        .lock()
        .add_annotation(
            page,
            &AnnotationKind::Mask {
                x: 100.0,
                y: 100.0,
                w: 50.0,
                h: 50.0,
                color: "#ff0000".into(),
            },
        )
        .unwrap();
    let out = dir.path().join("region.png");
    let (w, h) = desk
        .render_region_png(page, 144.0, (100.0, 100.0, 200.0, 100.0), &out)
        .unwrap();
    assert_eq!((w, h), (400, 200), "2 px per point at 144 dpi");
    let img = image::open(&out).unwrap().to_rgba8();
    assert_eq!(img.dimensions(), (400, 200));
    let inside = img.get_pixel(40, 40);
    assert!(
        inside[0] > 200 && inside[1] < 60 && inside[2] < 60,
        "the mask is in the copy: {inside:?}"
    );
    let outside = img.get_pixel(300, 150);
    assert!(
        !(outside[0] > 200 && outside[1] < 60 && outside[2] < 60),
        "the rest of the region is the page: {outside:?}"
    );
    // a region running off the page is clipped to it
    let (w2, _) = desk
        .render_region_png(page, 72.0, (500.0, 10.0, 300.0, 20.0), &out)
        .unwrap();
    assert_eq!(w2, 95);
}

#[test]
fn pages_render_for_printing_as_displayed() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4, A4], "Print", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "print.pdf", &ImportOptions::default())
        .unwrap();
    let pages = desk.db.lock().pages(doc).unwrap();
    desk.db
        .lock()
        .add_annotation(
            pages[2].id,
            &AnnotationKind::Mask {
                x: 0.0,
                y: 0.0,
                w: 72.0,
                h: 72.0,
                color: "#ff0000".into(),
            },
        )
        .unwrap();
    let out = desk
        .render_pages_png(
            doc,
            &[(pages[2].id, 72.0), (pages[0].id, 144.0)],
            &dir.path().join("print"),
        )
        .unwrap();
    assert_eq!(out.len(), 2, "only the asked pages, in the asked order");
    let a4 = (A4.0.round() as u32, A4.1.round() as u32);
    assert_eq!((out[0].1, out[0].2), a4, "72 dpi = 1 px per point");
    assert_eq!(
        (out[1].1, out[1].2),
        (a4.0 * 2, a4.1 * 2),
        "each page at its own dpi"
    );
    let img = image::open(&out[0].0).unwrap().to_rgba8();
    let px = img.get_pixel(30, 30);
    assert!(
        px[0] > 200 && px[1] < 60 && px[2] < 60,
        "annotations are printed: {px:?}"
    );
    let other = desk
        .import_bytes(&pdf, "other.pdf", &ImportOptions::default())
        .unwrap();
    assert!(
        desk.render_pages_png(other, &[(pages[0].id, 72.0)], dir.path())
            .is_err(),
        "a page of another document is refused"
    );
}

#[test]
fn any_folder_on_this_pc_lists_folders_first() {
    let dir = tempfile::tempdir().unwrap();
    std::fs::create_dir(dir.path().join("도면 10")).unwrap();
    std::fs::create_dir(dir.path().join("도면 9")).unwrap();
    std::fs::write(dir.path().join("a.pdf"), b"%PDF").unwrap();
    std::fs::write(dir.path().join("b.txt"), b"x").unwrap();
    let v = fastdesk_core::desk::list_dir(dir.path()).unwrap();
    let names: Vec<_> = v
        .iter()
        .map(|e| (e.name.as_str(), e.is_dir, e.supported))
        .collect();
    assert_eq!(
        names,
        [
            ("도면 9", true, false),
            ("도면 10", true, false),
            ("a.pdf", false, true),
            ("b.txt", false, false)
        ]
    );
    assert!(fastdesk_core::desk::list_dir(&dir.path().join("없음")).is_err());
}

#[test]
fn a_pc_file_opens_for_viewing_without_landing_on_a_desk() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let file = dir.path().join("보기.pdf");
    std::fs::write(
        &file,
        pdf_engine::sample_pdf(&[A4, A4], "View", None, 0).unwrap(),
    )
    .unwrap();
    let sys = desk.db.lock().system_folders().unwrap();
    let undo_before = desk.db.lock().history().unwrap().0;
    let a = desk.open_for_viewing(&file).unwrap();
    let b = desk.open_for_viewing(&file).unwrap();
    assert_eq!(desk.db.lock().pages(a).unwrap().len(), 2);
    assert!(desk
        .db
        .lock()
        .list_documents(sys.workspace)
        .unwrap()
        .is_empty());
    assert!(desk.db.lock().list_documents(sys.inbox).unwrap().is_empty());
    assert_eq!(
        desk.db.lock().history().unwrap().0,
        undo_before,
        "outside undo"
    );
    assert_eq!(desk.close_viewing(Some(&[a])).unwrap(), 1);
    assert!(desk.db.lock().document(a).is_err());
    assert!(
        desk.db.lock().document(b).is_ok(),
        "only the closed one goes"
    );
    // a real document is never removed by close_viewing
    let kept = desk
        .import_bytes(
            &std::fs::read(&file).unwrap(),
            "kept.pdf",
            &ImportOptions::default(),
        )
        .unwrap();
    assert_eq!(desk.close_viewing(Some(&[kept])).unwrap(), 0);
    assert_eq!(
        desk.close_viewing(None).unwrap(),
        1,
        "leftovers after a crash"
    );
    assert!(desk.db.lock().document(kept).is_ok());
}

#[test]
fn ocr_library_lists_recognized_documents_only() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4, A4], "OCR", None, 0).unwrap();
    let scan = desk
        .import_bytes(&pdf, "스캔.pdf", &ImportOptions::default())
        .unwrap();
    let plain = desk
        .import_bytes(&pdf, "텍스트.pdf", &ImportOptions::default())
        .unwrap();
    let gone = desk
        .import_bytes(&pdf, "버림.pdf", &ImportOptions::default())
        .unwrap();
    // let the background text extraction finish first (it writes the PDFs' own text layer)
    let t = Instant::now();
    while desk.status().text_pending > 0 && t.elapsed() < Duration::from_secs(10) {
        std::thread::sleep(Duration::from_millis(20));
    }
    std::thread::sleep(Duration::from_millis(100));
    let db = desk.db.lock();
    let sp = db.pages(scan).unwrap();
    db.set_page_text(sp[2].id, "windows-ocr", Some("ko"), "셋째 쪽 견적")
        .unwrap();
    db.set_page_text(sp[0].id, "windows-ocr", Some("ko"), "첫 쪽")
        .unwrap();
    db.set_page_text(sp[1].id, "windows-ocr", None, "   ")
        .unwrap();
    // a PDF's own text layer is not OCR
    db.set_page_text(db.pages(plain).unwrap()[0].id, "pdf", None, "layer")
        .unwrap();
    db.set_page_text(db.pages(gone).unwrap()[0].id, "tesseract", None, "x")
        .unwrap();
    drop(db);
    desk.db.lock().trash(&[gone]).unwrap();
    let lib = desk.db.lock().ocr_library().unwrap();
    assert_eq!(lib.len(), 1, "{lib:?}");
    assert_eq!(lib[0].doc_id, scan);
    assert_eq!((lib[0].pages_with_text, lib[0].page_count), (2, 3));
    let text = desk.db.lock().document_text(scan).unwrap();
    let pages: Vec<_> = text.iter().map(|t| (t.page, t.text.as_str())).collect();
    assert_eq!(pages, [(1, "첫 쪽"), (3, "셋째 쪽 견적")]);
}

#[test]
fn unbound_pages_turn_so_their_text_reads_upright() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    for (rot, want) in [(90, 270), (180, 180), (270, 90)] {
        let pdf = pdf_engine::sample_pdf(&[A4, A4], "Upright direction test", None, rot).unwrap();
        let doc = desk
            .import_bytes(&pdf, "upright.pdf", &ImportOptions::default())
            .unwrap();
        let r = desk.upright_pages(&[doc]).unwrap();
        assert_eq!(r.rotated, 1, "/Rotate {rot}: only the turned page");
        assert!(r.unknown.is_empty());
        let pages = desk.db.lock().pages(doc).unwrap();
        assert_eq!(
            (pages[0].rotation, pages[1].rotation),
            (want, 0),
            "/Rotate {rot}"
        );
        // already upright: nothing more to do, and one undo puts it back
        assert_eq!(desk.upright_pages(&[doc]).unwrap().rotated, 0);
        desk.db.lock().undo().unwrap();
        assert_eq!(desk.db.lock().pages(doc).unwrap()[0].rotation, 0);
    }
    // a picture has no text layer: left for OCR to decide
    let png = {
        let mut b = std::io::Cursor::new(vec![]);
        image::RgbaImage::new(40, 60)
            .write_to(&mut b, image::ImageFormat::Png)
            .unwrap();
        b.into_inner()
    };
    let img = desk
        .import_bytes(&png, "scan.png", &ImportOptions::default())
        .unwrap();
    let r = desk.upright_pages(&[img]).unwrap();
    assert_eq!((r.rotated, r.unknown.len()), (0, 1));
}

#[test]
fn a_document_prints_onto_other_paper_scaled_and_upright() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    // portrait A4, landscape A4, and a portrait A4 the user turned to landscape
    let pdf = pdf_engine::sample_pdf(&[A4, (842.0, 595.0), A4], "Paper", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "paper.pdf", &ImportOptions::default())
        .unwrap();
    let pages = desk.db.lock().pages(doc).unwrap();
    desk.db
        .lock()
        .add_annotation(
            pages[0].id,
            &AnnotationKind::Mask {
                x: 100.0,
                y: 100.0,
                w: 50.0,
                h: 50.0,
                color: "#ff0000".into(),
            },
        )
        .unwrap();
    desk.db.lock().rotate_pages(&[pages[2].id], 90).unwrap();
    let (s, l) = (841.89, 1190.55); // A3
                                    // every turn the user can give, and a PDF page that carries its own /Rotate, look the same on A3
    let turned = desk
        .import_bytes(
            &pdf_engine::sample_pdf(&[A4, A4, A4, (842.0, 595.0)], "Turned", None, 90).unwrap(),
            "turned.pdf",
            &ImportOptions::default(),
        )
        .unwrap();
    let tp = desk.db.lock().pages(turned).unwrap();
    desk.db.lock().rotate_pages(&[tp[1].id], 180).unwrap();
    desk.db.lock().rotate_pages(&[tp[2].id], 270).unwrap();
    desk.db.lock().rotate_pages(&[tp[3].id], 90).unwrap();
    let t3 = desk
        .print_to_desk_on(turned, None, Some((s, l, "A3")))
        .unwrap();
    let tp = desk.db.lock().pages(turned).unwrap();
    let t3p = desk.db.lock().pages(t3).unwrap();
    for (o, n) in tp.iter().zip(&t3p) {
        let (po, pn) = (dir.path().join("to.png"), dir.path().join("tn.png"));
        desk.render_page_png_annotated(o.id, 36.0, &po).unwrap();
        desk.render_page_png_annotated(n.id, 36.0 / 1.41395, &pn)
            .unwrap();
        let a = image::open(&po).unwrap().to_luma8();
        let b = image::open(&pn).unwrap().to_luma8();
        assert!(
            (a.width() as i64 - b.width() as i64).abs() <= 2
                && (a.height() as i64 - b.height() as i64).abs() <= 2,
            "turned page {} keeps its shape: {:?} vs {:?}",
            o.ord,
            a.dimensions(),
            b.dimensions()
        );
        let b = image::imageops::resize(
            &b,
            a.width(),
            a.height(),
            image::imageops::FilterType::Triangle,
        );
        let diff: f64 = a
            .pixels()
            .zip(b.pixels())
            .map(|(x, y)| (x[0] as f64 - y[0] as f64).abs())
            .sum::<f64>()
            / (a.width() * a.height()) as f64;
        assert!(
            diff < 12.0,
            "turned page {} (rotation {}) looks different on A3: {diff}",
            o.ord,
            o.rotation
        );
    }
    let a3 = desk
        .print_to_desk_on(doc, None, Some((s, l, "A3")))
        .unwrap();
    let copy = desk.db.lock().document(a3).unwrap();
    assert_eq!(copy.name, "paper (A3)");
    let out = desk.db.lock().pages(a3).unwrap();
    let size = |p: &fastdesk_core::model::Page| {
        let (w, h) = if p.rotation % 180 == 0 {
            (p.width, p.height)
        } else {
            (p.height, p.width)
        };
        ((w).round(), (h).round())
    };
    assert_eq!(
        size(&out[0]),
        (s.round(), l.round()),
        "portrait A4 → portrait A3"
    );
    assert_eq!(
        size(&out[1]),
        (l.round(), s.round()),
        "landscape A4 → landscape A3"
    );
    assert_eq!(
        size(&out[2]),
        (l.round(), s.round()),
        "turned page stays landscape"
    );
    // the mask moved and grew with the page (×1.414)
    let png = dir.path().join("a3.png");
    desk.render_page_png_annotated(out[0].id, 72.0, &png)
        .unwrap();
    let img = image::open(&png).unwrap().to_rgba8();
    let red = |x: u32, y: u32| {
        let p = img.get_pixel(x, y);
        p[0] > 200 && p[1] < 60 && p[2] < 60
    };
    assert!(red(176, 176), "mask centre 125 pt × 1.414");
    assert!(
        red(205, 205) && !red(220, 220),
        "mask edge 150 pt × 1.414 ≈ 212"
    );
    // every page looks the same as before, only larger (orientation and content right)
    for (o, n) in pages.iter().zip(&out) {
        let (po, pn) = (dir.path().join("o.png"), dir.path().join("n.png"));
        desk.render_page_png_annotated(o.id, 36.0, &po).unwrap();
        let (w, h) = desk
            .render_page_png_annotated(n.id, 36.0 / 1.41395, &pn)
            .unwrap();
        let a = image::open(&po).unwrap().to_luma8();
        let b = image::imageops::resize(
            &image::open(&pn).unwrap().to_luma8(),
            a.width(),
            a.height(),
            image::imageops::FilterType::Triangle,
        );
        let diff: f64 = a
            .pixels()
            .zip(b.pixels())
            .map(|(x, y)| (x[0] as f64 - y[0] as f64).abs())
            .sum::<f64>()
            / (a.width() * a.height()) as f64;
        assert!(
            diff < 12.0,
            "page {} looks different after A3 ({w}×{h}): mean diff {diff}",
            o.ord
        );
    }
    // and back to A4
    let a4 = desk
        .print_to_desk_on(a3, None, Some((595.28, 841.89, "A4")))
        .unwrap();
    let back = desk.db.lock().pages(a4).unwrap();
    assert_eq!(size(&back[0]), (595.0, 842.0));
}

#[test]
fn a_printout_arrives_upright_when_asked() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4, A4], "Upright direction test", None, 90).unwrap();
    let up = desk
        .import_bytes(
            &pdf,
            "job.pdf",
            &ImportOptions {
                upright: true,
                ..Default::default()
            },
        )
        .unwrap();
    let pages = desk.db.lock().pages(up).unwrap();
    assert_eq!(
        (pages[0].rotation, pages[1].rotation),
        (270, 0),
        "turned while created"
    );
    // one undo removes the printout altogether
    desk.db.lock().undo().unwrap();
    assert!(desk.db.lock().document(up).is_err());
    // without the switch the page stays as printed
    let plain = desk
        .import_bytes(&pdf, "job.pdf", &ImportOptions::default())
        .unwrap();
    assert_eq!(desk.db.lock().pages(plain).unwrap()[0].rotation, 0);
}

#[test]
fn a_turned_stamp_prints_turned() {
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4], "Stamp", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "stamp.pdf", &ImportOptions::default())
        .unwrap();
    let page = desk.db.lock().pages(doc).unwrap()[0].id;
    let red_box = |angle: f64| {
        let id = desk
            .db
            .lock()
            .add_annotation(
                page,
                &AnnotationKind::Stamp {
                    x: 200.0,
                    y: 100.0,
                    w: 160.0,
                    h: 40.0,
                    style: StampStyle::Approved,
                    text: String::new(),
                    date: None,
                    color: "#ff0000ff".into(),
                    image_blob: None,
                    angle,
                },
            )
            .unwrap();
        let png = dir.path().join("s.png");
        desk.render_page_png_annotated(page, 72.0, &png).unwrap();
        desk.db.lock().delete_annotations(&[id]).unwrap();
        let img = image::open(&png).unwrap().to_rgba8();
        let (mut x0, mut y0, mut x1, mut y1) = (u32::MAX, u32::MAX, 0, 0);
        for (x, y, p) in img.enumerate_pixels() {
            if p[0] > 200 && p[1] < 80 && p[2] < 80 {
                (x0, y0, x1, y1) = (x0.min(x), y0.min(y), x1.max(x), y1.max(y));
            }
        }
        (x1 - x0, y1 - y0, (x0 + x1) / 2, (y0 + y1) / 2)
    };
    let (w, h, cx, cy) = red_box(0.0);
    assert!(w > 3 * h, "upright stamp is wide: {w}×{h}");
    let (w2, h2, cx2, cy2) = red_box(90.0);
    assert!(h2 > 3 * w2, "turned 90° it stands up: {w2}×{h2}");
    assert!(
        cx.abs_diff(cx2) <= 3 && cy.abs_diff(cy2) <= 3,
        "turned about its centre"
    );
    let (w3, h3, ..) = red_box(45.0);
    assert!(w3 < w && h3 > h * 2, "45° in between: {w3}×{h3}");
}

#[test]
fn turned_text_and_chosen_fonts_print() {
    require_pdfium!();
    let dir = tempfile::tempdir().unwrap();
    let desk = open_desk(dir.path());
    let pdf = pdf_engine::sample_pdf(&[A4], "Text", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "text.pdf", &ImportOptions::default())
        .unwrap();
    let page = desk.db.lock().pages(doc).unwrap()[0].id;
    // a red box behind turned text: it stands up
    let id = desk
        .db
        .lock()
        .add_annotation(
            page,
            &AnnotationKind::Text {
                x: 200.0,
                y: 100.0,
                w: 160.0,
                h: 40.0,
                text: "Turned".into(),
                font: None,
                size: 12.0,
                color: "#000000ff".into(),
                background: Some("#ff0000ff".into()),
                border: None,
                angle: 90.0,
            },
        )
        .unwrap();
    let png = dir.path().join("t.png");
    desk.render_page_png_annotated(page, 72.0, &png).unwrap();
    let img = image::open(&png).unwrap().to_rgba8();
    let (mut x0, mut y0, mut x1, mut y1) = (u32::MAX, u32::MAX, 0, 0);
    for (x, y, p) in img.enumerate_pixels() {
        if p[0] > 200 && p[1] < 80 && p[2] < 80 {
            (x0, y0, x1, y1) = (x0.min(x), y0.min(y), x1.max(x), y1.max(y));
        }
    }
    assert!(
        y1 - y0 > 3 * (x1 - x0),
        "turned 90°: {}×{}",
        x1 - x0,
        y1 - y0
    );
    desk.db.lock().delete_annotations(&[id]).unwrap();
    // a chosen font is embedded (found by family name in the font folder)
    if std::path::Path::new("/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf").exists() {
        std::env::set_var("FASTDESK_FONT_DIR", "/usr/share/fonts/truetype/dejavu");
        desk.db
            .lock()
            .add_annotation(
                page,
                &AnnotationKind::Text {
                    x: 100.0,
                    y: 100.0,
                    w: 200.0,
                    h: 30.0,
                    text: "Serif text".into(),
                    font: Some("DejaVu Serif".into()),
                    size: 14.0,
                    color: "#000000ff".into(),
                    background: None,
                    border: None,
                    angle: 0.0,
                },
            )
            .unwrap();
        let out = dir.path().join("font.pdf");
        desk.export_pdf(&[doc], &out, AnnotationMode::Flatten)
            .unwrap();
        let bytes = std::fs::read(&out).unwrap();
        assert!(
            bytes.windows(11).any(|w| w == b"DejaVuSerif"),
            "the chosen font is embedded"
        );
    }
}
