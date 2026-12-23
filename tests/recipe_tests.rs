//! Phase 1 acceptance: Bind/Unbind/Split/Reorder/Rotate/Crop/Undo/Redo + 500-page latency.

use fastdesk_core::model::*;
use fastdesk_core::recipe_db::RecipeDb;
use std::time::{Duration, Instant};

fn pages(blob: &str, n: u32) -> Vec<NewPage> {
    (0..n)
        .map(|i| NewPage {
            blob: blob.to_string(),
            src_index: i,
            width: 595.0,
            height: 842.0,
        })
        .collect()
}

fn blob(c: char) -> String {
    std::iter::repeat_n(c, 64).collect()
}

fn setup() -> (RecipeDb, Id) {
    let db = RecipeDb::open_in_memory().unwrap();
    let ws = db.system_folders().unwrap().workspace;
    (db, ws)
}

fn page_srcs(db: &RecipeDb, doc: Id) -> Vec<u32> {
    db.pages(doc).unwrap().iter().map(|p| p.src_index).collect()
}

#[test]
fn system_folders_exist() {
    let (db, _) = setup();
    let kinds: Vec<FolderKind> = db.list_folders().unwrap().iter().map(|f| f.kind).collect();
    for k in [
        FolderKind::Workspace,
        FolderKind::Inbox,
        FolderKind::Link,
        FolderKind::Tags,
        FolderKind::Trash,
    ] {
        assert!(kinds.contains(&k), "{k:?} missing");
    }
    // System setup must not be undoable.
    let (u, r) = db.history().unwrap();
    assert!(u.is_empty() && r.is_empty());
}

#[test]
fn bind_unbind_roundtrip() {
    let (mut db, ws) = setup();
    let a = db
        .create_document(ws, "A", &pages(&blob('a'), 2), None)
        .unwrap();
    let b = db
        .create_document(ws, "B", &pages(&blob('b'), 3), None)
        .unwrap();
    let c = db
        .create_document(ws, "C", &pages(&blob('c'), 1), None)
        .unwrap();

    let binder = db.bind(&[a, b], Some("Binder")).unwrap();
    let desk: Vec<Id> = db
        .list_documents(ws)
        .unwrap()
        .iter()
        .map(|d| d.id)
        .collect();
    assert_eq!(desk.len(), 2, "A and B hidden inside binder");
    assert!(desk.contains(&binder) && desk.contains(&c));
    assert_eq!(db.document(binder).unwrap().page_count, 5);
    assert_eq!(db.pages(binder).unwrap().len(), 5);

    // Binding a binder with another doc flattens.
    let binder2 = db.bind(&[binder, c], None).unwrap();
    let kids: Vec<Id> = db
        .binder_children(binder2)
        .unwrap()
        .iter()
        .map(|d| d.id)
        .collect();
    assert_eq!(kids, vec![a, b, c]);
    assert!(db.document(binder).is_err(), "inner binder dissolved");

    // Reorder binder members
    db.reorder_binder(binder2, &[c, a, b]).unwrap();
    assert_eq!(db.pages(binder2).unwrap()[0].blob, blob('c'));

    let (bx, by) = {
        let d = db.document(binder2).unwrap();
        (d.x, d.y)
    };
    let released = db.unbind(binder2).unwrap();
    assert_eq!(released, vec![c, a, b]);
    // DocuWorks-style spread: diagonal, slightly overlapping, the first one in front.
    let spread: Vec<(f64, f64, i64)> = released
        .iter()
        .map(|id| {
            let d = db.document(*id).unwrap();
            (d.x, d.y, d.z)
        })
        .collect();
    for (i, (x, y, _)) in spread.iter().enumerate() {
        assert_eq!(
            (*x, *y),
            (
                bx + i as f64 * fastdesk_core::recipe_db::SPREAD_DX,
                by + i as f64 * fastdesk_core::recipe_db::SPREAD_DY
            )
        );
    }
    assert!(
        fastdesk_core::recipe_db::SPREAD_DX < fastdesk_core::recipe_db::CARD_W,
        "cards overlap"
    );
    assert!(
        spread[0].2 > spread[1].2 && spread[1].2 > spread[2].2,
        "the first document is on top, the last at the back"
    );
    assert_eq!(db.list_documents(ws).unwrap().len(), 3);
    assert!(db.document(binder2).is_err());

    // Bound documents cannot be bound again directly
    let b3 = db.bind(&[a, b], None).unwrap();
    assert!(db.bind(&[a], None).is_err());
    db.unbind(b3).unwrap();
}

#[test]
fn merge_and_split() {
    let (mut db, ws) = setup();
    let a = db
        .create_document(ws, "A", &pages(&blob('a'), 2), None)
        .unwrap();
    let b = db
        .create_document(ws, "B", &pages(&blob('b'), 3), None)
        .unwrap();
    let m = db.merge(&[a, b], Some("M")).unwrap();
    assert_eq!(db.pages(m).unwrap().len(), 5);
    assert!(db.document(a).is_err() && db.document(b).is_err());

    // split at 2 and 4 → [0,1] stays, [2,3], [4]
    let parts = db.split(m, &[2, 4]).unwrap();
    assert_eq!(parts.len(), 2);
    assert_eq!(page_srcs(&db, m), vec![0, 1]);
    assert_eq!(page_srcs(&db, parts[0]), vec![0, 1]); // b's pages 0,1
    assert_eq!(db.pages(parts[0]).unwrap()[0].blob, blob('b'));
    assert_eq!(page_srcs(&db, parts[1]), vec![2]);

    // continuous split every 1 page
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 5), None)
        .unwrap();
    let parts = db.split_every(d, 2).unwrap();
    assert_eq!(parts.len(), 2);
    assert_eq!(page_srcs(&db, d), vec![0, 1]);
    assert_eq!(page_srcs(&db, parts[0]), vec![2, 3]);
    assert_eq!(page_srcs(&db, parts[1]), vec![4]);
    assert!(db.split(d, &[0, 99]).is_err());
}

#[test]
fn extract_copy_and_move() {
    let (mut db, ws) = setup();
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 4), None)
        .unwrap();
    let ps = db.pages(d).unwrap();
    db.add_annotation(
        ps[1].id,
        &AnnotationKind::Mask {
            x: 1.0,
            y: 1.0,
            w: 10.0,
            h: 10.0,
            color: "#ffffffff".into(),
        },
    )
    .unwrap();

    let copy = db
        .extract_pages(&[ps[1].id, ps[3].id], Some("copy"), false)
        .unwrap();
    assert_eq!(page_srcs(&db, copy), vec![1, 3]);
    assert_eq!(
        page_srcs(&db, d),
        vec![0, 1, 2, 3],
        "copy leaves source intact"
    );
    let copied = db.pages(copy).unwrap();
    assert_eq!(
        db.annotations(copied[0].id).unwrap().len(),
        1,
        "annotations copied"
    );

    let moved = db.extract_pages(&[ps[0].id], None, true).unwrap();
    assert_eq!(page_srcs(&db, moved), vec![0]);
    assert_eq!(page_srcs(&db, d), vec![1, 2, 3]);
    let ords: Vec<i64> = db.pages(d).unwrap().iter().map(|p| p.ord).collect();
    assert_eq!(ords, vec![0, 1, 2], "source renumbered");

    // extracting every page deletes the emptied source document
    let all: Vec<Id> = db.pages(moved).unwrap().iter().map(|p| p.id).collect();
    db.extract_pages(&all, None, true).unwrap();
    assert!(db.document(moved).is_err());
}

#[test]
fn page_ops_reorder_insert_replace_delete() {
    let (mut db, ws) = setup();
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 4), None)
        .unwrap();
    let ids: Vec<Id> = db.pages(d).unwrap().iter().map(|p| p.id).collect();

    db.reorder_pages(d, &[ids[3], ids[2], ids[1], ids[0]])
        .unwrap();
    assert_eq!(page_srcs(&db, d), vec![3, 2, 1, 0]);
    assert!(db.reorder_pages(d, &[ids[0]]).is_err(), "not a permutation");

    let ins = db.insert_pages(d, 1, &pages(&blob('x'), 2)).unwrap();
    assert_eq!(ins.len(), 2);
    let p = db.pages(d).unwrap();
    assert_eq!(p.len(), 6);
    assert_eq!(p[1].blob, blob('x'));
    assert_eq!(p[3].src_index, 2);

    db.replace_page(
        p[0].id,
        &NewPage {
            blob: blob('r'),
            src_index: 7,
            width: 100.0,
            height: 200.0,
        },
    )
    .unwrap();
    let p0 = db.page(p[0].id).unwrap();
    assert_eq!(
        (p0.blob.as_str(), p0.src_index, p0.width),
        (blob('r').as_str(), 7, 100.0)
    );

    db.delete_pages(&[ins[0], ins[1]]).unwrap();
    assert_eq!(page_srcs(&db, d), vec![7, 2, 1, 0]);

    // move pages between documents
    let e = db
        .create_document(ws, "E", &pages(&blob('e'), 2), None)
        .unwrap();
    let e_ids: Vec<Id> = db.pages(e).unwrap().iter().map(|p| p.id).collect();
    db.move_pages(&e_ids, d, 0).unwrap();
    assert_eq!(db.pages(d).unwrap().len(), 6);
    assert_eq!(db.pages(d).unwrap()[0].blob, blob('e'));
    assert!(db.document(e).is_err(), "empty source removed");
}

#[test]
fn rotate_and_crop() {
    let (mut db, ws) = setup();
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 2), None)
        .unwrap();
    let ids: Vec<Id> = db.pages(d).unwrap().iter().map(|p| p.id).collect();
    db.rotate_pages(&ids, 90).unwrap();
    db.rotate_pages(&[ids[0]], 270).unwrap();
    assert_eq!(db.page(ids[0]).unwrap().rotation, 0);
    assert_eq!(db.page(ids[1]).unwrap().rotation, 90);
    db.rotate_pages(&[ids[1]], -180).unwrap();
    assert_eq!(db.page(ids[1]).unwrap().rotation, 270);
    assert!(db.rotate_pages(&ids, 45).is_err());

    let crop = Rect {
        x: 10.0,
        y: 20.0,
        w: 300.0,
        h: 400.0,
    };
    db.crop_page(ids[1], Some(crop)).unwrap();
    let p = db.page(ids[1]).unwrap();
    assert_eq!(p.crop, Some(crop));
    assert_eq!(p.display_size(), (400.0, 300.0), "rotated 270 swaps axes");
    assert!(db
        .crop_page(
            ids[1],
            Some(Rect {
                x: 500.0,
                y: 0.0,
                w: 300.0,
                h: 100.0
            })
        )
        .is_err());
    db.crop_page(ids[1], None).unwrap();
    assert_eq!(db.page(ids[1]).unwrap().crop, None);
}

#[test]
fn undo_redo_every_operation() {
    let (mut db, ws) = setup();
    let a = db
        .create_document(ws, "A", &pages(&blob('a'), 3), None)
        .unwrap();
    let b = db
        .create_document(ws, "B", &pages(&blob('b'), 2), None)
        .unwrap();

    let snapshot = |db: &RecipeDb| -> String {
        let docs = db.list_documents(ws).unwrap();
        let mut s = String::new();
        for d in docs {
            s += &format!(
                "{}:{}:{}:{}:{:?}|",
                d.id,
                d.name,
                d.kind == DocKind::Binder,
                d.x,
                d.tags
            );
            for p in db.pages(d.id).unwrap() {
                s += &format!(
                    "{}/{}/{}/{}/{:?},",
                    p.id, p.src_index, p.ord, p.rotation, p.crop
                );
                for an in db.annotations(p.id).unwrap() {
                    s += &format!("[{}:{:?}]", an.id, an.kind);
                }
            }
            s += "\n";
        }
        s
    };

    let base = snapshot(&db);
    let a_pages: Vec<Id> = db.pages(a).unwrap().iter().map(|p| p.id).collect();
    type Op = Box<dyn Fn(&mut RecipeDb)>;
    let ops: Vec<(&str, Op)> = vec![
        (
            "bind",
            Box::new(move |db: &mut RecipeDb| {
                db.bind(&[a, b], None).unwrap();
            }),
        ),
        (
            "merge",
            Box::new(move |db: &mut RecipeDb| {
                db.merge(&[a, b], None).unwrap();
            }),
        ),
        (
            "split",
            Box::new(move |db: &mut RecipeDb| {
                db.split(a, &[1]).unwrap();
            }),
        ),
        (
            "reorder",
            Box::new({
                let p = a_pages.clone();
                move |db: &mut RecipeDb| db.reorder_pages(a, &[p[2], p[0], p[1]]).unwrap()
            }),
        ),
        (
            "rotate",
            Box::new({
                let p = a_pages.clone();
                move |db: &mut RecipeDb| db.rotate_pages(&p, 90).unwrap()
            }),
        ),
        (
            "crop",
            Box::new({
                let p = a_pages.clone();
                move |db: &mut RecipeDb| {
                    db.crop_page(
                        p[0],
                        Some(Rect {
                            x: 1.0,
                            y: 2.0,
                            w: 100.0,
                            h: 100.0,
                        }),
                    )
                    .unwrap()
                }
            }),
        ),
        (
            "delete",
            Box::new({
                let p = a_pages.clone();
                move |db: &mut RecipeDb| db.delete_pages(&p).unwrap()
            }),
        ),
        (
            "annot",
            Box::new({
                let p = a_pages.clone();
                move |db: &mut RecipeDb| {
                    db.add_annotation(
                        p[0],
                        &AnnotationKind::Rect {
                            x: 0.0,
                            y: 0.0,
                            w: 5.0,
                            h: 5.0,
                            stroke: "#ff0000ff".into(),
                            width: 1.0,
                            fill: None,
                            radius: None,
                            dash: None,
                        },
                    )
                    .unwrap();
                }
            }),
        ),
        (
            "tag",
            Box::new(move |db: &mut RecipeDb| db.add_tag(&[a], "견적서").unwrap()),
        ),
        (
            "rename",
            Box::new(move |db: &mut RecipeDb| db.rename_document(a, "新しい名前").unwrap()),
        ),
        (
            "move",
            Box::new(move |db: &mut RecipeDb| db.set_positions(&[(a, 999.0, 5.0)]).unwrap()),
        ),
        (
            "trash",
            Box::new(move |db: &mut RecipeDb| db.trash(&[a]).unwrap()),
        ),
        (
            "arrange",
            Box::new(move |db: &mut RecipeDb| {
                db.arrange(ws, None, ArrangeMode::Stack, SortKey::Name, 4)
                    .unwrap();
            }),
        ),
    ];
    for (name, op) in &ops {
        op(&mut db);
        let after = snapshot(&db);
        assert_ne!(after, base, "{name} changed nothing");
        assert!(db.undo().unwrap().is_some(), "{name} undo");
        assert_eq!(snapshot(&db), base, "{name}: undo must restore exactly");
        assert!(db.redo().unwrap().is_some(), "{name} redo");
        assert_eq!(snapshot(&db), after, "{name}: redo must re-apply exactly");
        db.undo().unwrap();
        assert_eq!(snapshot(&db), base);
    }
}

#[test]
fn multi_level_undo_and_redo_invalidation() {
    let (mut db, ws) = setup();
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 2), None)
        .unwrap();
    let p = db.pages(d).unwrap()[0].id;
    db.rotate_pages(&[p], 90).unwrap();
    db.rotate_pages(&[p], 90).unwrap();
    db.rotate_pages(&[p], 90).unwrap();
    assert_eq!(db.page(p).unwrap().rotation, 270);
    assert_eq!(db.undo().unwrap().as_deref(), Some("Rotate"));
    assert_eq!(db.undo().unwrap().as_deref(), Some("Rotate"));
    assert_eq!(db.page(p).unwrap().rotation, 90);
    db.redo().unwrap();
    assert_eq!(db.page(p).unwrap().rotation, 180);
    // New action clears the redo stack
    db.rename_document(d, "X").unwrap();
    assert!(db.redo().unwrap().is_none());
    let (undo, redo) = db.history().unwrap();
    assert_eq!(undo[0], "Rename");
    assert!(redo.is_empty());
    // Undo everything back to empty desk
    while db.undo().unwrap().is_some() {}
    assert!(db.list_documents(ws).unwrap().is_empty());
}

#[test]
fn undo_history_is_bounded() {
    let (mut db, ws) = setup();
    db.set_max_undo(5);
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 1), None)
        .unwrap();
    for i in 0..20 {
        db.rename_document(d, &format!("n{i}")).unwrap();
    }
    let (undo, _) = db.history().unwrap();
    assert_eq!(undo.len(), 5);
    let log: i64 = db
        .conn()
        .query_row("SELECT COUNT(*) FROM undo_log", [], |r| r.get(0))
        .unwrap();
    assert!(log <= 10, "pruned steps release their log rows (got {log})");
}

#[test]
fn trash_restore_and_empty() {
    let (mut db, ws) = setup();
    let sys = db.system_folders().unwrap();
    let f = db
        .create_folder(Some(ws), "프로젝트", FolderKind::User, None)
        .unwrap();
    let d = db
        .create_document(f, "D", &pages(&blob('d'), 1), None)
        .unwrap();
    db.trash(&[d]).unwrap();
    assert_eq!(db.list_documents(sys.trash).unwrap().len(), 1);
    db.restore_from_trash(&[d]).unwrap();
    assert_eq!(db.document(d).unwrap().folder_id, Some(f));
    db.delete_folder(f).unwrap();
    assert_eq!(db.document(d).unwrap().folder_id, Some(sys.trash));
    assert_eq!(db.empty_trash().unwrap(), 1);
    assert!(db.document(d).is_err());
    assert!(db.delete_folder(sys.inbox).is_err());
}

#[test]
fn arrange_grid_sorted_by_name() {
    let (mut db, ws) = setup();
    for n in ["doc10", "doc2", "doc1"] {
        db.create_document(ws, n, &pages(&blob('a'), 1), Some((500.0, 500.0)))
            .unwrap();
    }
    let moves = db
        .arrange(ws, None, ArrangeMode::Grid, SortKey::Name, 2)
        .unwrap();
    let names: Vec<String> = moves
        .iter()
        .map(|(id, _, _)| db.document(*id).unwrap().name)
        .collect();
    assert_eq!(names, vec!["doc1", "doc2", "doc10"], "natural sort");
    assert_eq!(moves[0].2, moves[1].2, "first row");
    assert!(moves[2].2 > moves[0].2, "wrapped to second row");
    assert!(moves[1].1 > moves[0].1);
}

#[test]
fn search_names_tags_text_korean_japanese() {
    let (mut db, ws) = setup();
    let a = db
        .create_document(ws, "2024년 설계도면 개정판", &pages(&blob('a'), 2), None)
        .unwrap();
    let b = db
        .create_document(ws, "見積書_株式会社", &pages(&blob('b'), 1), None)
        .unwrap();
    db.add_tag(&[b], "거래처").unwrap();
    let pa = db.pages(a).unwrap();
    db.set_page_text(
        pa[1].id,
        "ocr",
        Some("kor+eng"),
        "본 문서는 Structural drawing 기초 배근도 입니다",
    )
    .unwrap();

    let hit = |db: &RecipeDb, q: &str| db.search(q, 50).unwrap();
    assert_eq!(hit(&db, "설계도면")[0].doc_id, a);
    assert_eq!(
        hit(&db, "도면")[0].doc_id,
        a,
        "2-char Korean via LIKE fallback"
    );
    assert_eq!(hit(&db, "見積書")[0].doc_id, b);
    assert_eq!(hit(&db, "거래처")[0].field, "tag");
    let h = hit(&db, "배근도");
    assert_eq!(h[0].page_index, Some(1));
    assert_eq!(h[0].field, "ocr");
    assert!(h[0].snippet.contains("[배근도]"), "{}", h[0].snippet);
    assert_eq!(hit(&db, "structural")[0].doc_id, a, "case-insensitive");
    assert_eq!(
        hit(&db, "설계 drawing").len(),
        2,
        "multi-term AND across fields"
    );
    assert!(hit(&db, "설계 見積書").is_empty());

    // Binder hits report the desk item
    let binder = db.bind(&[a, b], Some("묶음")).unwrap();
    assert_eq!(hit(&db, "배근도")[0].desk_doc_id, binder);
    // Rename + undo keeps the index in sync
    db.unbind(binder).unwrap();
    db.rename_document(a, "Other").unwrap();
    assert!(hit(&db, "설계도면").is_empty());
    db.undo().unwrap();
    assert_eq!(hit(&db, "설계도면")[0].doc_id, a);
    // Trashed docs are excluded
    db.trash(&[a]).unwrap();
    assert!(hit(&db, "설계도면").is_empty());
}

fn median(mut v: Vec<Duration>) -> Duration {
    v.sort();
    v[v.len() / 2]
}

#[test]
fn perf_500_pages_under_5ms() {
    let dir = tempfile::tempdir().unwrap();
    let mut db = RecipeDb::open(&dir.path().join("recipe.db")).unwrap();
    let ws = db.system_folders().unwrap().workspace;

    let t = Instant::now();
    let d = db
        .create_document(ws, "500p", &pages(&blob('p'), 500), None)
        .unwrap();
    let create = t.elapsed();

    let mut ids: Vec<Id> = db.pages(d).unwrap().iter().map(|p| p.id).collect();
    let mut reorder = vec![];
    let mut rotate = vec![];
    let mut move_one = vec![];
    let mut annot = vec![];
    for i in 0..9 {
        ids.reverse();
        let t = Instant::now();
        db.reorder_pages(d, &ids).unwrap();
        reorder.push(t.elapsed());

        let t = Instant::now();
        db.rotate_pages(&ids[..50], 90).unwrap();
        rotate.push(t.elapsed());

        let t = Instant::now();
        db.move_pages(&[ids[i]], d, 400).unwrap();
        move_one.push(t.elapsed());

        let t = Instant::now();
        db.add_annotation(
            ids[7],
            &AnnotationKind::Highlight {
                points: vec![[0.0, 0.0], [100.0, 0.0]],
                color: "#ffff0066".into(),
                width: 10.0,
            },
        )
        .unwrap();
        annot.push(t.elapsed());
        ids = db.pages(d).unwrap().iter().map(|p| p.id).collect();
    }
    let (r, ro, m, a) = (
        median(reorder),
        median(rotate),
        median(move_one),
        median(annot),
    );
    println!("500p create={create:?} reorder(full reverse)={r:?} rotate50={ro:?} move={m:?} annotate={a:?}");
    // Acceptance target (< 5 ms) applies to the shipped release build; the CI "release perf"
    // step enforces it. Unoptimized debug builds on shared CI runners only get a sanity bound.
    let budget = if cfg!(debug_assertions) {
        Duration::from_millis(25)
    } else {
        Duration::from_millis(5)
    };
    assert!(r < budget, "full 500-page reorder took {r:?}");
    assert!(ro < budget, "rotate took {ro:?}");
    assert!(m < budget, "move took {m:?}");
    assert!(a < budget, "annotate took {a:?}");

    let t = Instant::now();
    db.undo().unwrap();
    println!("undo={:?}", t.elapsed());
    assert!(t.elapsed() < Duration::from_millis(20));
}

#[test]
fn desk_is_closed_on_left_and_top() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("r.db");
    let ws;
    let d;
    {
        let mut db = RecipeDb::open(&path).unwrap();
        ws = db.system_folders().unwrap().workspace;
        d = db
            .create_document(ws, "D", &pages(&blob('d'), 1), Some((-50.0, -10.0)))
            .unwrap();
        let doc = db.document(d).unwrap();
        assert_eq!((doc.x, doc.y), (0.0, 0.0), "new cards clamp to the corner");
        db.set_positions(&[(d, -300.0, 120.0)]).unwrap();
        assert_eq!(
            db.document(d).unwrap().x,
            0.0,
            "moves stop at the left wall"
        );
        // Simulate an older desk with negative positions.
        db.conn()
            .execute("UPDATE documents SET x=-80, y=-40 WHERE id=?", [d])
            .unwrap();
    }
    let db = RecipeDb::open(&path).unwrap();
    let doc = db.document(d).unwrap();
    assert_eq!((doc.x, doc.y), (0.0, 0.0), "migration on open");
    let (undo, _) = db.history().unwrap();
    assert_eq!(undo.len(), 2, "migration is not an undo step");
}

#[test]
fn trash_bound_document_copy_and_delete_permanently() {
    let (mut db, ws) = setup();
    let sys = db.system_folders().unwrap();
    let a = db
        .create_document(ws, "A", &pages(&blob('a'), 2), None)
        .unwrap();
    let b = db
        .create_document(ws, "B", &pages(&blob('b'), 1), None)
        .unwrap();
    let c = db
        .create_document(ws, "C", &pages(&blob('c'), 1), None)
        .unwrap();
    // drag A onto B: A first, binder takes B's place
    let bx = db.document(b).unwrap().x;
    let binder = db.bind_at(&[a, b], None, Some(b)).unwrap();
    assert_eq!(db.document(binder).unwrap().x, bx);
    let kids: Vec<Id> = db
        .binder_children(binder)
        .unwrap()
        .iter()
        .map(|d| d.id)
        .collect();
    assert_eq!(kids, vec![a, b]);
    // then C onto the binder: appended as third
    db.add_to_binder(binder, &[c]).unwrap();
    let kids: Vec<Id> = db
        .binder_children(binder)
        .unwrap()
        .iter()
        .map(|d| d.id)
        .collect();
    assert_eq!(kids, vec![a, b, c]);

    // A document inside a binder (e.g. selected in tag view) can be trashed.
    db.add_tag(&[b], "print").unwrap();
    assert_eq!(db.documents_with_tag("print").unwrap().len(), 1);
    db.trash(&[b]).unwrap();
    assert!(db.documents_with_tag("print").unwrap().is_empty());
    assert_eq!(db.document(b).unwrap().folder_id, Some(sys.trash));
    assert_eq!(db.binder_children(binder).unwrap().len(), 2);
    db.undo().unwrap();
    assert_eq!(db.binder_children(binder).unwrap().len(), 3);

    // Ctrl+drag copy: deep copy of the binder with its pages
    let copies = db.duplicate(&[(binder, 500.0, 40.0)]).unwrap();
    let cp = db.document(copies[0]).unwrap();
    assert!(cp.kind == DocKind::Binder && cp.x == 500.0 && cp.page_count == 4);
    assert_eq!(db.pages(copies[0]).unwrap()[0].blob, blob('a'));
    db.undo().unwrap();
    assert!(db.document(copies[0]).is_err());
    // paste into another folder (Ctrl+C / Ctrl+V)
    let other = db
        .create_folder(Some(ws), "다른 폴더", FolderKind::User, None)
        .unwrap();
    let pasted = db
        .duplicate_into(&[(binder, 30.0, 30.0)], Some(other))
        .unwrap();
    assert_eq!(db.document(pasted[0]).unwrap().folder_id, Some(other));
    assert_eq!(db.binder_children(pasted[0]).unwrap().len(), 3);
    assert!(db
        .duplicate_into(&[(binder, 0.0, 0.0)], Some(sys.trash))
        .is_err());
    db.undo().unwrap();
    db.undo().unwrap();

    // Permanent delete only from the trash
    assert!(db.delete_permanently(&[binder]).is_err());
    db.trash(&[binder]).unwrap();
    assert_eq!(db.delete_permanently(&[binder]).unwrap(), 1);
    assert!(db.document(binder).is_err() && db.document(a).is_err());
    assert_eq!(db.list_documents(sys.trash).unwrap().len(), 0);
}

#[test]
fn split_every_fans_out_like_unbind() {
    let (mut db, ws) = setup();
    let d = db
        .create_document(ws, "D", &pages(&blob('d'), 3), None)
        .unwrap();
    let (x, y) = (db.document(d).unwrap().x, db.document(d).unwrap().y);
    let parts = db.split_every(d, 1).unwrap();
    for (i, p) in parts.iter().enumerate() {
        let doc = db.document(*p).unwrap();
        let k = (i + 1) as f64;
        assert_eq!((doc.x, doc.y), (x + k * 34.0, y + k * 30.0));
    }
    // the first page (the original) is in front, the last page at the back
    let z: Vec<i64> = std::iter::once(d)
        .chain(parts.iter().copied())
        .map(|id| db.document(id).unwrap().z)
        .collect();
    assert!(z.windows(2).all(|w| w[0] > w[1]), "{z:?}");
    // and undo puts the document back in one piece
    assert_eq!(db.undo().unwrap().as_deref(), Some("Split"));
    assert_eq!(db.pages(d).unwrap().len(), 3);
}

#[test]
fn document_properties_summarise_sources_sizes_and_annotations() {
    let (mut db, ws) = setup();
    db.register_blob(&blob('a'), 12345, SourceKind::Pdf, "견적서.pdf", 2)
        .unwrap();
    let a = db
        .create_document(ws, "견적서", &pages(&blob('a'), 2), None)
        .unwrap();
    let b = db
        .create_document(ws, "도면", &pages(&blob('b'), 1), None)
        .unwrap();
    let p = db.pages(a).unwrap();
    db.rotate_pages(&[p[1].id], 90).unwrap();
    db.add_annotation(
        p[0].id,
        &AnnotationKind::Mask {
            x: 0.0,
            y: 0.0,
            w: 10.0,
            h: 10.0,
            color: "#ffffffff".into(),
        },
    )
    .unwrap();
    db.add_tag(&[a], "계약").unwrap();
    let binder = db.bind(&[a, b], Some("묶음")).unwrap();

    let pa = db.document_properties(a).unwrap();
    assert_eq!(pa.in_binder.as_deref(), Some("묶음"));
    assert_eq!(pa.folder_kind, Some(FolderKind::Workspace));
    assert_eq!(pa.folder_path, vec!["@workspace".to_string()]);
    assert_eq!(pa.page_count, 2);
    assert_eq!(pa.rotated_pages, 1);
    assert_eq!(pa.tags, vec!["계약".to_string()]);
    assert_eq!(pa.annotations, vec![("mask".to_string(), 1)]);
    assert_eq!(pa.sources.len(), 1);
    assert_eq!(
        (pa.sources[0].name.as_str(), pa.sources[0].size),
        ("견적서.pdf", 12345)
    );
    // A4 portrait + A4 landscape (rotated)
    assert_eq!(pa.page_sizes, vec![(595.0, 842.0, 1), (842.0, 595.0, 1)]);

    let pb = db.document_properties(binder).unwrap();
    assert_eq!(pb.kind, DocKind::Binder);
    assert_eq!(
        pb.children,
        vec![("견적서".to_string(), 2), ("도면".to_string(), 1)]
    );
    assert_eq!(pb.page_count, 3);
}
