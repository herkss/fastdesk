//! Renders a page with every annotation type to PNG + PDF (visual check).
use fastdesk_core::model::*;
use fastdesk_core::pdf_engine::{self, AnnotationMode};
use fastdesk_core::{Desk, DeskOptions, ImportOptions};
fn main() {
    let out = std::path::PathBuf::from(std::env::args().nth(1).expect("out dir"));
    let desk = Desk::open(out.join("desk"), DeskOptions::default()).unwrap();
    let pdf = pdf_engine::sample_pdf(&[(595.0, 842.0)], "Sample", None, 0).unwrap();
    let doc = desk
        .import_bytes(&pdf, "demo.pdf", &ImportOptions::default())
        .unwrap();
    let p = desk.db.lock().pages(doc).unwrap()[0].id;
    let mut db = desk.db.lock();
    let add = |db: &mut fastdesk_core::recipe_db::RecipeDb, a: AnnotationKind| {
        db.add_annotation(p, &a).unwrap();
    };
    add(
        &mut db,
        AnnotationKind::Mask {
            x: 30.0,
            y: 180.0,
            w: 200.0,
            h: 40.0,
            color: "#ffffffff".into(),
        },
    );
    add(
        &mut db,
        AnnotationKind::Sticky {
            x: 380.0,
            y: 460.0,
            w: 160.0,
            h: 90.0,
            color: "#fff176ff".into(),
            text: "Please check the dimensions on this sheet.".into(),
            collapsed: false,
            shape: None,
            text_color: None,
            size: None,
            border: None,
            angle: 0.0,
        },
    );
    add(
        &mut db,
        AnnotationKind::Sticky {
            x: 550.0,
            y: 460.0,
            w: 160.0,
            h: 90.0,
            color: "#80deeaff".into(),
            text: "folded".into(),
            collapsed: true,
            shape: None,
            text_color: None,
            size: None,
            border: None,
            angle: 0.0,
        },
    );
    add(
        &mut db,
        AnnotationKind::Highlight {
            points: vec![
                [40.0, 640.0],
                [120.0, 636.0],
                [220.0, 645.0],
                [320.0, 640.0],
            ],
            color: "#ffeb3b80".into(),
            width: 18.0,
        },
    );
    add(
        &mut db,
        AnnotationKind::Text {
            x: 40.0,
            y: 470.0,
            w: 300.0,
            h: 60.0,
            text: "Text box with wrapping across several lines of content".into(),
            font: None,
            size: 13.0,
            color: "#1a237eff".into(),
            background: Some("#e3f2fdff".into()),
            border: None,
            angle: 0.0,
        },
    );
    add(
        &mut db,
        AnnotationKind::Rect {
            x: 40.0,
            y: 560.0,
            w: 120.0,
            h: 50.0,
            stroke: "#e53935ff".into(),
            width: 3.0,
            fill: None,
            radius: None,
            dash: None,
        },
    );
    add(
        &mut db,
        AnnotationKind::Ellipse {
            x: 190.0,
            y: 560.0,
            w: 120.0,
            h: 50.0,
            stroke: "#43a047ff".into(),
            width: 3.0,
            fill: Some("#c8e6c980".into()),
            dash: None,
        },
    );
    add(
        &mut db,
        AnnotationKind::Line {
            x1: 340.0,
            y1: 600.0,
            x2: 520.0,
            y2: 570.0,
            stroke: "#6a1b9aff".into(),
            width: 2.5,
            arrow_start: false,
            arrow_end: true,
            dash: None,
        },
    );
    add(
        &mut db,
        AnnotationKind::Stamp {
            x: 400.0,
            y: 700.0,
            w: 150.0,
            h: 64.0,
            style: StampStyle::Approved,
            text: String::new(),
            date: Some("2026-12-20".into()),
            color: "#e53935ff".into(),
            image_blob: None,
            angle: 0.0,
        },
    );
    add(
        &mut db,
        AnnotationKind::Stamp {
            x: 220.0,
            y: 700.0,
            w: 150.0,
            h: 40.0,
            style: StampStyle::Confidential,
            text: String::new(),
            date: None,
            color: "#1565c0ff".into(),
            image_blob: None,
            angle: 0.0,
        },
    );
    db.set_page_numbering(
        doc,
        Some(&PageNumbering {
            position: NumberPosition::BottomRight,
            start: 1,
            format: "Page {n} / {total}".into(),
            font_size: 10.0,
            margin: 24.0,
            skip_first: 0,
            color: "#000000ff".into(),
        }),
    )
    .unwrap();
    drop(db);
    let bytes = desk
        .export_pdf_bytes(&[doc], AnnotationMode::Flatten)
        .unwrap();
    std::fs::write(out.join("demo_flat.pdf"), &bytes).unwrap();
    std::fs::write(
        out.join("demo_editable.pdf"),
        desk.export_pdf_bytes(&[doc], AnnotationMode::Editable)
            .unwrap(),
    )
    .unwrap();
    pdf_engine::render_pdf_pages(&bytes, 72.0).unwrap()[0]
        .save(out.join("demo_flat.png"))
        .unwrap();
    let e = desk
        .export_pdf_bytes(&[doc], AnnotationMode::Editable)
        .unwrap();
    pdf_engine::render_pdf_pages(&e, 72.0).unwrap()[0]
        .save(out.join("demo_editable.png"))
        .unwrap();
    println!("ok");
}
