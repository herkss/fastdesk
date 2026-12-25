//! C ABI consumed by the Windows UI via P/Invoke.
//!
//! ```c
//! void*    fd_open(const char* root_utf8, const char* options_json);
//! void     fd_close(void* desk);
//! char*    fd_call(void* desk, const char* method, const char* args_json); // {"ok":…} | {"error":…}
//! void     fd_free_string(char* s);
//! int32_t  fd_tile(void* desk, const char* blob, uint32_t page, uint8_t level, uint32_t tx, uint32_t ty,
//!                  uint8_t* buf, uint32_t cap, uint32_t* w, uint32_t* h);  // 1 ready, 0 pending, -1 small buf, -2 error
//! ```
//! All strings are UTF-8. Every entry point catches panics so nothing unwinds into .NET.

use crate::desk::{Desk, DeskOptions, ImportOptions};
use crate::error::{FdError, Result};
use crate::model::*;
use crate::pdf_engine::{self, AnnotationMode, ImageFormat};
use crate::recipe_db::RecipeDb;
use crate::tile_cache::TileKey;
use serde::de::DeserializeOwned;
use serde::Deserialize;
use serde_json::{json, Value};
use std::ffi::{c_char, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;
use std::sync::Arc;

pub struct Handle {
    desk: Arc<Desk>,
}

unsafe fn cstr<'a>(p: *const c_char) -> &'a str {
    if p.is_null() {
        ""
    } else {
        CStr::from_ptr(p).to_str().unwrap_or("")
    }
}

fn to_c(s: String) -> *mut c_char {
    CString::new(s.replace('\0', ""))
        .map(CString::into_raw)
        .unwrap_or(std::ptr::null_mut())
}

/// Open (or create) a desk at `root`. Returns NULL on failure.
///
/// # Safety
/// `root` and `options` must be NULL or valid NUL-terminated UTF-8 strings.
#[no_mangle]
pub unsafe extern "C" fn fd_open(root: *const c_char, options: *const c_char) -> *mut Handle {
    let r = catch_unwind(|| {
        let root = cstr(root).to_string();
        let opts: DeskOptions = serde_json::from_str(cstr(options)).unwrap_or_default();
        Desk::open(PathBuf::from(root), opts)
            .ok()
            .map(|desk| Box::into_raw(Box::new(Handle { desk })))
    });
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `h` must come from `fd_open` and not be used afterwards.
#[no_mangle]
pub unsafe extern "C" fn fd_close(h: *mut Handle) {
    if !h.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| {
            let hb = Box::from_raw(h);
            hb.desk.stop_ingest();
            crate::share::stop(&hb.desk);
            drop(hb);
        }));
    }
}

/// # Safety
/// `s` must come from `fd_call` (or be NULL).
#[no_mangle]
pub unsafe extern "C" fn fd_free_string(s: *mut c_char) {
    if !s.is_null() {
        drop(CString::from_raw(s));
    }
}

/// # Safety
/// `h` from `fd_open`; strings NUL-terminated UTF-8.
#[no_mangle]
pub unsafe extern "C" fn fd_call(
    h: *mut Handle,
    method: *const c_char,
    args: *const c_char,
) -> *mut c_char {
    if h.is_null() {
        return to_c(json!({"error": "null handle"}).to_string());
    }
    let handle = &*h;
    let method = cstr(method).to_string();
    let args = cstr(args).to_string();
    let res = catch_unwind(AssertUnwindSafe(|| dispatch(&handle.desk, &method, &args)));
    let v = match res {
        Ok(Ok(v)) => json!({ "ok": v }),
        Ok(Err(e)) => json!({ "error": e.to_string() }),
        Err(_) => json!({ "error": format!("internal panic in {method}") }),
    };
    to_c(v.to_string())
}

/// Copy a tile (RGBA8, straight alpha) into `buf`. Non-blocking: 0 = queued, retry after a
/// `tile_ready` event.
///
/// # Safety
/// `buf` must be writable for `cap` bytes; `w`/`h` writable.
#[no_mangle]
pub unsafe extern "C" fn fd_tile(
    h: *mut Handle,
    blob: *const c_char,
    page: u32,
    level: u8,
    tx: u32,
    ty: u32,
    buf: *mut u8,
    cap: u32,
    w: *mut u32,
    hgt: *mut u32,
) -> i32 {
    if h.is_null() {
        return -2;
    }
    let handle = &*h;
    let key = TileKey {
        blob: cstr(blob).to_string(),
        page,
        level,
        tx,
        ty,
    };
    catch_unwind(AssertUnwindSafe(|| match handle.desk.tile(&key) {
        None => 0,
        Some(t) => {
            if !w.is_null() {
                *w = t.width;
            }
            if !hgt.is_null() {
                *hgt = t.height;
            }
            if buf.is_null() || (cap as usize) < t.rgba.len() {
                return -1;
            }
            std::ptr::copy_nonoverlapping(t.rgba.as_ptr(), buf, t.rgba.len());
            1
        }
    }))
    .unwrap_or(-2)
}

/// Library version (static string, do not free).
#[no_mangle]
pub extern "C" fn fd_version() -> *const c_char {
    concat!(env!("CARGO_PKG_VERSION"), "\0").as_ptr() as *const c_char
}

// --------------------------------------------------------------------------- dispatch

fn args<T: DeserializeOwned>(s: &str) -> Result<T> {
    let s = if s.trim().is_empty() { "{}" } else { s };
    serde_json::from_str(s).map_err(|e| FdError::Invalid(format!("bad arguments: {e}")))
}

fn ok<T: serde::Serialize>(v: T) -> Result<Value> {
    Ok(serde_json::to_value(v)?)
}

#[derive(Deserialize)]
struct IdArg {
    id: Id,
}
#[derive(Deserialize)]
struct IdsArg {
    ids: Vec<Id>,
}

fn with_db<T>(d: &Desk, f: impl FnOnce(&mut RecipeDb) -> Result<T>) -> Result<T> {
    let mut db = d.db.lock();
    f(&mut db)
}

fn new_pages_from_file(d: &Desk, path: &str) -> Result<Vec<NewPage>> {
    let bytes = std::fs::read(path)?;
    let probe = pdf_engine::probe(&bytes, false)?;
    let put = d.blobs.put_bytes(&bytes)?;
    let name = std::path::Path::new(path)
        .file_name()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_default();
    {
        let db = d.db.lock();
        db.register_blob(
            &put.sha256,
            put.size,
            probe.kind,
            &name,
            probe.pages.len() as u32,
        )?;
        db.register_blob_pages(&put.sha256, &probe.pages)?;
    }
    let pages: Vec<(String, u32)> = (0..probe.pages.len() as u32)
        .map(|i| (put.sha256.clone(), i))
        .collect();
    d.tiles.prefetch(&pages, true);
    Ok(probe
        .pages
        .iter()
        .enumerate()
        .map(|(i, (w, h))| NewPage {
            blob: put.sha256.clone(),
            src_index: i as u32,
            width: *w,
            height: *h,
        })
        .collect())
}

/// `share.*` — collaborators and document sharing (see [`crate::share`]).
fn share_dispatch(d: &Arc<Desk>, m: &str, a: &str) -> Result<Value> {
    use crate::share;
    let v: Value = if a.trim().is_empty() {
        json!({})
    } else {
        serde_json::from_str(a).map_err(|e| FdError::Invalid(format!("bad arguments: {e}")))?
    };
    let s = |k: &str| v.get(k).and_then(|x| x.as_str()).unwrap_or("").to_string();
    let id = || -> Result<Id> {
        v.get("id")
            .and_then(|x| x.as_i64())
            .ok_or_else(|| FdError::Invalid("missing id".into()))
    };
    let ids = |k: &str| -> Vec<Id> {
        v.get(k)
            .and_then(|x| x.as_array())
            .map(|a| a.iter().filter_map(|x| x.as_i64()).collect())
            .unwrap_or_default()
    };
    let num = |k: &str| -> Result<i64> {
        v.get(k)
            .and_then(|x| x.as_i64())
            .ok_or_else(|| FdError::Invalid(format!("missing {k}")))
    };
    let format = || {
        if s("format") == "pdf" {
            "pdf".to_string()
        } else {
            "fdesk".to_string()
        }
    };
    match m {
        "start" => {
            let o: share::StartOptions = serde_json::from_value(v.clone())?;
            ok(share::start(d, &o)?)
        }
        "stop" => {
            share::stop(d);
            ok(())
        }
        "identity" => ok(share::identity(d)?),
        "set_identity" => ok(share::set_identity(
            d,
            v.get("name").and_then(|x| x.as_str()),
            v.get("email").and_then(|x| x.as_str()),
            v.get("receive").and_then(|x| x.as_bool()),
        )?),
        "collaborators" => ok(share::collaborators(d)?),
        "nearby" => ok(share::nearby(d)?),
        "invite_nearby" => {
            let r = share::invite_nearby(d, &s("device"), &s("message"))?;
            changed(d, "share");
            ok(r)
        }
        "create_invite" => {
            let (id, code) = share::create_invite(d, &s("name"), &s("email"), &s("message"))?;
            changed(d, "share");
            ok(json!({"id": id, "code": code}))
        }
        "redeem" => {
            let r = share::redeem(d, &s("code"))?;
            changed(d, "share");
            ok(r)
        }
        "accept" => {
            let (delivered, code) = share::accept(d, id()?)?;
            changed(d, "share");
            ok(json!({"delivered": delivered, "code": code}))
        }
        "remove" => {
            share::remove(d, id()?)?;
            changed(d, "share");
            ok(())
        }
        "block" => {
            share::set_blocked(
                d,
                id()?,
                v.get("blocked").and_then(|x| x.as_bool()).unwrap_or(true),
            )?;
            changed(d, "share");
            ok(())
        }
        "rename" => ok(share::rename(d, id()?, &s("name"))?),
        "send" => {
            let r = share::send(d, &ids("ids"), &ids("to"), &s("message"), &format())?;
            changed(d, "share");
            ok(r)
        }
        "export_file" => {
            let to = v
                .get("to")
                .and_then(|x| x.as_i64())
                .ok_or_else(|| FdError::Invalid("missing to".into()))?;
            let r = share::export_file(
                d,
                id()?,
                to,
                &s("message"),
                &format(),
                std::path::Path::new(&s("path")),
            )?;
            changed(d, "share");
            ok(r)
        }
        "import_file" => ok(share::import_file(d, std::path::Path::new(&s("path")))?),
        // chat
        "chat_send" => ok(share::chat_send(d, num("to")?, &s("text"))?),
        "chat_history" => ok(share::chat_history(
            d,
            id()?,
            v.get("limit").and_then(|x| x.as_u64()).unwrap_or(500) as usize,
        )?),
        "chat_read" => ok(share::chat_read(d, id()?)?),
        "chat_unread" => ok(share::chat_unread(d)?),
        // shared canvas
        "shared_folders" => ok(share::shared_folders(d)?),
        "share_folder" => {
            share::set_folder_shared(
                d,
                id()?,
                v.get("on").and_then(|x| x.as_bool()).unwrap_or(true),
            )?;
            changed(d, "share");
            ok(())
        }
        "remote_folders" => ok(share::remote_folders(d, num("collab")?)?),
        "remote_docs" => ok(share::remote_docs(d, num("collab")?, num("folder")?)?),
        "remote_pages" => ok(share::remote_pages(d, num("collab")?, num("doc")?)?),
        "remote_annots" => ok(share::remote_annots(
            d,
            num("collab")?,
            num("doc")?,
            num("page")?,
        )?),
        "remote_tile" => ok(share::remote_tile(
            d,
            num("collab")?,
            num("doc")?,
            &s("blob"),
            num("src")? as u32,
            num("level").unwrap_or(0).clamp(0, 2) as u8,
        )?),
        "remote_take" => {
            let at = match (
                v.get("x").and_then(|x| x.as_f64()),
                v.get("y").and_then(|x| x.as_f64()),
            ) {
                (Some(x), Some(y)) => Some((x, y)),
                _ => None,
            };
            let r = share::remote_take(
                d,
                num("collab")?,
                &ids("ids"),
                v.get("folder").and_then(|x| x.as_i64()),
                at,
            )?;
            changed(d, "desk");
            ok(r)
        }
        "items" => ok(share::items(
            d,
            v.get("direction").and_then(|x| x.as_str()),
            v.get("collaborator").and_then(|x| x.as_i64()),
            v.get("limit").and_then(|x| x.as_i64()).unwrap_or(500),
        )?),
        "unread" => ok(share::unread(d)?),
        "mark_read" => {
            share::mark_read(
                d,
                &ids("ids"),
                v.get("all").and_then(|x| x.as_bool()).unwrap_or(false),
            )?;
            changed(d, "share");
            ok(())
        }
        "mark_doc_read" => {
            let r = share::mark_doc_read(d, id()?)?;
            if r {
                changed(d, "share");
            }
            ok(r)
        }
        "retry" => ok(share::retry(d, id()?)?),
        "cancel" => ok(share::cancel(d, id()?)?),
        "forget" => {
            share::forget(d, &ids("ids"))?;
            changed(d, "share");
            ok(())
        }
        _ => Err(FdError::Invalid(format!("unknown method share.{m}"))),
    }
}

fn changed(d: &Desk, what: &str) {
    d.events
        .emit(crate::events::Event::Changed { what: what.into() });
}

pub fn dispatch(d: &Arc<Desk>, method: &str, a: &str) -> Result<Value> {
    if let Some(m) = method.strip_prefix("share.") {
        return share_dispatch(d, m, a);
    }
    match method {
        "status" => ok(d.status()),
        "events.poll" => {
            #[derive(Deserialize, Default)]
            #[serde(default)]
            struct A {
                max: Option<usize>,
            }
            let x: A = args(a)?;
            ok(d.events.drain(x.max.unwrap_or(256)))
        }

        // ---------------------------------------------------------------- folders
        "folders.list" => ok(d.db.lock().list_folders()?),
        "folders.system" => ok(d.db.lock().system_folders()?),
        "folders.create" => {
            #[derive(Deserialize)]
            struct A {
                parent: Option<Id>,
                name: String,
                #[serde(default)]
                kind: Option<FolderKind>,
                #[serde(default)]
                link_path: Option<String>,
            }
            let x: A = args(a)?;
            let kind = x.kind.unwrap_or(if x.link_path.is_some() {
                FolderKind::Link
            } else {
                FolderKind::User
            });
            ok(with_db(d, |db| {
                db.create_folder(x.parent, &x.name, kind, x.link_path.as_deref())
            })?)
        }
        "folders.rename" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                name: String,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.rename_folder(x.id, &x.name))?)
        }
        "folders.delete" => {
            let x: IdArg = args(a)?;
            ok(with_db(d, |db| db.delete_folder(x.id))?)
        }
        "link.list" => {
            let x: IdArg = args(a)?;
            ok(d.list_link_folder(x.id)?)
        }
        "pages.upright" => {
            let x: IdsArg = args(a)?;
            ok(d.upright_pages(&x.ids)?)
        }
        "pages.set_rotations" => {
            #[derive(Deserialize)]
            struct A {
                items: Vec<(Id, i32)>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.set_rotations("Turn upright", &x.items))?)
        }
        "view.open" => {
            #[derive(Deserialize)]
            struct A {
                path: String,
            }
            let x: A = args(a)?;
            ok(d.open_for_viewing(std::path::Path::new(&x.path))?)
        }
        "view.close" => {
            #[derive(Deserialize)]
            struct A {
                #[serde(default)]
                ids: Option<Vec<Id>>,
            }
            let x: A = args(a)?;
            ok(d.close_viewing(x.ids.as_deref())?)
        }
        "fs.list" => {
            #[derive(Deserialize)]
            struct A {
                path: String,
            }
            let x: A = args(a)?;
            ok(crate::desk::list_dir(std::path::Path::new(&x.path))?)
        }

        // ---------------------------------------------------------------- documents
        "docs.list" => {
            #[derive(Deserialize)]
            struct A {
                folder: Id,
            }
            let x: A = args(a)?;
            ok(d.db.lock().list_documents(x.folder)?)
        }
        "docs.by_tag" => {
            #[derive(Deserialize)]
            struct A {
                tag: String,
            }
            let x: A = args(a)?;
            ok(d.db.lock().documents_with_tag(&x.tag)?)
        }
        "docs.get" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().document(x.id)?)
        }
        "docs.properties" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().document_properties(x.id)?)
        }
        "docs.children" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().binder_children(x.id)?)
        }
        "docs.rename" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                name: String,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.rename_document(x.id, &x.name))?)
        }
        "docs.set_positions" => {
            #[derive(Deserialize)]
            struct A {
                moves: Vec<(Id, f64, f64)>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.set_positions(&x.moves))?)
        }
        "docs.move_to_folder" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                folder: Id,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.move_to_folder(&x.ids, x.folder))?)
        }
        "docs.trash" => {
            let x: IdsArg = args(a)?;
            ok(with_db(d, |db| db.trash(&x.ids))?)
        }
        "docs.restore" => {
            let x: IdsArg = args(a)?;
            ok(with_db(d, |db| db.restore_from_trash(&x.ids))?)
        }
        "trash.empty" => {
            let n = with_db(d, |db| db.empty_trash())?;
            let _ = d.collect_garbage();
            ok(n)
        }
        "docs.bind" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                #[serde(default)]
                name: Option<String>,
                #[serde(default)]
                at: Option<Id>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| {
                db.bind_at(&x.ids, x.name.as_deref(), x.at)
            })?)
        }
        "docs.duplicate" => {
            #[derive(Deserialize)]
            struct A {
                items: Vec<(Id, f64, f64)>,
                #[serde(default)]
                folder: Option<Id>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.duplicate_into(&x.items, x.folder))?)
        }
        "docs.delete" => {
            let x: IdsArg = args(a)?;
            let n = with_db(d, |db| db.delete_permanently(&x.ids))?;
            let _ = d.collect_garbage();
            ok(n)
        }
        "docs.unbind" => {
            let x: IdArg = args(a)?;
            ok(with_db(d, |db| db.unbind(x.id))?)
        }
        "docs.reorder_binder" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                order: Vec<Id>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.reorder_binder(x.id, &x.order))?)
        }
        "docs.print_to_desk" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                #[serde(default)]
                folder: Option<Id>,
            }
            let x: A = args(a)?;
            ok(d.print_to_desk(x.id, x.folder)?)
        }
        "docs.print_on_paper" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                #[serde(default)]
                folder: Option<Id>,
                /// Short and long side of the paper in points, and its name (「A3」).
                short: f64,
                long: f64,
                name: String,
            }
            let x: A = args(a)?;
            if !(x.short > 10.0 && x.long >= x.short && x.long < 20000.0) {
                return Err(FdError::Invalid("paper size".into()));
            }
            ok(d.print_to_desk_on(x.id, x.folder, Some((x.short, x.long, &x.name)))?)
        }
        "docs.add_to_binder" => {
            #[derive(Deserialize)]
            struct A {
                binder: Id,
                ids: Vec<Id>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.add_to_binder(x.binder, &x.ids))?)
        }
        "docs.merge" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                #[serde(default)]
                name: Option<String>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.merge(&x.ids, x.name.as_deref()))?)
        }
        "docs.split" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                at: Vec<usize>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.split(x.id, &x.at))?)
        }
        "docs.split_every" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                n: usize,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.split_every(x.id, x.n))?)
        }
        "docs.arrange" => {
            #[derive(Deserialize)]
            struct A {
                folder: Id,
                #[serde(default)]
                ids: Option<Vec<Id>>,
                mode: ArrangeMode,
                #[serde(default = "sort_none")]
                sort: SortKey,
                #[serde(default = "six")]
                columns: usize,
            }
            fn sort_none() -> SortKey {
                SortKey::None
            }
            fn six() -> usize {
                6
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| {
                db.arrange(x.folder, x.ids.as_deref(), x.mode, x.sort, x.columns)
            })?)
        }
        "docs.numbering" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                numbering: Option<PageNumbering>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| {
                db.set_page_numbering(x.id, x.numbering.as_ref())
            })?)
        }

        // ---------------------------------------------------------------- pages
        "pages.list" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().pages(x.id)?)
        }
        "pages.extract" => {
            #[derive(Deserialize)]
            struct A {
                page_ids: Vec<Id>,
                #[serde(default)]
                name: Option<String>,
                #[serde(default)]
                remove: bool,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| {
                db.extract_pages(&x.page_ids, x.name.as_deref(), x.remove)
            })?)
        }
        "pages.reorder" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                order: Vec<Id>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.reorder_pages(x.id, &x.order))?)
        }
        "pages.move" => {
            #[derive(Deserialize)]
            struct A {
                page_ids: Vec<Id>,
                target: Id,
                index: usize,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| {
                db.move_pages(&x.page_ids, x.target, x.index)
            })?)
        }
        "pages.insert_file" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                index: usize,
                path: String,
            }
            let x: A = args(a)?;
            let pages = new_pages_from_file(d, &x.path)?;
            ok(with_db(d, |db| db.insert_pages(x.id, x.index, &pages))?)
        }
        "pages.replace_file" => {
            #[derive(Deserialize)]
            struct A {
                page: Id,
                path: String,
                #[serde(default)]
                src_index: usize,
            }
            let x: A = args(a)?;
            let pages = new_pages_from_file(d, &x.path)?;
            let p = pages
                .get(x.src_index)
                .ok_or_else(|| FdError::Invalid("src_index out of range".into()))?;
            ok(with_db(d, |db| db.replace_page(x.page, p))?)
        }
        "pages.delete" => {
            let x: IdsArg = args(a)?;
            ok(with_db(d, |db| db.delete_pages(&x.ids))?)
        }
        "pages.rotate" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                delta: i32,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.rotate_pages(&x.ids, x.delta))?)
        }
        "pages.crop" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                crop: Option<Rect>,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.crop_page(x.id, x.crop))?)
        }
        "pages.text" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().page_text(x.id)?)
        }

        // ---------------------------------------------------------------- annotations
        "annots.list" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().annotations(x.id)?)
        }
        "annots.add" => {
            #[derive(Deserialize)]
            struct A {
                page: Id,
                annotation: AnnotationKind,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.add_annotation(x.page, &x.annotation))?)
        }
        "annots.update" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                annotation: AnnotationKind,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.update_annotation(x.id, &x.annotation))?)
        }
        "annots.move" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                dx: f64,
                dy: f64,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.move_annotations(&x.ids, x.dx, x.dy))?)
        }
        "annots.delete" => {
            let x: IdsArg = args(a)?;
            ok(with_db(d, |db| db.delete_annotations(&x.ids))?)
        }
        "annots.restack" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                front: bool,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.restack_annotation(x.id, x.front))?)
        }
        "blobs.page_size" => {
            #[derive(Deserialize)]
            struct A {
                blob: String,
                #[serde(default)]
                index: usize,
            }
            let x: A = args(a)?;
            let sizes = d.db.lock().blob_pages(&x.blob)?;
            let (w, h) = sizes
                .get(x.index)
                .copied()
                .ok_or_else(|| FdError::NotFound(format!("blob {}", x.blob)))?;
            ok(json!({ "width": w, "height": h }))
        }
        "blobs.put_image" => {
            #[derive(Deserialize)]
            struct A {
                path: String,
            }
            let x: A = args(a)?;
            let bytes = std::fs::read(&x.path)?;
            image::guess_format(&bytes).map_err(|_| FdError::Invalid("not an image".into()))?;
            let dims = pdf_engine::image_page_dims(&bytes)?;
            let put = d.blobs.put_bytes(&bytes)?;
            let db = d.db.lock();
            db.register_blob(
                &put.sha256,
                put.size,
                SourceKind::Image,
                &x.path,
                dims.len() as u32,
            )?;
            db.register_blob_pages(
                &put.sha256,
                &dims
                    .iter()
                    .map(|(w, h)| pdf_engine::image_points(*w, *h))
                    .collect::<Vec<_>>(),
            )?;
            ok(json!({ "blob": put.sha256, "width": dims[0].0, "height": dims[0].1 }))
        }

        // ---------------------------------------------------------------- tags / undo / search
        "tags.list" => ok(d.db.lock().list_tags()?),
        "tags.add" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                tag: String,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.add_tag(&x.ids, &x.tag))?)
        }
        "tags.remove" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                tag: String,
            }
            let x: A = args(a)?;
            ok(with_db(d, |db| db.remove_tag(&x.ids, &x.tag))?)
        }
        "undo" => {
            let r = with_db(d, |db| db.undo())?;
            changed(d, "undo");
            ok(r)
        }
        "redo" => {
            let r = with_db(d, |db| db.redo())?;
            changed(d, "redo");
            ok(r)
        }
        "history" => {
            let (u, r) = d.db.lock().history()?;
            ok(json!({ "undo": u, "redo": r }))
        }
        "search" => {
            #[derive(Deserialize)]
            struct A {
                q: String,
                #[serde(default)]
                limit: Option<usize>,
            }
            let x: A = args(a)?;
            ok(d.db.lock().search(&x.q, x.limit.unwrap_or(200))?)
        }

        // ---------------------------------------------------------------- import / export
        "import.files" => {
            #[derive(Deserialize)]
            struct A {
                paths: Vec<String>,
                #[serde(flatten)]
                opts: ImportOptions,
            }
            let x: A = args(a)?;
            let mut ids = vec![];
            let mut errors = vec![];
            for p in &x.paths {
                match d.import_file(std::path::Path::new(p), &x.opts) {
                    Ok(id) => ids.push(id),
                    Err(e) => errors.push(format!("{p}: {e}")),
                }
            }
            ok(json!({ "ids": ids, "errors": errors }))
        }
        "docs.create_blank" => {
            #[derive(Deserialize)]
            struct A {
                name: String,
                width: f64,
                height: f64,
                #[serde(default = "one")]
                count: usize,
                #[serde(flatten)]
                opts: ImportOptions,
            }
            fn one() -> usize {
                1
            }
            let x: A = args(a)?;
            ok(d.create_blank(&x.name, (x.width, x.height), x.count, &x.opts)?)
        }
        "import.scan" => {
            #[derive(Deserialize)]
            struct A {
                paths: Vec<String>,
                #[serde(default)]
                name: Option<String>,
                #[serde(default)]
                auto_ocr: bool,
            }
            let x: A = args(a)?;
            let files: Vec<PathBuf> = x.paths.iter().map(PathBuf::from).collect();
            ok(d.import_scan(&files, x.name.as_deref(), x.auto_ocr)?)
        }
        "export.pdf" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                path: String,
                #[serde(default = "flat")]
                mode: AnnotationMode,
            }
            fn flat() -> AnnotationMode {
                AnnotationMode::Flatten
            }
            let x: A = args(a)?;
            ok(d.export_pdf(&x.ids, std::path::Path::new(&x.path), x.mode)?)
        }
        "export.pdf_package" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                path: String,
            }
            let x: A = args(a)?;
            ok(d.export_pdf_editable_package(&x.ids, std::path::Path::new(&x.path))?)
        }
        "export.images" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                dir: String,
                format: ImageFormat,
                #[serde(default = "dpi")]
                dpi: f64,
            }
            fn dpi() -> f64 {
                200.0
            }
            let x: A = args(a)?;
            ok(d.export_images(&x.ids, std::path::Path::new(&x.dir), x.format, x.dpi)?)
        }
        "package.save" => {
            #[derive(Deserialize)]
            struct A {
                ids: Vec<Id>,
                path: String,
            }
            let x: A = args(a)?;
            ok(d.save_package(&x.ids, std::path::Path::new(&x.path))?)
        }
        "package.restore" => {
            #[derive(Deserialize)]
            struct A {
                path: String,
                #[serde(default)]
                folder: Option<Id>,
            }
            let x: A = args(a)?;
            ok(d.restore_package(std::path::Path::new(&x.path), x.folder)?)
        }

        // ---------------------------------------------------------------- OCR / ingest / settings
        "ocr.document" => {
            #[derive(Deserialize)]
            struct A {
                id: Id,
                #[serde(default)]
                force: bool,
            }
            let x: A = args(a)?;
            ok(d.ocr_document(x.id, x.force)?)
        }
        "ocr.library" => ok(d.db.lock().ocr_library()?),
        "ocr.document_text" => {
            let x: IdArg = args(a)?;
            ok(d.db.lock().document_text(x.id)?)
        }
        "ocr.set_text" => {
            #[derive(Deserialize)]
            struct A {
                page: Id,
                text: String,
                #[serde(default)]
                source: Option<String>,
                #[serde(default)]
                lang: Option<String>,
            }
            let x: A = args(a)?;
            d.db.lock().set_page_text(
                x.page,
                x.source.as_deref().unwrap_or("windows-ocr"),
                x.lang.as_deref(),
                &x.text,
            )?;
            ok(())
        }
        "ocr.set_langs" => {
            #[derive(Deserialize)]
            struct A {
                langs: String,
            }
            let x: A = args(a)?;
            d.set_ocr_langs(&x.langs);
            ok(())
        }
        "watch.list" => ok(d.db.lock().watched_folders()?),
        "watch.add" => {
            #[derive(Deserialize)]
            struct A {
                path: String,
                target: Id,
                #[serde(default)]
                tags: Vec<String>,
                #[serde(default)]
                auto_ocr: bool,
            }
            let x: A = args(a)?;
            let id =
                d.db.lock()
                    .add_watched_folder(&x.path, x.target, &x.tags, x.auto_ocr)?;
            d.reload_watches();
            ok(id)
        }
        "watch.remove" => {
            let x: IdArg = args(a)?;
            d.db.lock().remove_watched_folder(x.id)?;
            d.reload_watches();
            ok(())
        }
        "ingest.start" => ok(d.start_ingest()?),
        "ingest.stop" => {
            d.stop_ingest();
            ok(())
        }
        "settings.get" => {
            #[derive(Deserialize)]
            struct A {
                key: String,
            }
            let x: A = args(a)?;
            ok(d.db.lock().setting(&x.key)?)
        }
        "settings.set" => {
            #[derive(Deserialize)]
            struct A {
                key: String,
                value: String,
            }
            let x: A = args(a)?;
            ok(d.db.lock().set_setting(&x.key, &x.value)?)
        }
        "tiles.request" => {
            #[derive(Deserialize)]
            struct A {
                keys: Vec<(String, u32, u8)>,
            }
            let x: A = args(a)?;
            d.request_tiles(&x.keys);
            ok(())
        }
        "tiles.cancel_visible" => {
            d.tiles.cancel_visible();
            ok(())
        }
        "render.page_png" => {
            #[derive(Deserialize)]
            struct A {
                page: Id,
                path: String,
                #[serde(default)]
                dpi: Option<f64>,
                #[serde(default)]
                annotated: bool,
            }
            let x: A = args(a)?;
            let path = std::path::Path::new(&x.path);
            let dpi = x.dpi.unwrap_or(300.0);
            let (w, h) = if x.annotated {
                d.render_page_png_annotated(x.page, dpi, path)?
            } else {
                d.render_page_png(x.page, dpi, path)?
            };
            ok(json!({ "width": w, "height": h }))
        }
        "render.pages_png" => {
            #[derive(Deserialize)]
            struct P {
                id: Id,
                dpi: f64,
            }
            #[derive(Deserialize)]
            struct A {
                doc: Id,
                pages: Vec<P>,
                dir: String,
            }
            let x: A = args(a)?;
            let pages: Vec<(Id, f64)> = x.pages.iter().map(|p| (p.id, p.dpi)).collect();
            let out = d.render_pages_png(x.doc, &pages, std::path::Path::new(&x.dir))?;
            ok(out
                .into_iter()
                .map(|(p, w, h)| json!({ "path": p, "width": w, "height": h }))
                .collect::<Vec<_>>())
        }
        "render.region_png" => {
            #[derive(Deserialize)]
            struct A {
                page: Id,
                path: String,
                #[serde(default)]
                dpi: Option<f64>,
                x: f64,
                y: f64,
                w: f64,
                h: f64,
            }
            let x: A = args(a)?;
            let (w, h) = d.render_region_png(
                x.page,
                x.dpi.unwrap_or(220.0).clamp(36.0, 600.0),
                (x.x, x.y, x.w, x.h),
                std::path::Path::new(&x.path),
            )?;
            ok(json!({ "width": w, "height": h }))
        }
        "gc" => ok(d.collect_garbage()?),
        other => Err(FdError::Invalid(format!("unknown method '{other}'"))),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_roundtrip() {
        let dir = tempfile::tempdir().unwrap();
        let root = CString::new(dir.path().to_string_lossy().as_bytes()).unwrap();
        unsafe {
            let h = fd_open(root.as_ptr(), std::ptr::null());
            assert!(!h.is_null());
            let call = |m: &str, a: &str| -> Value {
                let m = CString::new(m).unwrap();
                let a = CString::new(a).unwrap();
                let p = fd_call(h, m.as_ptr(), a.as_ptr());
                let s = CStr::from_ptr(p).to_str().unwrap().to_string();
                fd_free_string(p);
                serde_json::from_str(&s).unwrap()
            };
            let sys = call("folders.system", "");
            let ws = sys["ok"]["workspace"].as_i64().unwrap();
            let f = call(
                "folders.create",
                &format!(r#"{{"parent":{ws},"name":"한글 폴더"}}"#),
            );
            assert!(f["ok"].as_i64().is_some());
            let folders = call("folders.list", "");
            assert!(folders["ok"]
                .as_array()
                .unwrap()
                .iter()
                .any(|x| x["name"] == "한글 폴더"));
            assert!(call("nope", "")["error"]
                .as_str()
                .unwrap()
                .contains("unknown"));
            assert!(call("docs.get", r#"{"id": 999}"#)["error"].is_string());
            assert!(call("docs.get", "not json")["error"]
                .as_str()
                .unwrap()
                .contains("bad arguments"));
            assert_eq!(call("undo", "")["ok"], "Create folder");
            let mut w = 0u32;
            let mut hh = 0u32;
            let blob = CString::new("0".repeat(64)).unwrap();
            assert_eq!(
                fd_tile(
                    h,
                    blob.as_ptr(),
                    0,
                    0,
                    0,
                    0,
                    std::ptr::null_mut(),
                    0,
                    &mut w,
                    &mut hh
                ),
                0
            );
            fd_close(h);
        }
    }
}
