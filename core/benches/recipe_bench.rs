//! `cargo bench` — recipe transaction latency on a 500-page document (target < 5 ms).

use criterion::{criterion_group, criterion_main, Criterion};
use fastdesk_core::model::*;
use fastdesk_core::recipe_db::RecipeDb;
use std::hint::black_box;

fn setup(n: u32) -> (tempfile::TempDir, RecipeDb, Id, Vec<Id>) {
    let dir = tempfile::tempdir().unwrap();
    let mut db = RecipeDb::open(&dir.path().join("bench.db")).unwrap();
    let ws = db.system_folders().unwrap().workspace;
    let blob = "a".repeat(64);
    let pages: Vec<NewPage> = (0..n)
        .map(|i| NewPage {
            blob: blob.clone(),
            src_index: i,
            width: 595.0,
            height: 842.0,
        })
        .collect();
    let doc = db.create_document(ws, "bench", &pages, None).unwrap();
    let ids = db.pages(doc).unwrap().iter().map(|p| p.id).collect();
    (dir, db, doc, ids)
}

fn bench(c: &mut Criterion) {
    let (_d, mut db, doc, mut ids) = setup(500);
    c.bench_function("reorder 500 pages (full reverse)", |b| {
        b.iter(|| {
            ids.reverse();
            db.reorder_pages(doc, black_box(&ids)).unwrap();
        })
    });
    c.bench_function("rotate 50 pages", |b| {
        b.iter(|| db.rotate_pages(black_box(&ids[..50]), 90).unwrap())
    });
    c.bench_function("move 1 page in 500", |b| {
        let mut i = 0;
        b.iter(|| {
            i = (i + 7) % 500;
            db.move_pages(&[ids[i]], doc, 250).unwrap();
        })
    });
    let p = ids[3];
    c.bench_function("add highlight annotation", |b| {
        b.iter(|| {
            db.add_annotation(
                p,
                &AnnotationKind::Highlight {
                    points: vec![[0.0, 0.0], [50.0, 2.0], [100.0, 0.0]],
                    color: "#ffeb3b80".into(),
                    width: 12.0,
                },
            )
            .unwrap();
        })
    });
    c.bench_function("undo + redo", |b| {
        b.iter(|| {
            db.undo().unwrap();
            db.redo().unwrap();
        })
    });
    for (i, id) in ids.iter().enumerate().take(500) {
        db.set_page_text(
            *id,
            "ocr",
            None,
            &format!("페이지 {i} 배관 평면도 piping drawing revision {}", i % 7),
        )
        .unwrap();
    }
    c.bench_function("FTS5 search over 500 OCR pages", |b| {
        b.iter(|| db.search(black_box("평면도 revision"), 50).unwrap())
    });
}

criterion_group! {
    name = benches;
    config = Criterion::default().sample_size(30);
    targets = bench
}
criterion_main!(benches);
