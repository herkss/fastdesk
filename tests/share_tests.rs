//! Collaboration: invite codes, direct acceptance, reply codes, encrypted transfers over TCP
//! and as `.fdshare` files, offline outbox, 받은 문서 / 보낸 문서 records.
//! Runs without PDFium (documents are PNG images, sent as editable packages).

use fastdesk_core::events::Event;
use fastdesk_core::model::*;
use fastdesk_core::share::{self, StartOptions};
use fastdesk_core::{Desk, DeskOptions, ImportOptions};
use std::sync::Arc;
use std::time::{Duration, Instant};

fn open_desk(dir: &std::path::Path) -> Arc<Desk> {
    Desk::open(
        dir,
        DeskOptions {
            tile_workers: 1,
            pyramid: false,
            ..Default::default()
        },
    )
    .unwrap()
}

fn png() -> Vec<u8> {
    let img = image::RgbaImage::from_pixel(64, 80, image::Rgba([200, 30, 30, 255]));
    let mut out = std::io::Cursor::new(vec![]);
    img.write_to(&mut out, image::ImageFormat::Png).unwrap();
    out.into_inner()
}

fn add_doc(d: &Desk, name: &str) -> Id {
    let doc = d
        .import_bytes(
            &png(),
            "x.png",
            &ImportOptions {
                name: Some(name.into()),
                ..Default::default()
            },
        )
        .unwrap();
    let page = d.db.lock().pages(doc).unwrap()[0].id;
    d.db.lock()
        .add_annotation(
            page,
            &AnnotationKind::Text {
                x: 4.0,
                y: 4.0,
                w: 30.0,
                h: 10.0,
                text: "검토 부탁".into(),
                font: None,
                size: 9.0,
                color: "#000000".into(),
                background: None,
                border: None,
                angle: 0.0,
            },
        )
        .unwrap();
    doc
}

fn free_port() -> u16 {
    std::net::TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port()
}

fn start(d: &Arc<Desk>, port: u16) {
    share::start(
        d,
        &StartOptions {
            port,
            discovery: false,
            ..Default::default()
        },
    )
    .unwrap();
}

fn wait_until(secs: u64, mut f: impl FnMut() -> bool) -> bool {
    let end = Instant::now() + Duration::from_secs(secs);
    while Instant::now() < end {
        if f() {
            return true;
        }
        std::thread::sleep(Duration::from_millis(50));
    }
    false
}

/// A invites B by code; B accepts directly. Returns (A's row for B, B's row for A).
fn pair(a: &Arc<Desk>, b: &Arc<Desk>) -> (Id, Id) {
    share::set_identity(a, Some("Alice"), Some("alice@example.com"), None).unwrap();
    share::set_identity(b, Some("Bob"), Some("bob@example.com"), None).unwrap();
    let (a_row, code) = share::create_invite(a, "", "bob@example.com", "같이 봐요").unwrap();
    assert!(code.starts_with("FDINV1."));
    let mail = format!("안녕하세요\n\n초대 코드:\n{code}\n\n감사합니다");
    let pending = share::redeem(b, &mail).unwrap();
    assert_eq!(pending.status, "pending");
    assert_eq!(pending.name, "Alice");
    assert_eq!(pending.message, "같이 봐요");
    let (delivered, reply) = share::accept(b, pending.id).unwrap();
    assert!(
        delivered,
        "inviter is running, acceptance goes straight to it"
    );
    assert!(reply.starts_with("FDACC1."));
    let ac = share::collaborator(a, a_row).unwrap();
    assert_eq!(ac.status, "active");
    assert_eq!(ac.name, "Bob", "empty name is filled from the acceptance");
    let bc = share::collaborator(b, pending.id).unwrap();
    assert_eq!(bc.status, "active");
    assert_eq!(
        ac.fingerprint, bc.fingerprint,
        "both sides derive the same pair key"
    );
    (a_row, pending.id)
}

#[test]
fn invite_accept_and_send_documents_over_the_network() {
    let (da, db) = (tempfile::tempdir().unwrap(), tempfile::tempdir().unwrap());
    let (a, b) = (open_desk(da.path()), open_desk(db.path()));
    start(&a, free_port());
    start(&b, free_port());
    let (a_bob, b_alice) = pair(&a, &b);
    let doc = add_doc(&a, "견적서");

    let items = share::send(&a, &[doc], &[a_bob], "확인 부탁드립니다", "fdesk").unwrap();
    assert_eq!(items.len(), 1);
    let got = b.events.wait_for(
        Duration::from_secs(10),
        |e| matches!(e, Event::Share { what, .. } if what == "received"),
    );
    let Some(Event::Share { name, from, .. }) = got else {
        panic!("nothing received")
    };
    assert_eq!((name.as_str(), from.as_str()), ("견적서", "Alice"));

    // B: in 받은 문서, unread, annotations intact, not undoable
    let sys = b.db.lock().system_folders().unwrap();
    let received = b.db.lock().list_documents(sys.received).unwrap();
    assert_eq!(received.len(), 1);
    assert_eq!(received[0].name, "견적서");
    let page = b.db.lock().pages(received[0].id).unwrap()[0].id;
    let ann = b.db.lock().annotations(page).unwrap();
    assert!(matches!(&ann[0].kind, AnnotationKind::Text { text, .. } if text == "검토 부탁"));
    let inbox = share::items(&b, Some("in"), None, 50).unwrap();
    assert_eq!(inbox[0].message, "확인 부탁드립니다");
    assert_eq!(inbox[0].peer_name, "Alice");
    assert!(inbox[0].unread);
    assert_eq!(share::unread(&b).unwrap(), 1);
    assert_eq!(
        b.db.lock().undo().unwrap(),
        None,
        "receiving is not an undo step"
    );
    assert_eq!(b.db.lock().list_documents(sys.received).unwrap().len(), 1);
    assert!(share::mark_doc_read(&b, received[0].id).unwrap());
    assert_eq!(share::unread(&b).unwrap(), 0);

    // A: delivered, copy kept in 보낸 문서, original untouched, undo still undoes the user's step
    assert!(wait_until(5, || share::items(&a, Some("out"), None, 10)
        .unwrap()[0]
        .status
        == "delivered"));
    let asys = a.db.lock().system_folders().unwrap();
    let sent = a.db.lock().list_documents(asys.sent).unwrap();
    assert_eq!(sent.len(), 1);
    assert_eq!(sent[0].name, "견적서");
    assert_ne!(sent[0].id, doc);
    assert_eq!(a.db.lock().undo().unwrap().as_deref(), Some("Add text"));
    assert_eq!(a.db.lock().list_documents(asys.sent).unwrap().len(), 1);

    // reply: B sends back to A
    share::send(&b, &[received[0].id], &[b_alice], "회신", "fdesk").unwrap();
    assert!(wait_until(10, || a
        .db
        .lock()
        .list_documents(asys.received)
        .unwrap()
        .len()
        == 1));
    let c = share::collaborator(&a, a_bob).unwrap();
    assert_eq!((c.sent, c.received), (1, 1));

    share::stop(&a);
    share::stop(&b);
}

#[test]
fn reply_code_and_encrypted_share_file_when_not_on_the_same_network() {
    let (da, db, dc) = (
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
    );
    let (a, b, c) = (
        open_desk(da.path()),
        open_desk(db.path()),
        open_desk(dc.path()),
    );
    // Nobody is listening: everything goes by e-mail.
    let (a_bob, code) = share::create_invite(&a, "Bob", "bob@example.com", "").unwrap();
    let p = share::redeem(&b, &code).unwrap();
    let (delivered, reply) = share::accept(&b, p.id).unwrap();
    assert!(!delivered);
    assert_eq!(share::collaborator(&a, a_bob).unwrap().status, "invited");
    // A third party can't use Bob's reply code or Alice's invite token with another key.
    assert!(share::redeem(&c, &reply).is_err());
    let ok = share::redeem(&a, &reply).unwrap();
    assert_eq!((ok.id, ok.status.as_str()), (a_bob, "active"));
    assert!(
        share::redeem(&a, &reply).is_err()
            || share::collaborator(&a, a_bob).unwrap().status == "active"
    );

    let doc = add_doc(&a, "도면");
    let file = da.path().join("도면.fdshare");
    let it = share::export_file(&a, doc, a_bob, "메일로 보냅니다", "fdesk", &file).unwrap();
    assert_eq!(it.status, "exported");
    let raw = std::fs::read(&file).unwrap();
    assert!(
        !raw.windows("검토 부탁".len())
            .any(|w| w == "검토 부탁".as_bytes()),
        "content is encrypted"
    );

    // Only Bob can open it.
    assert!(share::import_file(&c, &file).is_err());
    let got = share::import_file(&b, &file).unwrap();
    assert_eq!(
        (got.name.as_str(), got.message.as_str(), got.status.as_str()),
        ("도면", "메일로 보냅니다", "received")
    );
    let again = share::import_file(&b, &file).unwrap();
    assert_eq!(
        again.id, got.id,
        "opening the same file twice doesn't duplicate it"
    );
    let sys = b.db.lock().system_folders().unwrap();
    assert_eq!(b.db.lock().list_documents(sys.received).unwrap().len(), 1);

    // Tampering is detected.
    let mut bad = raw.clone();
    let n = bad.len();
    bad[n - 20] ^= 1;
    let badf = da.path().join("bad.fdshare");
    std::fs::write(&badf, &bad).unwrap();
    let mut changed = raw.clone();
    // change the transfer id in the header → different transfer, same ciphertext
    let pos = changed.windows(9).position(|w| w == b"transfer\"").unwrap() + 11;
    changed[pos] = if changed[pos] == b'a' { b'b' } else { b'a' };
    let chf = da.path().join("changed.fdshare");
    std::fs::write(&chf, &changed).unwrap();
    assert!(share::import_file(&b, &badf).is_err());
    assert!(share::import_file(&b, &chf).is_err());

    // Blocking stops further deliveries.
    share::set_blocked(&b, p.id, true).unwrap();
    let file2 = da.path().join("2.fdshare");
    share::export_file(&a, doc, a_bob, "", "fdesk", &file2).unwrap();
    assert!(share::import_file(&b, &file2).is_err());
}

#[test]
fn outbox_waits_for_an_offline_collaborator_and_cancel_or_remove_works() {
    let (da, db) = (tempfile::tempdir().unwrap(), tempfile::tempdir().unwrap());
    let (a, b) = (open_desk(da.path()), open_desk(db.path()));
    let bport = free_port();
    start(&a, free_port());
    start(&b, bport);
    let (a_bob, _) = pair(&a, &b);
    share::stop(&b);

    let d1 = add_doc(&a, "one");
    let d2 = add_doc(&a, "two");
    let items = share::send(&a, &[d1, d2], &[a_bob], "", "fdesk").unwrap();
    assert!(wait_until(5, || share::items(&a, Some("out"), None, 10)
        .unwrap()
        .iter()
        .all(|i| i.attempts > 0)));
    let out = share::items(&a, Some("out"), None, 10).unwrap();
    assert!(out
        .iter()
        .all(|i| i.status == "queued" && i.error.is_some()));
    let asys = a.db.lock().system_folders().unwrap();
    assert_eq!(a.db.lock().list_documents(asys.sent).unwrap().len(), 2);

    share::cancel(&a, items[1].id).unwrap();
    // Bob comes back online.
    start(&b, bport);
    share::retry(&a, items[0].id).unwrap();
    let bsys = b.db.lock().system_folders().unwrap();
    assert!(wait_until(10, || b
        .db
        .lock()
        .list_documents(bsys.received)
        .unwrap()
        .len()
        == 1));
    assert!(wait_until(5, || share::items(&a, Some("out"), None, 10)
        .unwrap()
        .iter()
        .any(|i| i.status == "delivered")));
    let st: Vec<String> = share::items(&a, Some("out"), None, 10)
        .unwrap()
        .into_iter()
        .map(|i| i.status)
        .collect();
    assert!(st.contains(&"cancelled".to_string()));
    assert_eq!(
        b.db.lock().list_documents(bsys.received).unwrap()[0].name,
        "one"
    );

    // Removing the collaborator keeps history with their name; sending needs a pairing again.
    share::remove(&a, a_bob).unwrap();
    let hist = share::items(&a, Some("out"), None, 10).unwrap();
    assert_eq!(hist.len(), 2);
    assert_eq!(hist[0].peer_name, "Bob");
    assert!(share::send(&a, &[d1], &[a_bob], "", "fdesk").is_err());
    share::forget(&a, &[hist[0].id]).unwrap();
    assert_eq!(share::items(&a, None, None, 10).unwrap().len(), 1);
    share::stop(&a);
    share::stop(&b);
}

#[test]
fn identity_is_stable_and_codes_are_validated() {
    let d = tempfile::tempdir().unwrap();
    let a = open_desk(d.path());
    let i1 = share::identity(&a).unwrap();
    drop(a);
    let a = open_desk(d.path());
    let i2 = share::identity(&a).unwrap();
    assert_eq!((i1.device, i1.public), (i2.device.clone(), i2.public));
    assert!(i2.receive);
    assert!(!i2.running);
    assert!(share::redeem(&a, "hello").is_err());
    assert!(share::redeem(&a, "FDINV1.!!!!").is_err());
    let (_, own) = share::create_invite(&a, "x", "", "").unwrap();
    assert!(
        share::redeem(&a, &own).is_err(),
        "can't accept your own invite"
    );
    let sys = a.db.lock().system_folders().unwrap();
    let kinds: Vec<FolderKind> =
        a.db.lock()
            .list_folders()
            .unwrap()
            .into_iter()
            .filter(|f| f.id == sys.received || f.id == sys.sent)
            .map(|f| f.kind)
            .collect();
    assert_eq!(kinds, vec![FolderKind::Received, FolderKind::Sent]);
}

#[test]
fn a_different_desk_at_the_same_address_is_skipped() {
    let (da, db, dc) = (
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
    );
    let (a, b, c) = (
        open_desk(da.path()),
        open_desk(db.path()),
        open_desk(dc.path()),
    );
    let port = free_port();
    start(&a, port);
    let (a_bob, code) = share::create_invite(&a, "Bob", "", "").unwrap();
    let p = share::redeem(&b, &code).unwrap();
    // Alice goes away and Carol's FastDesk now answers on that address.
    share::stop(&a);
    start(&c, port);
    let (delivered, reply) = share::accept(&b, p.id).unwrap();
    assert!(!delivered, "Carol must not take Alice's acceptance");
    assert!(share::collaborators(&c).unwrap().is_empty());
    share::stop(&c);
    // The reply code still completes the pairing with Alice.
    assert_eq!(share::redeem(&a, &reply).unwrap().id, a_bob);
}

#[test]
fn ffi_share_methods_round_trip_json() {
    use fastdesk_core::ffi::dispatch;
    let (da, db) = (tempfile::tempdir().unwrap(), tempfile::tempdir().unwrap());
    let (a, b) = (open_desk(da.path()), open_desk(db.path()));
    let id = dispatch(
        &a,
        "share.set_identity",
        r#"{"name":"허경수","email":"a@example.com"}"#,
    )
    .unwrap();
    assert_eq!(id["name"], "허경수");
    let inv = dispatch(
        &a,
        "share.create_invite",
        r#"{"name":"","email":"b@example.com","message":"hi"}"#,
    )
    .unwrap();
    let code = inv["code"].as_str().unwrap();
    let c = dispatch(
        &b,
        "share.redeem",
        &serde_json::json!({ "code": code }).to_string(),
    )
    .unwrap();
    assert_eq!(
        (c["status"].as_str(), c["name"].as_str()),
        (Some("pending"), Some("허경수"))
    );
    let r = dispatch(&b, "share.accept", &format!(r#"{{"id":{}}}"#, c["id"])).unwrap();
    assert_eq!(r["delivered"], false);
    let ok = dispatch(
        &a,
        "share.redeem",
        &serde_json::json!({ "code": r["code"] }).to_string(),
    )
    .unwrap();
    assert_eq!(ok["status"], "active");
    assert_eq!(
        dispatch(&a, "share.collaborators", "")
            .unwrap()
            .as_array()
            .unwrap()
            .len(),
        1
    );
    assert_eq!(dispatch(&a, "share.unread", "").unwrap(), 0);
    assert!(dispatch(&a, "share.items", r#"{"direction":"out"}"#)
        .unwrap()
        .as_array()
        .unwrap()
        .is_empty());
    assert!(dispatch(&a, "share.nope", "").is_err());
    let sys = dispatch(&a, "folders.system", "").unwrap();
    assert!(sys["received"].as_i64().is_some() && sys["sent"].as_i64().is_some());
}

#[test]
fn pdf_format_arrives_as_a_flattened_pdf() {
    if !fastdesk_core::pdf_engine::available() {
        eprintln!("SKIPPED: PDFium not found (set FASTDESK_PDFIUM_DIR)");
        return;
    }
    let (da, db) = (tempfile::tempdir().unwrap(), tempfile::tempdir().unwrap());
    let (a, b) = (open_desk(da.path()), open_desk(db.path()));
    start(&a, free_port());
    start(&b, free_port());
    let (a_bob, _) = pair(&a, &b);
    let doc = add_doc(&a, "평면");
    share::send(&a, &[doc], &[a_bob], "", "pdf").unwrap();
    let sys = b.db.lock().system_folders().unwrap();
    assert!(wait_until(15, || b
        .db
        .lock()
        .list_documents(sys.received)
        .unwrap()
        .len()
        == 1));
    let got = &b.db.lock().list_documents(sys.received).unwrap()[0];
    assert_eq!(got.name, "평면");
    let page = b.db.lock().pages(got.id).unwrap()[0].clone();
    assert!(
        b.db.lock().annotations(page.id).unwrap().is_empty(),
        "annotations are burned into the PDF"
    );
    assert_eq!(b.db.lock().blob_kind(&page.blob).unwrap(), SourceKind::Pdf);
    // the share record is written right after the document lands
    assert!(wait_until(5, || !share::items(&b, Some("in"), None, 5)
        .unwrap()
        .is_empty()));
    assert_eq!(
        share::items(&b, Some("in"), None, 5).unwrap()[0].format,
        "pdf"
    );
    share::stop(&a);
    share::stop(&b);
}

#[test]
fn shared_canvas_is_browsed_live_and_copied_to_my_canvas() {
    let (da, db, dc) = (
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
        tempfile::tempdir().unwrap(),
    );
    let (a, b, c) = (
        open_desk(da.path()),
        open_desk(db.path()),
        open_desk(dc.path()),
    );
    start(&a, free_port());
    start(&b, free_port());
    start(&c, free_port());
    let (_, b_alice) = pair(&a, &b);
    let doc = add_doc(&a, "공정표");
    let asys = a.db.lock().system_folders().unwrap();

    // nothing is shared until Alice chooses a folder
    assert!(share::remote_folders(&b, b_alice).unwrap().is_empty());
    assert!(share::remote_docs(&b, b_alice, asys.workspace).is_err());
    share::set_folder_shared(&a, asys.workspace, true).unwrap();
    assert!(share::set_folder_shared(&a, asys.trash, true).is_err());
    let folders = share::remote_folders(&b, b_alice).unwrap();
    assert_eq!(folders.len(), 1);
    assert_eq!(
        (folders[0].id, folders[0].kind.as_str(), folders[0].count),
        (asys.workspace, "workspace", 1)
    );

    // cards, pages, annotations and thumbnails of the shared canvas
    let docs = share::remote_docs(&b, b_alice, asys.workspace).unwrap();
    assert_eq!(docs[0]["name"], "공정표");
    assert_eq!(docs[0]["id"], doc);
    let pages = share::remote_pages(&b, b_alice, doc).unwrap();
    let (page, blob) = (
        pages[0]["id"].as_i64().unwrap(),
        pages[0]["blob"].as_str().unwrap().to_string(),
    );
    let anns = share::remote_annots(&b, b_alice, doc, page).unwrap();
    assert_eq!(anns[0]["text"], "검토 부탁");
    assert!(!b.blobs.contains(&blob));
    assert!(share::remote_tile(&b, b_alice, doc, &blob, 0, 0).unwrap());
    let key = fastdesk_core::tile_cache::TileKey {
        blob: blob.clone(),
        page: 0,
        level: 0,
        tx: 0,
        ty: 0,
    };
    assert!(
        b.tiles.get(&key).is_some(),
        "the thumbnail is drawable on Bob's desk"
    );
    assert!(
        !share::remote_tile(&b, b_alice, doc, &blob, 0, 0).unwrap(),
        "fetched once"
    );
    // only pages of shared documents
    assert!(share::remote_tile(&b, b_alice, doc, &"0".repeat(64), 0, 0).is_err());
    assert!(share::remote_pages(&b, b_alice, doc + 999).is_err());

    // live: a new card shows up on the next look
    add_doc(&a, "자재 목록");
    assert_eq!(
        share::remote_docs(&b, b_alice, asys.workspace)
            .unwrap()
            .as_array()
            .unwrap()
            .len(),
        2
    );

    // copy to my canvas: editable, undoable, Alice's desk untouched
    let bsys = b.db.lock().system_folders().unwrap();
    let got = share::remote_take(
        &b,
        b_alice,
        &[doc],
        Some(bsys.workspace),
        Some((300.0, 120.0)),
    )
    .unwrap();
    assert_eq!(got.len(), 1);
    let mine = b.db.lock().document(got[0]).unwrap();
    assert_eq!(
        (mine.name.as_str(), mine.x, mine.y),
        ("공정표", 300.0, 120.0)
    );
    let p = b.db.lock().pages(got[0]).unwrap()[0].id;
    assert_eq!(b.db.lock().annotations(p).unwrap().len(), 1);
    assert!(b.blobs.contains(&blob));
    assert_eq!(a.db.lock().list_documents(asys.workspace).unwrap().len(), 2);
    assert!(b.db.lock().undo().unwrap().is_some());
    assert!(b
        .db
        .lock()
        .list_documents(bsys.workspace)
        .unwrap()
        .is_empty());

    // stop sharing → nothing to see; a desk that is not a collaborator sees nothing either
    share::set_folder_shared(&a, asys.workspace, false).unwrap();
    assert!(share::remote_docs(&b, b_alice, asys.workspace).is_err());
    share::set_folder_shared(&a, asys.workspace, true).unwrap();
    let (c_row, _) = share::create_invite(&c, "", "", "").unwrap();
    assert!(share::remote_folders(&c, c_row).is_err(), "not paired");

    share::stop(&a);
    share::stop(&b);
    share::stop(&c);
}

#[test]
fn chat_messages_and_documents_form_one_conversation() {
    let (da, db) = (tempfile::tempdir().unwrap(), tempfile::tempdir().unwrap());
    let (a, b) = (open_desk(da.path()), open_desk(db.path()));
    start(&a, free_port());
    start(&b, free_port());
    let (a_bob, b_alice) = pair(&a, &b);

    let sent = share::chat_send(&a, a_bob, "안녕하세요, 도면 확인 부탁드려요").unwrap();
    assert_eq!(
        (sent.kind.as_str(), sent.direction.as_str()),
        ("text", "out")
    );
    let got = b.events.wait_for(
        Duration::from_secs(10),
        |e| matches!(e, Event::Share { what, .. } if what == "chat"),
    );
    let Some(Event::Share { id, name, from, .. }) = got else {
        panic!("message never arrived")
    };
    assert_eq!(
        (id, name.as_str(), from.as_str()),
        (b_alice, "안녕하세요, 도면 확인 부탁드려요", "Alice")
    );
    assert!(wait_until(5, || share::chat_history(&a, a_bob, 50)
        .unwrap()[0]
        .status
        == "delivered"));
    let unread = share::chat_unread(&b).unwrap();
    assert_eq!(unread[0]["collaborator_id"].as_i64(), Some(b_alice));
    assert_eq!(unread[0]["count"].as_i64(), Some(1));
    share::chat_read(&b, b_alice).unwrap();
    assert!(share::chat_unread(&b).unwrap().is_empty());

    // a document sent during the conversation shows up in it, then a reply
    std::thread::sleep(Duration::from_millis(5));
    let doc = add_doc(&a, "평면도");
    share::send(&a, &[doc], &[a_bob], "", "fdesk").unwrap();
    assert!(wait_until(10, || share::chat_history(&b, b_alice, 50)
        .unwrap()
        .len()
        == 2));
    std::thread::sleep(Duration::from_millis(5));
    share::chat_send(&b, b_alice, "받았습니다 👍").unwrap();
    assert!(wait_until(10, || share::chat_history(&a, a_bob, 50)
        .unwrap()
        .len()
        == 3));
    let h = share::chat_history(&a, a_bob, 50).unwrap();
    let seq: Vec<(&str, &str, &str)> = h
        .iter()
        .map(|e| (e.kind.as_str(), e.direction.as_str(), e.body.as_str()))
        .collect();
    assert_eq!(
        seq,
        vec![
            ("text", "out", "안녕하세요, 도면 확인 부탁드려요"),
            ("doc", "out", "평면도"),
            ("text", "in", "받았습니다 👍"),
        ]
    );
    assert!(
        share::chat_send(&a, a_bob, "   ").is_err(),
        "empty messages are refused"
    );

    // offline: the message waits in the outbox and goes out when the peer is back
    share::stop(&b);
    let queued = share::chat_send(&a, a_bob, "나중에 보세요").unwrap();
    std::thread::sleep(Duration::from_millis(300));
    assert_eq!(
        share::chat_history(&a, a_bob, 50)
            .unwrap()
            .last()
            .unwrap()
            .status,
        "queued"
    );
    let port = share::collaborator(&a, a_bob).unwrap().addrs[0]
        .rsplit(':')
        .next()
        .unwrap()
        .parse()
        .unwrap();
    start(&b, port);
    assert!(wait_until(20, || share::chat_history(&a, a_bob, 50)
        .unwrap()
        .iter()
        .any(|e| e.id == queued.id
            && e.kind == "text"
            && e.status == "delivered")));
    assert_eq!(
        share::chat_history(&b, b_alice, 50)
            .unwrap()
            .last()
            .unwrap()
            .body,
        "나중에 보세요"
    );

    // removing the collaborator removes the conversation
    share::remove(&a, a_bob).unwrap();
    assert!(share::chat_history(&a, a_bob, 50)
        .unwrap()
        .iter()
        .all(|e| e.kind == "doc"));
}
