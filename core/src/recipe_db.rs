//! SQLite recipe database (WAL + FTS5).
//!
//! Every edit is recorded as references/coordinates only — source blobs are never touched.
//! Undo/Redo uses the classic SQLite pattern: triggers on every tracked table append the
//! *inverse* SQL statement to `undo_log`; a user-visible step is a contiguous range of log
//! rows registered in `undo_stack`. Undoing a step replays its inverse statements in reverse
//! order, which in turn makes the triggers emit the redo statements.

use crate::error::{invalid, FdError, Result};
use crate::model::*;
use rusqlite::{params, Connection, OptionalExtension, Transaction, TransactionBehavior};
use std::collections::{HashMap, HashSet};
use std::path::Path;

pub const CARD_W: f64 = 150.0;
pub const CARD_H: f64 = 200.0;
pub const CARD_GAP: f64 = 30.0;
const STACK_OFFSET: f64 = 14.0;
/// DocuWorks-style "spread" after unbinding: each document steps down-right, slightly
/// overlapping the previous one so every title stays readable.
pub const SPREAD_DX: f64 = 34.0;
pub const SPREAD_DY: f64 = 30.0;
const DEFAULT_MAX_UNDO: i64 = 500;

/// Tables whose changes are captured by undo triggers.
const TRACKED: &[&str] = &[
    "folders",
    "documents",
    "binders",
    "pages",
    "annotations",
    "tags",
    "doc_tags",
];

const SCHEMA: &str = r#"
CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
CREATE TABLE IF NOT EXISTS folders(
    id INTEGER PRIMARY KEY,
    parent_id INTEGER,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    link_path TEXT,
    sort INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS blobs(
    sha256 TEXT PRIMARY KEY,
    size INTEGER NOT NULL,
    source_kind TEXT NOT NULL,
    orig_name TEXT,
    page_count INTEGER NOT NULL,
    created INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS blob_pages(
    sha256 TEXT NOT NULL,
    idx INTEGER NOT NULL,
    width REAL NOT NULL,
    height REAL NOT NULL,
    PRIMARY KEY(sha256, idx)
);
CREATE TABLE IF NOT EXISTS documents(
    id INTEGER PRIMARY KEY,
    folder_id INTEGER,
    kind TEXT NOT NULL DEFAULT 'doc',
    name TEXT NOT NULL,
    x REAL NOT NULL DEFAULT 0,
    y REAL NOT NULL DEFAULT 0,
    z INTEGER NOT NULL DEFAULT 0,
    created INTEGER NOT NULL,
    modified INTEGER NOT NULL,
    trashed_from INTEGER,
    numbering TEXT
);
CREATE INDEX IF NOT EXISTS documents_folder ON documents(folder_id);
CREATE TABLE IF NOT EXISTS binders(
    binder_id INTEGER NOT NULL,
    doc_id INTEGER NOT NULL UNIQUE,
    ord INTEGER NOT NULL,
    PRIMARY KEY(binder_id, doc_id)
);
CREATE TABLE IF NOT EXISTS pages(
    id INTEGER PRIMARY KEY,
    doc_id INTEGER NOT NULL,
    ord INTEGER NOT NULL,
    blob TEXT NOT NULL,
    src_index INTEGER NOT NULL,
    width REAL NOT NULL,
    height REAL NOT NULL,
    rotation INTEGER NOT NULL DEFAULT 0,
    crop_x REAL, crop_y REAL, crop_w REAL, crop_h REAL
);
CREATE INDEX IF NOT EXISTS pages_doc ON pages(doc_id, ord);
CREATE TABLE IF NOT EXISTS annotations(
    id INTEGER PRIMARY KEY,
    page_id INTEGER NOT NULL,
    kind TEXT NOT NULL,
    z INTEGER NOT NULL DEFAULT 0,
    data TEXT NOT NULL,
    created INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS annotations_page ON annotations(page_id, z);
CREATE TABLE IF NOT EXISTS tags(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
CREATE TABLE IF NOT EXISTS doc_tags(doc_id INTEGER NOT NULL, tag_id INTEGER NOT NULL, PRIMARY KEY(doc_id, tag_id));
CREATE TABLE IF NOT EXISTS ocr_text(
    page_id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    lang TEXT,
    text TEXT NOT NULL,
    updated INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS watched_folders(
    id INTEGER PRIMARY KEY,
    path TEXT NOT NULL UNIQUE,
    target_folder_id INTEGER NOT NULL,
    tags TEXT NOT NULL DEFAULT '[]',
    auto_ocr INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS imported_files(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, doc_id INTEGER);
CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS collaborators(
    id INTEGER PRIMARY KEY,
    device TEXT UNIQUE,
    name TEXT NOT NULL DEFAULT '',
    email TEXT NOT NULL DEFAULT '',
    public TEXT,
    status TEXT NOT NULL,
    token TEXT,
    addrs TEXT NOT NULL DEFAULT '[]',
    message TEXT NOT NULL DEFAULT '',
    last_seen INTEGER NOT NULL DEFAULT 0,
    created INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS share_items(
    id INTEGER PRIMARY KEY,
    transfer TEXT NOT NULL,
    direction TEXT NOT NULL,
    collab_id INTEGER NOT NULL,
    peer_name TEXT NOT NULL DEFAULT '',
    name TEXT NOT NULL,
    message TEXT NOT NULL DEFAULT '',
    format TEXT NOT NULL,
    pages INTEGER NOT NULL DEFAULT 0,
    size INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL,
    error TEXT,
    doc_id INTEGER,
    unread INTEGER NOT NULL DEFAULT 0,
    attempts INTEGER NOT NULL DEFAULT 0,
    created INTEGER NOT NULL,
    updated INTEGER NOT NULL,
    UNIQUE(transfer, direction, collab_id)
);
CREATE TABLE IF NOT EXISTS chat_messages(
    id INTEGER PRIMARY KEY,
    msg TEXT NOT NULL,
    direction TEXT NOT NULL,
    collab_id INTEGER NOT NULL,
    body TEXT NOT NULL,
    status TEXT NOT NULL,
    error TEXT,
    unread INTEGER NOT NULL DEFAULT 0,
    attempts INTEGER NOT NULL DEFAULT 0,
    created INTEGER NOT NULL,
    updated INTEGER NOT NULL,
    UNIQUE(msg, direction, collab_id)
);
CREATE INDEX IF NOT EXISTS chat_by_collab ON chat_messages(collab_id, created);
CREATE TABLE IF NOT EXISTS undo_log(seq INTEGER PRIMARY KEY AUTOINCREMENT, sql TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS undo_stack(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL,
    label TEXT NOT NULL,
    after_seq INTEGER NOT NULL,
    last_seq INTEGER NOT NULL
);
-- rowid scheme: name = doc_id*4+1, ocr = page_id*4+2, tag = doc_tags.rowid*4+3
CREATE VIRTUAL TABLE IF NOT EXISTS search_fts USING fts5(field UNINDEXED, ref_id UNINDEXED, body, tokenize='trigram');

CREATE TRIGGER IF NOT EXISTS fts_doc_ins AFTER INSERT ON documents BEGIN
  INSERT INTO search_fts(rowid, field, ref_id, body) VALUES(new.id*4+1, 'name', new.id, new.name);
END;
CREATE TRIGGER IF NOT EXISTS fts_doc_upd AFTER UPDATE OF name ON documents BEGIN
  DELETE FROM search_fts WHERE rowid = old.id*4+1;
  INSERT INTO search_fts(rowid, field, ref_id, body) VALUES(new.id*4+1, 'name', new.id, new.name);
END;
CREATE TRIGGER IF NOT EXISTS fts_doc_del AFTER DELETE ON documents BEGIN
  DELETE FROM search_fts WHERE rowid = old.id*4+1;
END;
CREATE TRIGGER IF NOT EXISTS fts_ocr_ins AFTER INSERT ON ocr_text BEGIN
  INSERT INTO search_fts(rowid, field, ref_id, body) VALUES(new.page_id*4+2, 'ocr', new.page_id, new.text);
END;
CREATE TRIGGER IF NOT EXISTS fts_ocr_upd AFTER UPDATE ON ocr_text BEGIN
  DELETE FROM search_fts WHERE rowid = old.page_id*4+2;
  INSERT INTO search_fts(rowid, field, ref_id, body) VALUES(new.page_id*4+2, 'ocr', new.page_id, new.text);
END;
CREATE TRIGGER IF NOT EXISTS fts_ocr_del AFTER DELETE ON ocr_text BEGIN
  DELETE FROM search_fts WHERE rowid = old.page_id*4+2;
END;
CREATE TRIGGER IF NOT EXISTS fts_tag_ins AFTER INSERT ON doc_tags BEGIN
  INSERT INTO search_fts(rowid, field, ref_id, body)
    VALUES(new.rowid*4+3, 'tag', new.doc_id, (SELECT name FROM tags WHERE id = new.tag_id));
END;
CREATE TRIGGER IF NOT EXISTS fts_tag_del AFTER DELETE ON doc_tags BEGIN
  DELETE FROM search_fts WHERE rowid = old.rowid*4+3;
END;
"#;

pub struct RecipeDb {
    conn: Connection,
    max_undo: i64,
    /// While set, steps commit without an undo entry (documents arriving from collaborators,
    /// the 보낸 문서 copy): Ctrl+Z must never make a received document disappear.
    untracked: bool,
}

/// Well-known folder ids created on first open.
#[derive(Debug, Clone, Copy, serde::Serialize)]
pub struct SystemFolders {
    pub workspace: Id,
    pub inbox: Id,
    pub links: Id,
    pub tags: Id,
    pub trash: Id,
    pub received: Id,
    pub sent: Id,
}

fn row_page(r: &rusqlite::Row) -> rusqlite::Result<Page> {
    let cx: Option<f64> = r.get(8)?;
    let crop = match cx {
        Some(x) => Some(Rect {
            x,
            y: r.get(9)?,
            w: r.get(10)?,
            h: r.get(11)?,
        }),
        None => None,
    };
    Ok(Page {
        id: r.get(0)?,
        doc_id: r.get(1)?,
        ord: r.get(2)?,
        blob: r.get(3)?,
        src_index: r.get(4)?,
        width: r.get(5)?,
        height: r.get(6)?,
        rotation: r.get(7)?,
        crop,
    })
}

const PAGE_COLS: &str = "p.id, p.doc_id, p.ord, p.blob, p.src_index, p.width, p.height, p.rotation, p.crop_x, p.crop_y, p.crop_w, p.crop_h";

fn max_seq(c: &Connection) -> Result<i64> {
    Ok(
        c.query_row("SELECT COALESCE(MAX(seq), 0) FROM undo_log", [], |r| {
            r.get(0)
        })?,
    )
}

fn norm_rotation(r: i32) -> i32 {
    r.rem_euclid(360)
}

impl RecipeDb {
    pub fn open(path: &Path) -> Result<Self> {
        let conn = Connection::open(path)?;
        Self::init(conn)
    }

    pub fn open_in_memory() -> Result<Self> {
        Self::init(Connection::open_in_memory()?)
    }

    fn init(conn: Connection) -> Result<Self> {
        conn.execute_batch(
            "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;
             PRAGMA foreign_keys=OFF; PRAGMA cache_size=-65536; PRAGMA busy_timeout=5000;",
        )?;
        conn.execute_batch(SCHEMA)?;
        let mut db = Self {
            conn,
            max_undo: DEFAULT_MAX_UNDO,
            untracked: false,
        };
        db.install_undo_triggers()?;
        db.ensure_system_folders()?;
        db.clamp_positions()?;
        Ok(db)
    }

    pub fn conn(&self) -> &Connection {
        &self.conn
    }

    pub fn set_max_undo(&mut self, n: i64) {
        self.max_undo = n.max(1);
    }

    /// Generate per-column undo triggers from the live table definitions.
    fn install_undo_triggers(&mut self) -> Result<()> {
        let mut sql = String::new();
        for t in TRACKED {
            let cols: Vec<String> = {
                let mut st = self.conn.prepare(&format!("PRAGMA table_info({t})"))?;
                let v = st
                    .query_map([], |r| r.get::<_, String>(1))?
                    .collect::<rusqlite::Result<Vec<_>>>()?;
                v
            };
            // INSERT → DELETE
            sql += &format!(
                "CREATE TRIGGER IF NOT EXISTS _undo_{t}_ins AFTER INSERT ON {t} BEGIN \
                 INSERT INTO undo_log(sql) VALUES('DELETE FROM {t} WHERE rowid='||new.rowid); END;\n"
            );
            // DELETE → INSERT (full row, explicit rowid)
            let names = cols.join(",");
            let vals = cols
                .iter()
                .map(|c| format!("quote(old.{c})"))
                .collect::<Vec<_>>()
                .join("||','||");
            sql += &format!(
                "CREATE TRIGGER IF NOT EXISTS _undo_{t}_del BEFORE DELETE ON {t} BEGIN \
                 INSERT INTO undo_log(sql) VALUES('INSERT INTO {t}(rowid,{names}) VALUES('||old.rowid||','||{vals}||')'); END;\n"
            );
            // UPDATE → per-column restore, only when the value actually changed
            for c in &cols {
                sql += &format!(
                    "CREATE TRIGGER IF NOT EXISTS _undo_{t}_upd_{c} AFTER UPDATE OF {c} ON {t} \
                     WHEN old.{c} IS NOT new.{c} BEGIN \
                     INSERT INTO undo_log(sql) VALUES('UPDATE {t} SET {c}='||quote(old.{c})||' WHERE rowid='||old.rowid); END;\n"
                );
            }
        }
        self.conn.execute_batch(&sql)?;
        Ok(())
    }

    fn ensure_system_folders(&mut self) -> Result<()> {
        let have: i64 = self
            .conn
            .query_row("SELECT COUNT(*) FROM folders", [], |r| r.get(0))?;
        if have == 0 {
            let tx = self.conn.transaction()?;
            let ws = insert_folder(&tx, None, "Workspace", FolderKind::Workspace, None, 0)?;
            insert_folder(&tx, None, "Inbox", FolderKind::Inbox, None, 1)?;
            insert_folder(&tx, None, "Links", FolderKind::Link, None, 2)?;
            insert_folder(&tx, None, "Tags", FolderKind::Tags, None, 3)?;
            insert_folder(&tx, None, "Trash", FolderKind::Trash, None, 4)?;
            let _ = ws;
            // System setup is not an undoable user step.
            tx.execute("DELETE FROM undo_log", [])?;
            tx.commit()?;
        }
        // 받은 문서 / 보낸 문서 arrived with collaboration; add them to older desks too.
        for (kind, name) in [
            (FolderKind::Received, "Received"),
            (FolderKind::Sent, "Sent"),
        ] {
            let n: i64 = self.conn.query_row(
                "SELECT COUNT(*) FROM folders WHERE kind=? AND parent_id IS NULL",
                [kind.as_str()],
                |r| r.get(0),
            )?;
            if n == 0 {
                let tx = self.conn.transaction()?;
                let before = max_seq(&tx)?;
                insert_folder(&tx, None, name, kind, None, 1)?;
                tx.execute("DELETE FROM undo_log WHERE seq > ?", [before])?;
                tx.commit()?;
            }
        }
        Ok(())
    }

    /// Run `f` without recording undo steps (see [`Self::untracked`] field).
    pub fn untracked<T>(&mut self, f: impl FnOnce(&mut Self) -> Result<T>) -> Result<T> {
        let prev = std::mem::replace(&mut self.untracked, true);
        let r = f(self);
        self.untracked = prev;
        r
    }

    /// Copy desk items into `folder` at its next free slots (one step).
    pub fn copy_into_folder(&mut self, ids: &[Id], folder: Id) -> Result<Vec<Id>> {
        self.step("Copy", |tx| {
            let mut out = vec![];
            for id in ids {
                ensure_desk_item(tx, *id)?;
                let pos = next_free_slot(tx, folder)?;
                out.push(duplicate_document(tx, *id, Some(folder), pos)?);
            }
            Ok(out)
        })
    }

    /// One-time fix-up for desks created before the left/top edges were closed.
    /// Not an undoable user action, so its log rows are discarded.
    fn clamp_positions(&mut self) -> Result<()> {
        let tx = self.conn.transaction()?;
        let before = max_seq(&tx)?;
        tx.execute(
            "UPDATE documents SET x = MAX(x, 0), y = MAX(y, 0) WHERE x < 0 OR y < 0",
            [],
        )?;
        tx.execute("DELETE FROM undo_log WHERE seq > ?", [before])?;
        tx.commit()?;
        Ok(())
    }

    pub fn system_folders(&self) -> Result<SystemFolders> {
        let get = |kind: &str| -> Result<Id> {
            Ok(self.conn.query_row(
                "SELECT id FROM folders WHERE kind=? AND parent_id IS NULL ORDER BY id LIMIT 1",
                [kind],
                |r| r.get(0),
            )?)
        };
        Ok(SystemFolders {
            workspace: get("workspace")?,
            inbox: get("inbox")?,
            links: get("link")?,
            tags: get("tags")?,
            trash: get("trash")?,
            received: get("received")?,
            sent: get("sent")?,
        })
    }

    // ------------------------------------------------------------------ undo core

    /// Run `f` as one undoable step.
    pub fn step<T>(&mut self, label: &str, f: impl FnOnce(&Transaction) -> Result<T>) -> Result<T> {
        let tx = self
            .conn
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let start = max_seq(&tx)?;
        let out = f(&tx)?;
        let end = max_seq(&tx)?;
        if self.untracked {
            tx.execute("DELETE FROM undo_log WHERE seq > ?", [start])?;
        } else if end > start {
            clear_stack(&tx, "redo")?;
            tx.execute(
                "INSERT INTO undo_stack(kind, label, after_seq, last_seq) VALUES('undo', ?, ?, ?)",
                params![label, start, end],
            )?;
            let n: i64 = tx.query_row(
                "SELECT COUNT(*) FROM undo_stack WHERE kind='undo'",
                [],
                |r| r.get(0),
            )?;
            if n > self.max_undo {
                let excess = n - self.max_undo;
                let old: Vec<(i64, i64, i64)> = {
                    let mut st = tx.prepare(
                        "SELECT id, after_seq, last_seq FROM undo_stack WHERE kind='undo' ORDER BY id LIMIT ?",
                    )?;
                    let v = st
                        .query_map([excess], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?
                        .collect::<rusqlite::Result<_>>()?;
                    v
                };
                for (id, a, b) in old {
                    tx.execute(
                        "DELETE FROM undo_log WHERE seq > ? AND seq <= ?",
                        params![a, b],
                    )?;
                    tx.execute("DELETE FROM undo_stack WHERE id=?", [id])?;
                }
            }
        }
        tx.commit()?;
        Ok(out)
    }

    fn replay(&mut self, from: &str, to: &str) -> Result<Option<String>> {
        let tx = self
            .conn
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let top: Option<(i64, String, i64, i64)> = tx
            .query_row(
                "SELECT id, label, after_seq, last_seq FROM undo_stack WHERE kind=? ORDER BY id DESC LIMIT 1",
                [from],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
        let Some((id, label, after, last)) = top else {
            return Ok(None);
        };
        let stmts: Vec<String> = {
            let mut st = tx
                .prepare("SELECT sql FROM undo_log WHERE seq > ? AND seq <= ? ORDER BY seq DESC")?;
            let v = st
                .query_map(params![after, last], |r| r.get(0))?
                .collect::<rusqlite::Result<_>>()?;
            v
        };
        let start = max_seq(&tx)?;
        tx.execute(
            "DELETE FROM undo_log WHERE seq > ? AND seq <= ?",
            params![after, last],
        )?;
        for s in &stmts {
            tx.execute_batch(s)?;
        }
        let end = max_seq(&tx)?.max(start);
        tx.execute("DELETE FROM undo_stack WHERE id=?", [id])?;
        tx.execute(
            "INSERT INTO undo_stack(kind, label, after_seq, last_seq) VALUES(?, ?, ?, ?)",
            params![to, label, start, end],
        )?;
        tx.commit()?;
        Ok(Some(label))
    }

    /// Undo the last step; returns its label.
    pub fn undo(&mut self) -> Result<Option<String>> {
        self.replay("undo", "redo")
    }

    pub fn redo(&mut self) -> Result<Option<String>> {
        self.replay("redo", "undo")
    }

    /// (undo labels newest-first, redo labels newest-first)
    pub fn history(&self) -> Result<(Vec<String>, Vec<String>)> {
        let q = |kind: &str| -> Result<Vec<String>> {
            let mut st = self
                .conn
                .prepare("SELECT label FROM undo_stack WHERE kind=? ORDER BY id DESC")?;
            let v = st
                .query_map([kind], |r| r.get(0))?
                .collect::<rusqlite::Result<_>>()?;
            Ok(v)
        };
        Ok((q("undo")?, q("redo")?))
    }

    // ------------------------------------------------------------------ blobs

    pub fn register_blob(
        &self,
        sha: &str,
        size: u64,
        kind: SourceKind,
        orig_name: &str,
        page_count: u32,
    ) -> Result<()> {
        self.conn.execute(
            "INSERT OR IGNORE INTO blobs(sha256, size, source_kind, orig_name, page_count, created) VALUES(?,?,?,?,?,?)",
            params![sha, size as i64, kind.as_str(), orig_name, page_count, now_millis()],
        )?;
        Ok(())
    }

    pub fn register_blob_pages(&self, sha: &str, sizes: &[(f64, f64)]) -> Result<()> {
        let mut st = self.conn.prepare_cached(
            "INSERT OR IGNORE INTO blob_pages(sha256, idx, width, height) VALUES(?,?,?,?)",
        )?;
        for (i, (w, h)) in sizes.iter().enumerate() {
            st.execute(params![sha, i as i64, w, h])?;
        }
        Ok(())
    }

    pub fn blob_pages(&self, sha: &str) -> Result<Vec<(f64, f64)>> {
        let mut st = self
            .conn
            .prepare_cached("SELECT width, height FROM blob_pages WHERE sha256=? ORDER BY idx")?;
        let v = st
            .query_map([sha], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    pub fn blob_kind(&self, sha: &str) -> Result<SourceKind> {
        let k: String = self
            .conn
            .query_row("SELECT source_kind FROM blobs WHERE sha256=?", [sha], |r| {
                r.get(0)
            })
            .optional()?
            .ok_or_else(|| FdError::NotFound(format!("blob {sha}")))?;
        Ok(if k == "pdf" {
            SourceKind::Pdf
        } else {
            SourceKind::Image
        })
    }

    pub fn blob_info(&self, sha: &str) -> Result<(SourceKind, String, u64)> {
        let (k, name, size): (String, Option<String>, i64) = self
            .conn
            .query_row(
                "SELECT source_kind, orig_name, size FROM blobs WHERE sha256=?",
                [sha],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()?
            .ok_or_else(|| FdError::NotFound(format!("blob {sha}")))?;
        Ok((
            if k == "pdf" {
                SourceKind::Pdf
            } else {
                SourceKind::Image
            },
            name.unwrap_or_default(),
            size as u64,
        ))
    }

    /// Blobs still referenced by any page or image stamp (for GC).
    pub fn referenced_blobs(&self) -> Result<HashSet<String>> {
        let mut set = HashSet::new();
        let mut st = self.conn.prepare("SELECT DISTINCT blob FROM pages")?;
        for b in st.query_map([], |r| r.get::<_, String>(0))? {
            set.insert(b?);
        }
        let mut st = self
            .conn
            .prepare("SELECT data FROM annotations WHERE kind='stamp'")?;
        for d in st.query_map([], |r| r.get::<_, String>(0))? {
            if let Ok(AnnotationKind::Stamp {
                image_blob: Some(b),
                ..
            }) = serde_json::from_str(&d?)
            {
                set.insert(b);
            }
        }
        // The viewer's stamp library (setting `stamps.library`: [{ "blob": … }, …]) keeps its images.
        if let Some(lib) = self.setting("stamps.library")? {
            if let Ok(serde_json::Value::Array(items)) = serde_json::from_str(&lib) {
                for it in items {
                    if let Some(b) = it.get("blob").and_then(|b| b.as_str()) {
                        set.insert(b.to_string());
                    }
                }
            }
        }
        Ok(set)
    }

    // ------------------------------------------------------------------ folders

    pub fn list_folders(&self) -> Result<Vec<Folder>> {
        let mut st = self.conn.prepare(
            "SELECT id, parent_id, name, kind, link_path FROM folders ORDER BY sort, id",
        )?;
        let v = st
            .query_map([], |r| {
                Ok(Folder {
                    id: r.get(0)?,
                    parent_id: r.get(1)?,
                    name: r.get(2)?,
                    kind: FolderKind::parse(&r.get::<_, String>(3)?).unwrap_or(FolderKind::User),
                    link_path: r.get(4)?,
                })
            })?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    pub fn folder_kind(&self, id: Id) -> Result<FolderKind> {
        let k: String = self
            .conn
            .query_row("SELECT kind FROM folders WHERE id=?", [id], |r| r.get(0))
            .optional()?
            .ok_or_else(|| FdError::NotFound(format!("folder {id}")))?;
        Ok(FolderKind::parse(&k).unwrap_or(FolderKind::User))
    }

    pub fn create_folder(
        &mut self,
        parent: Option<Id>,
        name: &str,
        kind: FolderKind,
        link_path: Option<&str>,
    ) -> Result<Id> {
        if name.trim().is_empty() {
            return invalid("folder name is empty");
        }
        self.step("Create folder", |tx| {
            insert_folder(tx, parent, name, kind, link_path, 10)
        })
    }

    pub fn rename_folder(&mut self, id: Id, name: &str) -> Result<()> {
        self.step("Rename folder", |tx| {
            let n = tx.execute("UPDATE folders SET name=? WHERE id=?", params![name, id])?;
            if n == 0 {
                return Err(FdError::NotFound(format!("folder {id}")));
            }
            Ok(())
        })
    }

    /// Delete a user folder (and sub-folders); contained documents go to the trash.
    pub fn delete_folder(&mut self, id: Id) -> Result<()> {
        let sys = self.system_folders()?;
        if [sys.workspace, sys.inbox, sys.links, sys.tags, sys.trash].contains(&id) {
            return invalid("system folders cannot be deleted");
        }
        self.step("Delete folder", |tx| {
            let mut stack = vec![id];
            let mut all = vec![];
            while let Some(f) = stack.pop() {
                all.push(f);
                let mut st = tx.prepare("SELECT id FROM folders WHERE parent_id=?")?;
                for c in st.query_map([f], |r| r.get::<_, Id>(0))? {
                    stack.push(c?);
                }
            }
            for f in &all {
                tx.execute(
                    "UPDATE documents SET trashed_from=folder_id, folder_id=? WHERE folder_id=?",
                    params![sys.trash, f],
                )?;
                tx.execute("DELETE FROM folders WHERE id=?", [f])?;
            }
            Ok(())
        })
    }

    // ------------------------------------------------------------------ documents

    pub fn create_document(
        &mut self,
        folder: Id,
        name: &str,
        pages: &[NewPage],
        pos: Option<(f64, f64)>,
    ) -> Result<Id> {
        if pages.is_empty() {
            return invalid("a document needs at least one page");
        }
        self.step("Add document", |tx| {
            let pos = match pos {
                Some(p) => p,
                None => next_free_slot(tx, folder)?,
            };
            let id = insert_document(tx, Some(folder), DocKind::Doc, name, pos)?;
            insert_pages(tx, id, 0, pages)?;
            Ok(id)
        })
    }

    pub fn document(&self, id: Id) -> Result<Document> {
        let mut v = self.query_documents("d.id = ?", params![id])?;
        v.pop()
            .ok_or_else(|| FdError::NotFound(format!("document {id}")))
    }

    /// Desk items in a folder (bound children are hidden inside their binder).
    pub fn list_documents(&self, folder: Id) -> Result<Vec<Document>> {
        if self.folder_kind(folder)? == FolderKind::Tags {
            return Ok(vec![]);
        }
        self.query_documents("d.folder_id = ?", params![folder])
    }

    /// Tagged documents, wherever they are (also inside binders) — except in the trash.
    pub fn documents_with_tag(&self, tag: &str) -> Result<Vec<Document>> {
        let trash = self.system_folders()?.trash;
        self.query_documents(
            "d.id IN (SELECT dt.doc_id FROM doc_tags dt JOIN tags t ON t.id=dt.tag_id WHERE t.name=?)
             AND COALESCE(d.folder_id, (SELECT bd.folder_id FROM binders b JOIN documents bd ON bd.id=b.binder_id WHERE b.doc_id=d.id), -1) <> ?",
            params![tag, trash],
        )
    }

    /// Children of a binder in order.
    pub fn binder_children(&self, binder: Id) -> Result<Vec<Document>> {
        let mut docs = self.query_documents(
            "d.id IN (SELECT doc_id FROM binders WHERE binder_id=?)",
            params![binder],
        )?;
        let order: HashMap<Id, i64> = {
            let mut st = self
                .conn
                .prepare("SELECT doc_id, ord FROM binders WHERE binder_id=?")?;
            let v = st
                .query_map([binder], |r| Ok((r.get(0)?, r.get(1)?)))?
                .collect::<rusqlite::Result<_>>()?;
            v
        };
        docs.sort_by_key(|d| order.get(&d.id).copied().unwrap_or(0));
        Ok(docs)
    }

    fn query_documents(&self, cond: &str, p: impl rusqlite::Params) -> Result<Vec<Document>> {
        let sql = format!(
            "SELECT d.id, d.folder_id, d.kind, d.name, d.x, d.y, d.z, d.created, d.modified, d.numbering,
               CASE WHEN d.kind='binder'
                 THEN (SELECT COUNT(*) FROM pages p JOIN binders b ON p.doc_id=b.doc_id WHERE b.binder_id=d.id)
                 ELSE (SELECT COUNT(*) FROM pages p WHERE p.doc_id=d.id) END
             FROM documents d WHERE {cond} ORDER BY d.z, d.id"
        );
        let mut st = self.conn.prepare_cached(&sql)?;
        let mut docs: Vec<Document> = st
            .query_map(p, |r| {
                let numbering: Option<String> = r.get(9)?;
                Ok(Document {
                    id: r.get(0)?,
                    folder_id: r.get(1)?,
                    kind: if r.get::<_, String>(2)? == "binder" {
                        DocKind::Binder
                    } else {
                        DocKind::Doc
                    },
                    name: r.get(3)?,
                    x: r.get(4)?,
                    y: r.get(5)?,
                    z: r.get(6)?,
                    created: r.get(7)?,
                    modified: r.get(8)?,
                    page_numbering: numbering.and_then(|s| serde_json::from_str(&s).ok()),
                    page_count: r.get(10)?,
                    cover: None,
                    tags: vec![],
                })
            })?
            .collect::<rusqlite::Result<_>>()?;
        let mut tag_st = self.conn.prepare_cached(
            "SELECT t.name FROM doc_tags dt JOIN tags t ON t.id=dt.tag_id WHERE dt.doc_id=? ORDER BY t.name",
        )?;
        for d in &mut docs {
            d.cover = self.pages(d.id)?.into_iter().next();
            d.tags = tag_st
                .query_map([d.id], |r| r.get(0))?
                .collect::<rusqlite::Result<_>>()?;
        }
        Ok(docs)
    }

    /// Properties of a desk item (document or binder) for the Properties dialog.
    pub fn document_properties(&self, id: Id) -> Result<DocProperties> {
        let doc = self.document(id)?;
        let in_binder: Option<(Id, String)> = self
            .conn
            .query_row(
                "SELECT d.id, d.name FROM binders b JOIN documents d ON d.id=b.binder_id WHERE b.doc_id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        // folder path (a bound document lives where its binder lives)
        let folder_id = match (doc.folder_id, &in_binder) {
            (Some(f), _) => Some(f),
            (None, Some((b, _))) => self.document(*b)?.folder_id,
            _ => None,
        };
        let folders = self.list_folders()?;
        let mut folder_path = vec![];
        let mut cur = folder_id;
        while let Some(f) = cur.and_then(|c| folders.iter().find(|x| x.id == c)) {
            // system folders are named by the UI in its language
            folder_path.insert(
                0,
                match f.kind {
                    FolderKind::User | FolderKind::Link => f.name.clone(),
                    k => format!("@{}", k.as_str()),
                },
            );
            cur = f.parent_id;
        }
        let folder_kind =
            folder_id.and_then(|f| folders.iter().find(|x| x.id == f).map(|x| x.kind));
        let children = if doc.kind == DocKind::Binder {
            self.binder_children(id)?
                .into_iter()
                .map(|c| (c.name, c.page_count as usize))
                .collect()
        } else {
            vec![]
        };
        let pages = self.pages(id)?;
        let mut sources: Vec<SourceInfo> = vec![];
        let mut sizes: Vec<(f64, f64, usize)> = vec![];
        let mut ann: HashMap<String, usize> = HashMap::new();
        let (mut rotated, mut cropped, mut text) = (0, 0, 0);
        for p in &pages {
            if let Some(s) = sources.iter_mut().find(|s| s.sha256 == p.blob) {
                s.pages += 1;
            } else if let Ok((kind, name, size)) = self.blob_info(&p.blob) {
                sources.push(SourceInfo {
                    name,
                    kind,
                    size,
                    sha256: p.blob.clone(),
                    pages: 1,
                });
            }
            let (w, h) = p.display_size();
            let (w, h) = ((w * 10.0).round() / 10.0, (h * 10.0).round() / 10.0);
            match sizes
                .iter_mut()
                .find(|s| (s.0 - w).abs() < 1.5 && (s.1 - h).abs() < 1.5)
            {
                Some(s) => s.2 += 1,
                None => sizes.push((w, h, 1)),
            }
            if p.rotation % 360 != 0 {
                rotated += 1;
            }
            if p.crop.is_some() {
                cropped += 1;
            }
            for a in self.annotations(p.id)? {
                *ann.entry(a.kind.kind_name().to_string()).or_default() += 1;
            }
            if self
                .page_text(p.id)?
                .is_some_and(|(t, _)| !t.trim().is_empty())
            {
                text += 1;
            }
        }
        let mut annotations: Vec<(String, usize)> = ann.into_iter().collect();
        annotations.sort();
        Ok(DocProperties {
            id,
            name: doc.name,
            kind: doc.kind,
            folder_path,
            folder_kind,
            in_binder: in_binder.map(|b| b.1),
            created: doc.created,
            modified: doc.modified,
            page_count: pages.len(),
            tags: doc.tags,
            page_numbering: doc.page_numbering.is_some(),
            children,
            sources,
            page_sizes: sizes,
            rotated_pages: rotated,
            cropped_pages: cropped,
            annotations,
            text_pages: text,
        })
    }

    pub fn rename_document(&mut self, id: Id, name: &str) -> Result<()> {
        self.step("Rename", |tx| {
            let n = tx.execute(
                "UPDATE documents SET name=?, modified=? WHERE id=?",
                params![name, now_millis(), id],
            )?;
            if n == 0 {
                return Err(FdError::NotFound(format!("document {id}")));
            }
            Ok(())
        })
    }

    /// Drag-and-drop placement of several desk items at once (one undo step).
    pub fn set_positions(&mut self, moves: &[(Id, f64, f64)]) -> Result<()> {
        self.step("Move", |tx| {
            let top: i64 =
                tx.query_row("SELECT COALESCE(MAX(z),0) FROM documents", [], |r| r.get(0))?;
            let mut st = tx.prepare_cached("UPDATE documents SET x=?, y=?, z=? WHERE id=?")?;
            for (i, (id, x, y)) in moves.iter().enumerate() {
                // The desk is closed on the left/top: no negative coordinates.
                st.execute(params![x.max(0.0), y.max(0.0), top + 1 + i as i64, id])?;
            }
            Ok(())
        })
    }

    pub fn move_to_folder(&mut self, ids: &[Id], folder: Id) -> Result<()> {
        let kind = self.folder_kind(folder)?;
        if matches!(kind, FolderKind::Tags | FolderKind::Link) {
            return invalid("cannot move documents into this folder");
        }
        let trash = self.system_folders()?.trash;
        self.step("Move to folder", |tx| {
            for id in ids {
                // A document shown on its own (tag view, search) may sit inside a binder:
                // take it out of the binder first.
                doc_kind(tx, *id)?;
                detach_from_binder(tx, *id)?;
                let pos = next_free_slot(tx, folder)?;
                if folder == trash {
                    tx.execute(
                        "UPDATE documents SET trashed_from=folder_id, folder_id=?, x=?, y=? WHERE id=?",
                        params![folder, pos.0, pos.1, id],
                    )?;
                } else {
                    tx.execute(
                        "UPDATE documents SET folder_id=?, trashed_from=NULL, x=?, y=? WHERE id=?",
                        params![folder, pos.0, pos.1, id],
                    )?;
                }
            }
            Ok(())
        })
    }

    pub fn trash(&mut self, ids: &[Id]) -> Result<()> {
        let trash = self.system_folders()?.trash;
        self.move_to_folder(ids, trash)
    }

    pub fn restore_from_trash(&mut self, ids: &[Id]) -> Result<()> {
        let sys = self.system_folders()?;
        self.step("Restore", |tx| {
            for id in ids {
                let from: Option<Id> = tx
                    .query_row(
                        "SELECT trashed_from FROM documents WHERE id=? AND folder_id=?",
                        params![id, sys.trash],
                        |r| r.get(0),
                    )
                    .optional()?
                    .flatten();
                let target = match from {
                    Some(f)
                        if tx.query_row(
                            "SELECT COUNT(*) FROM folders WHERE id=?",
                            [f],
                            |r| r.get::<_, i64>(0),
                        )? > 0 =>
                    {
                        f
                    }
                    _ => sys.workspace,
                };
                let pos = next_free_slot(tx, target)?;
                tx.execute(
                    "UPDATE documents SET folder_id=?, trashed_from=NULL, x=?, y=? WHERE id=?",
                    params![target, pos.0, pos.1, id],
                )?;
            }
            Ok(())
        })
    }

    /// Permanently delete everything in the trash. Returns removed desk items.
    pub fn empty_trash(&mut self) -> Result<usize> {
        let trash = self.system_folders()?.trash;
        self.step("Empty trash", |tx| {
            let ids: Vec<Id> = {
                let mut st = tx.prepare("SELECT id FROM documents WHERE folder_id=?")?;
                let v = st
                    .query_map([trash], |r| r.get(0))?
                    .collect::<rusqlite::Result<_>>()?;
                v
            };
            for id in &ids {
                delete_document_deep(tx, *id)?;
            }
            Ok(ids.len())
        })
    }

    /// Remove documents opened only for viewing (they sit in the hidden Links root, outside undo).
    /// `ids` = None removes all of them (left over after a crash).
    pub fn discard_viewing(&mut self, ids: Option<&[Id]>) -> Result<usize> {
        let links = self.system_folders()?.links;
        self.untracked(|db| {
            db.step("Close view", |tx| {
                let all: Vec<Id> = {
                    let mut st = tx.prepare("SELECT id FROM documents WHERE folder_id=?")?;
                    let v = st
                        .query_map([links], |r| r.get(0))?
                        .collect::<rusqlite::Result<_>>()?;
                    v
                };
                let mut n = 0;
                for id in all.iter().filter(|id| ids.is_none_or(|w| w.contains(id))) {
                    delete_document_deep(tx, *id)?;
                    n += 1;
                }
                Ok(n)
            })
        })
    }

    /// Permanently delete items that are in the trash.
    pub fn delete_permanently(&mut self, ids: &[Id]) -> Result<usize> {
        let trash = self.system_folders()?.trash;
        self.step("Delete", |tx| {
            let mut n = 0;
            for id in ids {
                let folder: Option<Id> = tx
                    .query_row("SELECT folder_id FROM documents WHERE id=?", [id], |r| {
                        r.get(0)
                    })
                    .optional()?
                    .flatten();
                if folder != Some(trash) {
                    return invalid(format!("document {id} is not in the trash"));
                }
                delete_document_deep(tx, *id)?;
                n += 1;
            }
            Ok(n)
        })
    }

    /// Copy desk items (Ctrl+drag). Each copy is placed at the given position in the
    /// source's folder; pages share the same source blobs (0 bytes copied).
    pub fn duplicate(&mut self, items: &[(Id, f64, f64)]) -> Result<Vec<Id>> {
        self.duplicate_into(items, None)
    }

    /// Copy desk items, into `folder` when given (paste into another folder), else next to the source.
    pub fn duplicate_into(
        &mut self,
        items: &[(Id, f64, f64)],
        folder: Option<Id>,
    ) -> Result<Vec<Id>> {
        if let Some(f) = folder {
            if matches!(
                self.folder_kind(f)?,
                FolderKind::Tags | FolderKind::Link | FolderKind::Trash
            ) {
                return invalid("cannot copy into this folder");
            }
        }
        self.step("Copy", |tx| {
            let top: i64 =
                tx.query_row("SELECT COALESCE(MAX(z),0) FROM documents", [], |r| r.get(0))?;
            let mut out = vec![];
            for (i, (id, x, y)) in items.iter().enumerate() {
                ensure_desk_item(tx, *id)?;
                let src: Option<Id> =
                    tx.query_row("SELECT folder_id FROM documents WHERE id=?", [id], |r| {
                        r.get(0)
                    })?;
                let nd = duplicate_document(tx, *id, folder.or(src), (*x, *y))?;
                tx.execute(
                    "UPDATE documents SET z=? WHERE id=?",
                    params![top + 1 + i as i64, nd],
                )?;
                out.push(nd);
            }
            Ok(out)
        })
    }

    // ------------------------------------------------------------------ bind / unbind / merge / split

    /// Bind documents into a binder (nested binders are flattened). Returns the binder id.
    pub fn bind(&mut self, ids: &[Id], name: Option<&str>) -> Result<Id> {
        self.bind_at(ids, name, None)
    }

    /// Bind in the given order; the binder takes the place of `at` (the card that was
    /// dropped onto) or of the first document.
    pub fn bind_at(&mut self, ids: &[Id], name: Option<&str>, at: Option<Id>) -> Result<Id> {
        if ids.is_empty() {
            return invalid("nothing to bind");
        }
        self.step("Bind", |tx| {
            let (folder, x, y): (Option<Id>, f64, f64) = tx
                .query_row(
                    "SELECT folder_id, x, y FROM documents WHERE id=?",
                    [at.unwrap_or(ids[0])],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
                )
                .optional()?
                .ok_or_else(|| FdError::NotFound(format!("document {}", at.unwrap_or(ids[0]))))?;
            let default_name = first_name(tx, ids[0])?;
            let binder = insert_document(
                tx,
                folder,
                DocKind::Binder,
                name.unwrap_or(&default_name),
                (x, y),
            )?;
            let mut members = vec![];
            for id in ids {
                ensure_desk_item(tx, *id)?;
                if doc_kind(tx, *id)? == DocKind::Binder {
                    members.extend(binder_member_ids(tx, *id)?);
                    tx.execute("DELETE FROM binders WHERE binder_id=?", [id])?;
                    delete_doc_row(tx, *id)?;
                } else {
                    members.push(*id);
                }
            }
            let mut st =
                tx.prepare_cached("INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)")?;
            for (i, m) in members.iter().enumerate() {
                tx.execute("UPDATE documents SET folder_id=NULL WHERE id=?", [m])?;
                st.execute(params![binder, m, i as i64])?;
            }
            Ok(binder)
        })
    }

    /// Release a binder; its documents return to the desk. Returns the released ids.
    pub fn unbind(&mut self, binder: Id) -> Result<Vec<Id>> {
        self.step("Unbind", |tx| {
            if doc_kind(tx, binder)? != DocKind::Binder {
                return invalid("not a binder");
            }
            let (folder, x, y): (Option<Id>, f64, f64) = tx.query_row(
                "SELECT folder_id, x, y FROM documents WHERE id=?",
                [binder],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )?;
            let members = binder_member_ids(tx, binder)?;
            // Fan out diagonally from the binder's spot, the first document in front.
            let top: i64 =
                tx.query_row("SELECT COALESCE(MAX(z),0) FROM documents", [], |r| r.get(0))?;
            for (i, m) in members.iter().enumerate() {
                let k = i as f64;
                tx.execute(
                    "UPDATE documents SET folder_id=?, x=?, y=?, z=? WHERE id=?",
                    params![
                        folder,
                        x + k * SPREAD_DX,
                        y + k * SPREAD_DY,
                        top + (members.len() - i) as i64,
                        m
                    ],
                )?;
            }
            tx.execute("DELETE FROM binders WHERE binder_id=?", [binder])?;
            delete_doc_row(tx, binder)?;
            Ok(members)
        })
    }

    pub fn reorder_binder(&mut self, binder: Id, order: &[Id]) -> Result<()> {
        self.step("Reorder binder", |tx| {
            let cur: HashSet<Id> = binder_member_ids(tx, binder)?.into_iter().collect();
            let new: HashSet<Id> = order.iter().copied().collect();
            if cur != new || order.len() != cur.len() {
                return invalid("order must be a permutation of the binder's documents");
            }
            let mut st =
                tx.prepare_cached("UPDATE binders SET ord=? WHERE binder_id=? AND doc_id=?")?;
            for (i, d) in order.iter().enumerate() {
                st.execute(params![i as i64, binder, d])?;
            }
            Ok(())
        })
    }

    /// Combine documents into one new single document (pages are moved, not copied).
    pub fn merge(&mut self, ids: &[Id], name: Option<&str>) -> Result<Id> {
        if ids.is_empty() {
            return invalid("nothing to merge");
        }
        self.step("Merge", |tx| {
            let (folder, x, y): (Option<Id>, f64, f64) = tx
                .query_row(
                    "SELECT folder_id, x, y FROM documents WHERE id=?",
                    [ids[0]],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
                )
                .optional()?
                .ok_or_else(|| FdError::NotFound(format!("document {}", ids[0])))?;
            let default_name = first_name(tx, ids[0])?;
            let target = insert_document(
                tx,
                folder,
                DocKind::Doc,
                name.unwrap_or(&default_name),
                (x, y),
            )?;
            let mut ord = 0i64;
            for id in ids {
                ensure_desk_item(tx, *id)?;
                let leaves = if doc_kind(tx, *id)? == DocKind::Binder {
                    binder_member_ids(tx, *id)?
                } else {
                    vec![*id]
                };
                for leaf in leaves {
                    for pid in page_ids_of(tx, leaf)? {
                        tx.execute(
                            "UPDATE pages SET doc_id=?, ord=? WHERE id=?",
                            params![target, ord, pid],
                        )?;
                        ord += 1;
                    }
                    if leaf != *id {
                        tx.execute("DELETE FROM binders WHERE doc_id=?", [leaf])?;
                        delete_doc_row(tx, leaf)?;
                    }
                }
                tx.execute("DELETE FROM binders WHERE binder_id=?", [id])?;
                delete_doc_row(tx, *id)?;
            }
            Ok(target)
        })
    }

    /// Split a document at the given page indexes (each index starts a new document).
    /// The first chunk stays in the original. Returns the new document ids.
    pub fn split(&mut self, doc: Id, at: &[usize]) -> Result<Vec<Id>> {
        self.step("Split", |tx| {
            if doc_kind(tx, doc)? == DocKind::Binder {
                return invalid("use unbind for binders");
            }
            let pages = page_ids_of(tx, doc)?;
            let mut cuts: Vec<usize> = at
                .iter()
                .copied()
                .filter(|&i| i > 0 && i < pages.len())
                .collect();
            cuts.sort_unstable();
            cuts.dedup();
            if cuts.is_empty() {
                return invalid("no valid split position");
            }
            let (folder, x, y, name, bound_in) = doc_place(tx, doc)?;
            let mut out = vec![];
            let mut bounds = cuts.clone();
            bounds.push(pages.len());
            for (n, w) in bounds.windows(2).enumerate() {
                let new_name = format!("{name} ({})", n + 2);
                // Fan out like unbind: each part steps down-right, overlapping the previous.
                let k = (n + 1) as f64;
                let nd = insert_document(
                    tx,
                    folder,
                    DocKind::Doc,
                    &new_name,
                    (x + k * SPREAD_DX, y + k * SPREAD_DY),
                )?;
                for (o, pid) in pages[w[0]..w[1]].iter().enumerate() {
                    tx.execute(
                        "UPDATE pages SET doc_id=?, ord=? WHERE id=?",
                        params![nd, o as i64, pid],
                    )?;
                }
                if let Some((b, bord)) = bound_in {
                    add_to_binder_after(tx, b, nd, bord + n as i64)?;
                }
                out.push(nd);
            }
            // Stack like a fanned deck: the first part (the original) in front, the last at the back.
            let top: i64 =
                tx.query_row("SELECT COALESCE(MAX(z),0) FROM documents", [], |r| r.get(0))?;
            let all: Vec<Id> = std::iter::once(doc).chain(out.iter().copied()).collect();
            for (i, id) in all.iter().enumerate() {
                tx.execute(
                    "UPDATE documents SET z=? WHERE id=?",
                    params![top + (all.len() - i) as i64, id],
                )?;
            }
            Ok(out)
        })
    }

    /// Continuous split: every `n` pages becomes a document.
    pub fn split_every(&mut self, doc: Id, n: usize) -> Result<Vec<Id>> {
        if n == 0 {
            return invalid("n must be > 0");
        }
        let count = self.pages(doc)?.len();
        let at: Vec<usize> = (n..count).step_by(n).collect();
        self.split(doc, &at)
    }

    /// Extract pages into a new document. With `remove` the pages are moved out of their
    /// source (annotations follow); otherwise they are copied (0 bytes of source copied).
    pub fn extract_pages(
        &mut self,
        page_ids: &[Id],
        name: Option<&str>,
        remove: bool,
    ) -> Result<Id> {
        if page_ids.is_empty() {
            return invalid("no pages");
        }
        self.step(if remove { "Extract pages" } else { "Copy pages" }, |tx| {
            let src_doc = page_doc(tx, page_ids[0])?;
            let (folder, x, y, src_name, _) = doc_place(tx, src_doc)?;
            let folder = match folder {
                Some(f) => Some(f),
                None => tx
                    .query_row(
                        "SELECT d.folder_id FROM binders b JOIN documents d ON d.id=b.binder_id WHERE b.doc_id=?",
                        [src_doc],
                        |r| r.get(0),
                    )
                    .optional()?
                    .flatten(),
            };
            let nm = name.map(str::to_string).unwrap_or_else(|| format!("{src_name} (extract)"));
            let nd = insert_document(tx, folder, DocKind::Doc, &nm, (x + 40.0, y + 40.0))?;
            let mut touched = HashSet::new();
            for (o, pid) in page_ids.iter().enumerate() {
                let d = page_doc(tx, *pid)?;
                touched.insert(d);
                if remove {
                    tx.execute("UPDATE pages SET doc_id=?, ord=? WHERE id=?", params![nd, o as i64, pid])?;
                } else {
                    copy_page(tx, *pid, nd, o as i64)?;
                }
            }
            if remove {
                for d in touched {
                    renumber(tx, d)?;
                    cleanup_empty(tx, d)?;
                }
            }
            Ok(nd)
        })
    }

    pub fn pages(&self, doc: Id) -> Result<Vec<Page>> {
        let kind: Option<String> = self
            .conn
            .query_row("SELECT kind FROM documents WHERE id=?", [doc], |r| r.get(0))
            .optional()?;
        match kind.as_deref() {
            None => Err(FdError::NotFound(format!("document {doc}"))),
            Some("binder") => {
                let mut st = self.conn.prepare_cached(&format!(
                    "SELECT {PAGE_COLS} FROM pages p JOIN binders b ON p.doc_id=b.doc_id WHERE b.binder_id=? ORDER BY b.ord, p.ord"
                ))?;
                let v = st
                    .query_map([doc], row_page)?
                    .collect::<rusqlite::Result<_>>()?;
                Ok(v)
            }
            Some(_) => {
                let mut st = self.conn.prepare_cached(&format!(
                    "SELECT {PAGE_COLS} FROM pages p WHERE p.doc_id=? ORDER BY p.ord"
                ))?;
                let v = st
                    .query_map([doc], row_page)?
                    .collect::<rusqlite::Result<_>>()?;
                Ok(v)
            }
        }
    }

    pub fn page(&self, id: Id) -> Result<Page> {
        self.conn
            .query_row(
                &format!("SELECT {PAGE_COLS} FROM pages p WHERE p.id=?"),
                [id],
                row_page,
            )
            .optional()?
            .ok_or_else(|| FdError::NotFound(format!("page {id}")))
    }

    /// Reorder all pages of a (non-binder) document. `order` must be a permutation.
    pub fn reorder_pages(&mut self, doc: Id, order: &[Id]) -> Result<()> {
        self.step("Reorder pages", |tx| {
            let cur = page_ids_of(tx, doc)?;
            if cur.len() != order.len()
                || cur.iter().copied().collect::<HashSet<_>>() != order.iter().copied().collect()
            {
                return invalid("order must be a permutation of the document's pages");
            }
            let mut st = tx.prepare_cached("UPDATE pages SET ord=? WHERE id=? AND ord<>?")?;
            for (i, p) in order.iter().enumerate() {
                st.execute(params![i as i64, p, i as i64])?;
            }
            touch(tx, doc)?;
            Ok(())
        })
    }

    /// Move pages (from any documents) into `target` at `index`.
    pub fn move_pages(&mut self, page_ids: &[Id], target: Id, index: usize) -> Result<()> {
        self.step("Move pages", |tx| {
            if doc_kind(tx, target)? == DocKind::Binder {
                return invalid("target must be a document, not a binder");
            }
            let moving: HashSet<Id> = page_ids.iter().copied().collect();
            let mut sources = HashSet::new();
            for p in page_ids {
                sources.insert(page_doc(tx, *p)?);
            }
            let mut rest: Vec<Id> = page_ids_of(tx, target)?
                .into_iter()
                .filter(|p| !moving.contains(p))
                .collect();
            let idx = index.min(rest.len());
            let tail = rest.split_off(idx);
            rest.extend_from_slice(page_ids);
            rest.extend(tail);
            let mut st = tx.prepare_cached("UPDATE pages SET doc_id=?, ord=? WHERE id=?")?;
            for (i, p) in rest.iter().enumerate() {
                st.execute(params![target, i as i64, p])?;
            }
            for s in sources {
                if s != target {
                    renumber(tx, s)?;
                    cleanup_empty(tx, s)?;
                }
            }
            touch(tx, target)?;
            Ok(())
        })
    }

    pub fn insert_pages(&mut self, doc: Id, index: usize, pages: &[NewPage]) -> Result<Vec<Id>> {
        self.step("Insert pages", |tx| {
            if doc_kind(tx, doc)? == DocKind::Binder {
                return invalid("insert into a document, not a binder");
            }
            let existing = page_ids_of(tx, doc)?;
            let idx = index.min(existing.len());
            let mut st = tx.prepare_cached("UPDATE pages SET ord=? WHERE id=?")?;
            for (i, p) in existing.iter().enumerate().skip(idx) {
                st.execute(params![(i + pages.len()) as i64, p])?;
            }
            let ids = insert_pages(tx, doc, idx as i64, pages)?;
            touch(tx, doc)?;
            Ok(ids)
        })
    }

    /// Replace a page's source with another blob page. Annotations stay attached.
    pub fn replace_page(&mut self, page: Id, with: &NewPage) -> Result<()> {
        self.step("Replace page", |tx| {
            let n = tx.execute(
                "UPDATE pages SET blob=?, src_index=?, width=?, height=?, rotation=0, crop_x=NULL, crop_y=NULL, crop_w=NULL, crop_h=NULL WHERE id=?",
                params![with.blob, with.src_index, with.width, with.height, page],
            )?;
            if n == 0 {
                return Err(FdError::NotFound(format!("page {page}")));
            }
            Ok(())
        })
    }

    pub fn delete_pages(&mut self, page_ids: &[Id]) -> Result<()> {
        self.step("Delete pages", |tx| {
            let mut docs = HashSet::new();
            for p in page_ids {
                docs.insert(page_doc(tx, *p)?);
                tx.execute("DELETE FROM annotations WHERE page_id=?", [p])?;
                tx.execute("DELETE FROM pages WHERE id=?", [p])?;
            }
            for d in docs {
                renumber(tx, d)?;
                cleanup_empty(tx, d)?;
            }
            Ok(())
        })
    }

    /// Rotate clockwise by `delta` degrees (multiple of 90).
    /// Set each page's rotation (0/90/180/270), all in one undo step.
    pub fn set_rotations(&mut self, label: &str, items: &[(Id, i32)]) -> Result<()> {
        if items.iter().any(|(_, r)| r % 90 != 0) {
            return invalid("rotation must be a multiple of 90");
        }
        self.step(label, |tx| {
            let mut st = tx.prepare_cached("UPDATE pages SET rotation=? WHERE id=?")?;
            for (p, r) in items {
                if st.execute(params![norm_rotation(*r), p])? == 0 {
                    return Err(FdError::NotFound(format!("page {p}")));
                }
            }
            Ok(())
        })
    }

    pub fn rotate_pages(&mut self, page_ids: &[Id], delta: i32) -> Result<()> {
        if delta % 90 != 0 {
            return invalid("rotation must be a multiple of 90");
        }
        self.step("Rotate", |tx| {
            let mut st = tx.prepare_cached("UPDATE pages SET rotation=? WHERE id=?")?;
            for p in page_ids {
                let r: i32 = tx
                    .query_row("SELECT rotation FROM pages WHERE id=?", [p], |r| r.get(0))
                    .optional()?
                    .ok_or_else(|| FdError::NotFound(format!("page {p}")))?;
                st.execute(params![norm_rotation(r + delta), p])?;
            }
            Ok(())
        })
    }

    /// Set (or clear with None) the crop rectangle in source display space.
    pub fn crop_page(&mut self, page: Id, crop: Option<Rect>) -> Result<()> {
        let pg = self.page(page)?;
        if let Some(c) = crop {
            let eps = 0.01;
            if c.w <= 1.0
                || c.h <= 1.0
                || c.x < -eps
                || c.y < -eps
                || c.x + c.w > pg.width + eps
                || c.y + c.h > pg.height + eps
            {
                return invalid("crop rectangle must lie inside the page");
            }
        }
        self.step("Crop", |tx| {
            let (x, y, w, h) = match crop {
                Some(c) => (Some(c.x), Some(c.y), Some(c.w), Some(c.h)),
                None => (None, None, None, None),
            };
            tx.execute(
                "UPDATE pages SET crop_x=?, crop_y=?, crop_w=?, crop_h=? WHERE id=?",
                params![x, y, w, h, page],
            )?;
            Ok(())
        })
    }

    // ------------------------------------------------------------------ annotations

    pub fn add_annotation(&mut self, page: Id, a: &AnnotationKind) -> Result<Id> {
        self.page(page)?;
        let data = serde_json::to_string(a)?;
        self.step(&format!("Add {}", a.kind_name()), |tx| {
            let z: i64 = tx.query_row(
                "SELECT COALESCE(MAX(z),0)+1 FROM annotations WHERE page_id=?",
                [page],
                |r| r.get(0),
            )?;
            tx.execute(
                "INSERT INTO annotations(page_id, kind, z, data, created) VALUES(?,?,?,?,?)",
                params![page, a.kind_name(), z, data, now_millis()],
            )?;
            Ok(tx.last_insert_rowid())
        })
    }

    pub fn update_annotation(&mut self, id: Id, a: &AnnotationKind) -> Result<()> {
        let data = serde_json::to_string(a)?;
        self.step(&format!("Edit {}", a.kind_name()), |tx| {
            let n = tx.execute(
                "UPDATE annotations SET kind=?, data=? WHERE id=?",
                params![a.kind_name(), data, id],
            )?;
            if n == 0 {
                return Err(FdError::NotFound(format!("annotation {id}")));
            }
            Ok(())
        })
    }

    pub fn move_annotations(&mut self, ids: &[Id], dx: f64, dy: f64) -> Result<()> {
        self.step("Move annotation", |tx| {
            for id in ids {
                let data: String = tx
                    .query_row("SELECT data FROM annotations WHERE id=?", [id], |r| {
                        r.get(0)
                    })
                    .optional()?
                    .ok_or_else(|| FdError::NotFound(format!("annotation {id}")))?;
                let mut a: AnnotationKind = serde_json::from_str(&data)?;
                a.translate(dx, dy);
                tx.execute(
                    "UPDATE annotations SET data=? WHERE id=?",
                    params![serde_json::to_string(&a)?, id],
                )?;
            }
            Ok(())
        })
    }

    pub fn delete_annotations(&mut self, ids: &[Id]) -> Result<()> {
        self.step("Delete annotation", |tx| {
            for id in ids {
                tx.execute("DELETE FROM annotations WHERE id=?", [id])?;
            }
            Ok(())
        })
    }

    /// Bring to front (`front = true`) or send to back.
    pub fn restack_annotation(&mut self, id: Id, front: bool) -> Result<()> {
        self.step("Arrange annotation", |tx| {
            let page: Id =
                tx.query_row("SELECT page_id FROM annotations WHERE id=?", [id], |r| {
                    r.get(0)
                })?;
            let z: i64 = if front {
                tx.query_row(
                    "SELECT COALESCE(MAX(z),0)+1 FROM annotations WHERE page_id=?",
                    [page],
                    |r| r.get(0),
                )?
            } else {
                tx.query_row(
                    "SELECT COALESCE(MIN(z),0)-1 FROM annotations WHERE page_id=?",
                    [page],
                    |r| r.get(0),
                )?
            };
            tx.execute("UPDATE annotations SET z=? WHERE id=?", params![z, id])?;
            Ok(())
        })
    }

    pub fn annotations(&self, page: Id) -> Result<Vec<Annotation>> {
        let mut st = self.conn.prepare_cached(
            "SELECT id, page_id, z, data FROM annotations WHERE page_id=? ORDER BY z, id",
        )?;
        let rows: Vec<(Id, Id, i64, String)> = st
            .query_map([page], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))?
            .collect::<rusqlite::Result<_>>()?;
        rows.into_iter()
            .map(|(id, page_id, z, data)| {
                Ok(Annotation {
                    id,
                    page_id,
                    z,
                    kind: serde_json::from_str(&data)?,
                })
            })
            .collect()
    }

    pub fn set_page_numbering(&mut self, doc: Id, numbering: Option<&PageNumbering>) -> Result<()> {
        let data = numbering.map(serde_json::to_string).transpose()?;
        self.step("Page numbering", |tx| {
            let n = tx.execute(
                "UPDATE documents SET numbering=? WHERE id=?",
                params![data, doc],
            )?;
            if n == 0 {
                return Err(FdError::NotFound(format!("document {doc}")));
            }
            Ok(())
        })
    }

    // ------------------------------------------------------------------ tags

    pub fn add_tag(&mut self, docs: &[Id], tag: &str) -> Result<()> {
        let tag = tag.trim();
        if tag.is_empty() {
            return invalid("empty tag");
        }
        self.step("Tag", |tx| add_tag_tx(tx, docs, tag))
    }

    pub fn remove_tag(&mut self, docs: &[Id], tag: &str) -> Result<()> {
        self.step("Untag", |tx| {
            for d in docs {
                tx.execute(
                    "DELETE FROM doc_tags WHERE doc_id=? AND tag_id=(SELECT id FROM tags WHERE name=?)",
                    params![d, tag],
                )?;
            }
            Ok(())
        })
    }

    /// (tag, document count)
    pub fn list_tags(&self) -> Result<Vec<(String, i64)>> {
        let mut st = self.conn.prepare(
            "SELECT t.name, COUNT(dt.doc_id) FROM tags t LEFT JOIN doc_tags dt ON dt.tag_id=t.id GROUP BY t.id ORDER BY t.name",
        )?;
        let v = st
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    // ------------------------------------------------------------------ arrange

    /// Auto-arrange desk items. `ids = None` arranges the whole folder.
    pub fn arrange(
        &mut self,
        folder: Id,
        ids: Option<&[Id]>,
        mode: ArrangeMode,
        sort: SortKey,
        columns: usize,
    ) -> Result<Vec<(Id, f64, f64)>> {
        let mut docs = self.list_documents(folder)?;
        if let Some(sel) = ids {
            let s: HashSet<Id> = sel.iter().copied().collect();
            docs.retain(|d| s.contains(&d.id));
        }
        if docs.is_empty() {
            return Ok(vec![]);
        }
        match sort {
            SortKey::Name => docs.sort_by(|a, b| natural_cmp(&a.name, &b.name)),
            SortKey::Created => docs.sort_by_key(|d| d.created),
            SortKey::Modified => docs.sort_by_key(|d| d.modified),
            SortKey::Pages => docs.sort_by_key(|d| d.page_count),
            SortKey::None => docs.sort_by(|a, b| {
                (a.y, a.x)
                    .partial_cmp(&(b.y, b.x))
                    .unwrap_or(std::cmp::Ordering::Equal)
            }),
        }
        let (ox, oy) = if ids.is_some() {
            (
                docs.iter().map(|d| d.x).fold(f64::MAX, f64::min),
                docs.iter().map(|d| d.y).fold(f64::MAX, f64::min),
            )
        } else {
            (CARD_GAP, CARD_GAP)
        };
        let cols = columns.max(1);
        let moves: Vec<(Id, f64, f64)> = docs
            .iter()
            .enumerate()
            .map(|(i, d)| match mode {
                ArrangeMode::Grid => (
                    d.id,
                    ox + (i % cols) as f64 * (CARD_W + CARD_GAP),
                    oy + (i / cols) as f64 * (CARD_H + CARD_GAP),
                ),
                ArrangeMode::Stack => (
                    d.id,
                    ox + i as f64 * STACK_OFFSET,
                    oy + i as f64 * STACK_OFFSET,
                ),
            })
            .collect();
        self.set_positions(&moves)?;
        Ok(moves)
    }

    // ------------------------------------------------------------------ text / search

    /// Store recognized/extracted text for a page (not part of undo history).
    pub fn set_page_text(
        &self,
        page: Id,
        source: &str,
        lang: Option<&str>,
        text: &str,
    ) -> Result<()> {
        self.conn.execute(
            "INSERT INTO ocr_text(page_id, source, lang, text, updated) VALUES(?,?,?,?,?)
             ON CONFLICT(page_id) DO UPDATE SET source=excluded.source, lang=excluded.lang, text=excluded.text, updated=excluded.updated",
            params![page, source, lang, text, now_millis()],
        )?;
        Ok(())
    }

    pub fn page_text(&self, page: Id) -> Result<Option<(String, String)>> {
        Ok(self
            .conn
            .query_row(
                "SELECT source, text FROM ocr_text WHERE page_id=?",
                [page],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?)
    }

    /// OCR 저장소: documents with recognized text (OCR, not a PDF's own text layer), newest first.
    /// Documents in the trash or only opened for viewing are left out.
    pub fn ocr_library(&self) -> Result<Vec<OcrEntry>> {
        let sys = self.system_folders()?;
        let mut st = self.conn.prepare(
            "SELECT d.id, d.name, COALESCE(bd.folder_id, d.folder_id) AS f, COUNT(*),
                    SUM(length(o.text)), MAX(o.updated), (SELECT COUNT(*) FROM pages WHERE doc_id=d.id)
             FROM ocr_text o JOIN pages p ON p.id=o.page_id JOIN documents d ON d.id=p.doc_id
             LEFT JOIN binders b ON b.doc_id=d.id LEFT JOIN documents bd ON bd.id=b.binder_id
             WHERE o.source<>'pdf' AND length(trim(o.text))>0
             GROUP BY d.id HAVING f IS NULL OR f NOT IN (?, ?)
             ORDER BY MAX(o.updated) DESC",
        )?;
        let v = st
            .query_map([sys.trash, sys.links], |r| {
                Ok(OcrEntry {
                    doc_id: r.get(0)?,
                    name: r.get(1)?,
                    folder_id: r.get(2)?,
                    pages_with_text: r.get(3)?,
                    chars: r.get(4)?,
                    updated: r.get(5)?,
                    page_count: r.get(6)?,
                })
            })?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    /// The text of every page of a document, in page order (pages without text are skipped).
    pub fn document_text(&self, doc: Id) -> Result<Vec<PageText>> {
        let mut st = self.conn.prepare(
            "SELECT p.id, p.ord, o.source, o.text FROM pages p JOIN ocr_text o ON o.page_id=p.id
             WHERE p.doc_id=? AND length(trim(o.text))>0 ORDER BY p.ord",
        )?;
        let v = st
            .query_map([doc], |r| {
                Ok(PageText {
                    page_id: r.get(0)?,
                    page: r.get::<_, i64>(1)? + 1,
                    source: r.get(2)?,
                    text: r.get(3)?,
                })
            })?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    /// Pages that have no text yet (OCR backlog).
    pub fn pages_without_text(&self, doc: Option<Id>, limit: i64) -> Result<Vec<Page>> {
        let pages = match doc {
            Some(d) => self.pages(d)?,
            None => {
                let mut st = self.conn.prepare(&format!(
                    "SELECT {PAGE_COLS} FROM pages p WHERE p.id NOT IN (SELECT page_id FROM ocr_text) LIMIT ?"
                ))?;
                let v = st
                    .query_map([limit], row_page)?
                    .collect::<rusqlite::Result<_>>()?;
                v
            }
        };
        let mut st = self.conn.prepare_cached(
            "SELECT COUNT(*) FROM ocr_text WHERE page_id=? AND length(trim(text))>0",
        )?;
        let mut out = vec![];
        for p in pages {
            if st.query_row([p.id], |r| r.get::<_, i64>(0))? == 0 {
                out.push(p);
            }
            if out.len() as i64 >= limit {
                break;
            }
        }
        Ok(out)
    }

    /// Full-text search over names, tags and page text. Every whitespace-separated term
    /// must match somewhere in the document. Trigram FTS5 handles ≥3-char terms (incl.
    /// Korean/Japanese substrings); shorter terms fall back to LIKE.
    pub fn search(&self, query: &str, limit: usize) -> Result<Vec<SearchHit>> {
        let terms: Vec<&str> = query.split_whitespace().collect();
        if terms.is_empty() {
            return Ok(vec![]);
        }
        let trash = self.system_folders()?.trash;
        let mut per_term: Vec<Vec<(String, Id, String)>> = vec![];
        for t in &terms {
            let rows: Vec<(String, Id, String)> = if t.chars().count() >= 3 {
                let phrase = format!("\"{}\"", t.replace('"', "\"\""));
                let mut st = self.conn.prepare_cached(
                    "SELECT field, ref_id, snippet(search_fts, 2, '[', ']', '…', 10) FROM search_fts WHERE search_fts MATCH ? LIMIT 5000",
                )?;
                let v = st
                    .query_map([phrase], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?
                    .collect::<rusqlite::Result<_>>()?;
                v
            } else {
                let pat = format!(
                    "%{}%",
                    t.replace('\\', "\\\\")
                        .replace('%', "\\%")
                        .replace('_', "\\_")
                );
                let mut st = self.conn.prepare_cached(
                    "SELECT field, ref_id, body FROM search_fts WHERE body LIKE ? ESCAPE '\\' LIMIT 5000",
                )?;
                let v: Vec<(String, Id, String)> = st
                    .query_map([pat], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?
                    .collect::<rusqlite::Result<_>>()?;
                v.into_iter()
                    .map(|(f, id, body)| (f, id, make_snippet(&body, t)))
                    .collect()
            };
            per_term.push(rows);
        }
        // Resolve each row to (doc, page)
        let mut page_st = self
            .conn
            .prepare_cached("SELECT doc_id, ord FROM pages WHERE id=?")?;
        let mut resolved: Vec<Vec<SearchHit>> = vec![];
        for rows in per_term {
            let mut hits = vec![];
            for (field, ref_id, snippet) in rows {
                let (doc_id, page_id, page_ord) = if field == "ocr" {
                    match page_st
                        .query_row([ref_id], |r| Ok((r.get::<_, Id>(0)?, r.get::<_, i64>(1)?)))
                        .optional()?
                    {
                        Some((d, o)) => (d, Some(ref_id), Some(o)),
                        None => continue,
                    }
                } else {
                    (ref_id, None, None)
                };
                hits.push(SearchHit {
                    doc_id,
                    desk_doc_id: doc_id,
                    doc_name: String::new(),
                    page_id,
                    page_index: page_ord,
                    field,
                    snippet,
                });
            }
            resolved.push(hits);
        }
        let mut doc_sets = resolved
            .iter()
            .map(|h| h.iter().map(|x| x.doc_id).collect::<HashSet<_>>());
        let mut common = doc_sets.next().unwrap_or_default();
        for s in doc_sets {
            common.retain(|d| s.contains(d));
        }
        let mut seen = HashSet::new();
        let mut out = vec![];
        let mut info_st = self.conn.prepare_cached(
            "SELECT d.name, COALESCE(b.binder_id, d.id), COALESCE(bd.folder_id, d.folder_id)
             FROM documents d LEFT JOIN binders b ON b.doc_id=d.id LEFT JOIN documents bd ON bd.id=b.binder_id WHERE d.id=?",
        )?;
        for mut h in resolved.into_iter().flatten() {
            if !common.contains(&h.doc_id) || !seen.insert((h.doc_id, h.page_id, h.field.clone())) {
                continue;
            }
            let Some((name, desk, folder)) = info_st
                .query_row([h.doc_id], |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, Id>(1)?,
                        r.get::<_, Option<Id>>(2)?,
                    ))
                })
                .optional()?
            else {
                continue;
            };
            if folder == Some(trash) {
                continue;
            }
            // Page index relative to the desk item (binders concatenate children).
            if let (Some(pid), true) = (h.page_id, desk != h.doc_id) {
                h.page_index = self
                    .pages(desk)?
                    .iter()
                    .position(|p| p.id == pid)
                    .map(|i| i as i64);
            }
            h.doc_name = name;
            h.desk_doc_id = desk;
            out.push(h);
            if out.len() >= limit {
                break;
            }
        }
        Ok(out)
    }

    /// Recreate documents (e.g. from a `.fdesk` package) in one undoable step.
    /// Returns the new desk item ids and, per restored page (in input order), its new page id.
    pub fn restore_documents(
        &mut self,
        folder: Id,
        docs: &[RestoreDoc],
    ) -> Result<(Vec<Id>, Vec<Id>)> {
        self.step("Restore package", |tx| {
            let mut top = vec![];
            let mut page_ids = vec![];
            for d in docs {
                let pos = match d.pos {
                    Some(p) => p,
                    None => next_free_slot(tx, folder)?,
                };
                let id = restore_one(tx, Some(folder), d, pos, &mut page_ids)?;
                top.push(id);
            }
            Ok((top, page_ids))
        })
    }

    /// Add documents to the folder's binder called `binder_name` (created at `pos` if missing),
    /// all in one undoable step. Returns (binder id, page ids in input order).
    pub fn restore_into_binder(
        &mut self,
        folder: Id,
        binder_name: &str,
        pos: (f64, f64),
        docs: &[RestoreDoc],
        label: &str,
    ) -> Result<(Id, Vec<Id>)> {
        self.step(label, |tx| {
            let existing: Option<Id> = tx
                .query_row(
                    "SELECT id FROM documents WHERE folder_id=? AND kind='binder' AND name=? ORDER BY id DESC LIMIT 1",
                    params![folder, binder_name],
                    |r| r.get(0),
                )
                .optional()?;
            let binder = match existing {
                Some(b) => b,
                None => insert_document(tx, Some(folder), DocKind::Binder, binder_name, pos)?,
            };
            let mut ord: i64 =
                tx.query_row("SELECT COALESCE(MAX(ord),-1)+1 FROM binders WHERE binder_id=?", [binder], |r| r.get(0))?;
            let mut page_ids = vec![];
            for d in docs {
                let id = restore_one(tx, None, d, (0.0, 0.0), &mut page_ids)?;
                tx.execute("INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)", params![binder, id, ord])?;
                ord += 1;
            }
            touch(tx, binder)?;
            Ok((binder, page_ids))
        })
    }

    // ------------------------------------------------------------------ settings / watched / imported

    pub fn setting(&self, key: &str) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT value FROM settings WHERE key=?", [key], |r| {
                r.get(0)
            })
            .optional()?)
    }

    pub fn set_setting(&self, key: &str, value: &str) -> Result<()> {
        self.conn.execute(
            "INSERT INTO settings(key, value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            params![key, value],
        )?;
        Ok(())
    }

    pub fn add_watched_folder(
        &self,
        path: &str,
        target: Id,
        tags: &[String],
        auto_ocr: bool,
    ) -> Result<Id> {
        self.conn.execute(
            "INSERT INTO watched_folders(path, target_folder_id, tags, auto_ocr) VALUES(?,?,?,?)
             ON CONFLICT(path) DO UPDATE SET target_folder_id=excluded.target_folder_id, tags=excluded.tags, auto_ocr=excluded.auto_ocr",
            params![path, target, serde_json::to_string(tags)?, auto_ocr],
        )?;
        Ok(self
            .conn
            .query_row("SELECT id FROM watched_folders WHERE path=?", [path], |r| {
                r.get(0)
            })?)
    }

    pub fn remove_watched_folder(&self, id: Id) -> Result<()> {
        self.conn
            .execute("DELETE FROM watched_folders WHERE id=?", [id])?;
        Ok(())
    }

    pub fn watched_folders(&self) -> Result<Vec<WatchedFolder>> {
        let mut st = self.conn.prepare(
            "SELECT id, path, target_folder_id, tags, auto_ocr FROM watched_folders ORDER BY id",
        )?;
        let v = st
            .query_map([], |r| {
                let tags: String = r.get(3)?;
                Ok(WatchedFolder {
                    id: r.get(0)?,
                    path: r.get(1)?,
                    target_folder_id: r.get(2)?,
                    tags: serde_json::from_str(&tags).unwrap_or_default(),
                    auto_ocr: r.get(4)?,
                })
            })?
            .collect::<rusqlite::Result<_>>()?;
        Ok(v)
    }

    pub fn was_imported(&self, path: &str, size: u64, mtime: i64) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT COUNT(*) FROM imported_files WHERE path=? AND size=? AND mtime=?",
            params![path, size as i64, mtime],
            |r| r.get::<_, i64>(0),
        )? > 0)
    }

    pub fn mark_imported(&self, path: &str, size: u64, mtime: i64, doc: Id) -> Result<()> {
        self.conn.execute(
            "INSERT OR REPLACE INTO imported_files(path, size, mtime, doc_id) VALUES(?,?,?,?)",
            params![path, size as i64, mtime, doc],
        )?;
        Ok(())
    }

    /// Tag documents outside of an explicit user step (used by ingestion; still undoable).
    pub fn tag_quiet(&mut self, docs: &[Id], tags: &[String]) -> Result<()> {
        if tags.is_empty() {
            return Ok(());
        }
        self.step("Tag", |tx| {
            for t in tags {
                add_tag_tx(tx, docs, t)?;
            }
            Ok(())
        })
    }

    /// Append a document to a binder (used by printer auto-bind).
    pub fn append_to_binder(&mut self, binder: Id, doc: Id) -> Result<()> {
        self.step("Bind", |tx| {
            if doc_kind(tx, binder)? != DocKind::Binder {
                return invalid("not a binder");
            }
            let n: i64 = tx.query_row(
                "SELECT COALESCE(MAX(ord),-1)+1 FROM binders WHERE binder_id=?",
                [binder],
                |r| r.get(0),
            )?;
            tx.execute("UPDATE documents SET folder_id=NULL WHERE id=?", [doc])?;
            tx.execute(
                "INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)",
                params![binder, doc, n],
            )?;
            touch(tx, binder)?;
            Ok(())
        })
    }

    /// Add desk items to the end of a binder in one step (dropping cards onto a binder).
    /// Binders are flattened; the dragged order is kept.
    pub fn add_to_binder(&mut self, binder: Id, ids: &[Id]) -> Result<()> {
        self.step("Bind", |tx| {
            if doc_kind(tx, binder)? != DocKind::Binder {
                return invalid("not a binder");
            }
            let mut n: i64 = tx.query_row(
                "SELECT COALESCE(MAX(ord),-1)+1 FROM binders WHERE binder_id=?",
                [binder],
                |r| r.get(0),
            )?;
            for id in ids {
                if *id == binder {
                    continue;
                }
                ensure_desk_item(tx, *id)?;
                let members = if doc_kind(tx, *id)? == DocKind::Binder {
                    let m = binder_member_ids(tx, *id)?;
                    tx.execute("DELETE FROM binders WHERE binder_id=?", [id])?;
                    delete_doc_row(tx, *id)?;
                    m
                } else {
                    vec![*id]
                };
                for m in members {
                    tx.execute("UPDATE documents SET folder_id=NULL WHERE id=?", [m])?;
                    tx.execute(
                        "INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)",
                        params![binder, m, n],
                    )?;
                    n += 1;
                }
            }
            touch(tx, binder)?;
            Ok(())
        })
    }

    pub fn create_empty_binder(&mut self, folder: Id, name: &str) -> Result<Id> {
        self.step("Create binder", |tx| {
            let pos = next_free_slot(tx, folder)?;
            insert_document(tx, Some(folder), DocKind::Binder, name, pos)
        })
    }
}

// ---------------------------------------------------------------------- helpers

#[derive(Debug, Clone, Default, serde::Serialize, serde::Deserialize)]
pub struct RestorePage {
    pub blob: String,
    pub src_index: u32,
    pub width: f64,
    pub height: f64,
    #[serde(default)]
    pub rotation: i32,
    #[serde(default)]
    pub crop: Option<Rect>,
    #[serde(default)]
    pub annotations: Vec<AnnotationKind>,
}

#[derive(Debug, Clone, Default, serde::Serialize, serde::Deserialize)]
pub struct RestoreDoc {
    pub name: String,
    #[serde(default)]
    pub pos: Option<(f64, f64)>,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub numbering: Option<PageNumbering>,
    #[serde(default)]
    pub pages: Vec<RestorePage>,
    /// Non-empty → this is a binder of these documents.
    #[serde(default)]
    pub children: Vec<RestoreDoc>,
}

fn restore_one(
    tx: &Connection,
    folder: Option<Id>,
    d: &RestoreDoc,
    pos: (f64, f64),
    page_ids: &mut Vec<Id>,
) -> Result<Id> {
    let is_binder = !d.children.is_empty();
    let id = insert_document(
        tx,
        folder,
        if is_binder {
            DocKind::Binder
        } else {
            DocKind::Doc
        },
        &d.name,
        pos,
    )?;
    if let Some(n) = &d.numbering {
        tx.execute(
            "UPDATE documents SET numbering=? WHERE id=?",
            params![serde_json::to_string(n)?, id],
        )?;
    }
    if !d.tags.is_empty() {
        for t in &d.tags {
            add_tag_tx(tx, &[id], t)?;
        }
    }
    if is_binder {
        for (i, c) in d.children.iter().enumerate() {
            let cid = restore_one(tx, None, c, (0.0, 0.0), page_ids)?;
            tx.execute(
                "INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)",
                params![id, cid, i as i64],
            )?;
        }
        return Ok(id);
    }
    if d.pages.is_empty() {
        return invalid(format!("document '{}' has no pages", d.name));
    }
    for (i, p) in d.pages.iter().enumerate() {
        tx.execute(
            "INSERT INTO pages(doc_id, ord, blob, src_index, width, height, rotation, crop_x, crop_y, crop_w, crop_h) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            params![id, i as i64, p.blob, p.src_index, p.width, p.height, norm_rotation(p.rotation),
                p.crop.map(|c| c.x), p.crop.map(|c| c.y), p.crop.map(|c| c.w), p.crop.map(|c| c.h)],
        )?;
        let pid = tx.last_insert_rowid();
        for (z, a) in p.annotations.iter().enumerate() {
            tx.execute(
                "INSERT INTO annotations(page_id, kind, z, data, created) VALUES(?,?,?,?,?)",
                params![
                    pid,
                    a.kind_name(),
                    z as i64 + 1,
                    serde_json::to_string(a)?,
                    now_millis()
                ],
            )?;
        }
        page_ids.push(pid);
    }
    Ok(id)
}

fn clear_stack(tx: &Connection, kind: &str) -> Result<()> {
    let ranges: Vec<(i64, i64)> = {
        let mut st =
            tx.prepare_cached("SELECT after_seq, last_seq FROM undo_stack WHERE kind=?")?;
        let v = st
            .query_map([kind], |r| Ok((r.get(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<_>>()?;
        v
    };
    if ranges.is_empty() {
        return Ok(());
    }
    // Range deletes walk the INTEGER PRIMARY KEY; never scan the whole log.
    let mut del = tx.prepare_cached("DELETE FROM undo_log WHERE seq > ? AND seq <= ?")?;
    for (a, b) in ranges {
        del.execute(params![a, b])?;
    }
    tx.execute("DELETE FROM undo_stack WHERE kind=?", [kind])?;
    Ok(())
}

fn insert_folder(
    tx: &Connection,
    parent: Option<Id>,
    name: &str,
    kind: FolderKind,
    link: Option<&str>,
    sort: i64,
) -> Result<Id> {
    tx.execute(
        "INSERT INTO folders(parent_id, name, kind, link_path, sort) VALUES(?,?,?,?,?)",
        params![parent, name, kind.as_str(), link, sort],
    )?;
    Ok(tx.last_insert_rowid())
}

fn insert_document(
    tx: &Connection,
    folder: Option<Id>,
    kind: DocKind,
    name: &str,
    pos: (f64, f64),
) -> Result<Id> {
    let now = now_millis();
    let z: i64 = tx.query_row("SELECT COALESCE(MAX(z),0)+1 FROM documents", [], |r| {
        r.get(0)
    })?;
    tx.execute(
        "INSERT INTO documents(folder_id, kind, name, x, y, z, created, modified) VALUES(?,?,?,?,?,?,?,?)",
        params![folder, if kind == DocKind::Binder { "binder" } else { "doc" }, name, pos.0.max(0.0), pos.1.max(0.0), z, now, now],
    )?;
    Ok(tx.last_insert_rowid())
}

fn insert_pages(tx: &Connection, doc: Id, start_ord: i64, pages: &[NewPage]) -> Result<Vec<Id>> {
    let mut st = tx.prepare_cached(
        "INSERT INTO pages(doc_id, ord, blob, src_index, width, height) VALUES(?,?,?,?,?,?)",
    )?;
    let mut ids = Vec::with_capacity(pages.len());
    for (i, p) in pages.iter().enumerate() {
        st.execute(params![
            doc,
            start_ord + i as i64,
            p.blob,
            p.src_index,
            p.width,
            p.height
        ])?;
        ids.push(tx.last_insert_rowid());
    }
    Ok(ids)
}

fn copy_page(tx: &Connection, page: Id, doc: Id, ord: i64) -> Result<Id> {
    tx.execute(
        "INSERT INTO pages(doc_id, ord, blob, src_index, width, height, rotation, crop_x, crop_y, crop_w, crop_h)
         SELECT ?, ?, blob, src_index, width, height, rotation, crop_x, crop_y, crop_w, crop_h FROM pages WHERE id=?",
        params![doc, ord, page],
    )?;
    let new_id = tx.last_insert_rowid();
    tx.execute(
        "INSERT INTO annotations(page_id, kind, z, data, created) SELECT ?, kind, z, data, created FROM annotations WHERE page_id=? ORDER BY z, id",
        params![new_id, page],
    )?;
    Ok(new_id)
}

fn doc_kind(tx: &Connection, id: Id) -> Result<DocKind> {
    let k: String = tx
        .query_row("SELECT kind FROM documents WHERE id=?", [id], |r| r.get(0))
        .optional()?
        .ok_or_else(|| FdError::NotFound(format!("document {id}")))?;
    Ok(if k == "binder" {
        DocKind::Binder
    } else {
        DocKind::Doc
    })
}

fn first_name(tx: &Connection, id: Id) -> Result<String> {
    Ok(tx.query_row("SELECT name FROM documents WHERE id=?", [id], |r| r.get(0))?)
}

/// Only top-level desk items (not documents hidden inside a binder) may be bound/merged/moved.
fn ensure_desk_item(tx: &Connection, id: Id) -> Result<()> {
    doc_kind(tx, id)?;
    let bound: i64 = tx.query_row("SELECT COUNT(*) FROM binders WHERE doc_id=?", [id], |r| {
        r.get(0)
    })?;
    if bound > 0 {
        return invalid(format!("document {id} is inside a binder"));
    }
    Ok(())
}

fn binder_member_ids(tx: &Connection, binder: Id) -> Result<Vec<Id>> {
    let mut st = tx.prepare_cached("SELECT doc_id FROM binders WHERE binder_id=? ORDER BY ord")?;
    let v = st
        .query_map([binder], |r| r.get(0))?
        .collect::<rusqlite::Result<_>>()?;
    Ok(v)
}

fn page_ids_of(tx: &Connection, doc: Id) -> Result<Vec<Id>> {
    let mut st = tx.prepare_cached("SELECT id FROM pages WHERE doc_id=? ORDER BY ord")?;
    let v = st
        .query_map([doc], |r| r.get(0))?
        .collect::<rusqlite::Result<_>>()?;
    Ok(v)
}

fn page_doc(tx: &Connection, page: Id) -> Result<Id> {
    tx.query_row("SELECT doc_id FROM pages WHERE id=?", [page], |r| r.get(0))
        .optional()?
        .ok_or_else(|| FdError::NotFound(format!("page {page}")))
}

/// (folder, x, y, name, Some((binder, ord)) if bound)
#[allow(clippy::type_complexity)]
fn doc_place(
    tx: &Connection,
    doc: Id,
) -> Result<(Option<Id>, f64, f64, String, Option<(Id, i64)>)> {
    let (f, x, y, n): (Option<Id>, f64, f64, String) = tx
        .query_row(
            "SELECT folder_id, x, y, name FROM documents WHERE id=?",
            [doc],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
        )
        .optional()?
        .ok_or_else(|| FdError::NotFound(format!("document {doc}")))?;
    let b = tx
        .query_row(
            "SELECT binder_id, ord FROM binders WHERE doc_id=?",
            [doc],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .optional()?;
    Ok((f, x, y, n, b))
}

fn add_to_binder_after(tx: &Connection, binder: Id, doc: Id, after_ord: i64) -> Result<()> {
    let members = binder_member_ids(tx, binder)?;
    let mut st = tx.prepare_cached("UPDATE binders SET ord=? WHERE binder_id=? AND doc_id=?")?;
    for (i, m) in members.iter().enumerate() {
        let i = i as i64;
        if i > after_ord {
            st.execute(params![i + 1, binder, m])?;
        }
    }
    tx.execute(
        "INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)",
        params![binder, doc, after_ord + 1],
    )?;
    Ok(())
}

fn renumber(tx: &Connection, doc: Id) -> Result<()> {
    let ids = page_ids_of(tx, doc)?;
    let mut st = tx.prepare_cached("UPDATE pages SET ord=? WHERE id=? AND ord<>?")?;
    for (i, p) in ids.iter().enumerate() {
        st.execute(params![i as i64, p, i as i64])?;
    }
    Ok(())
}

fn touch(tx: &Connection, doc: Id) -> Result<()> {
    tx.execute(
        "UPDATE documents SET modified=? WHERE id=?",
        params![now_millis(), doc],
    )?;
    Ok(())
}

/// Delete a document left with no pages (and a binder left with no members).
fn cleanup_empty(tx: &Connection, doc: Id) -> Result<()> {
    let n: i64 = tx.query_row("SELECT COUNT(*) FROM pages WHERE doc_id=?", [doc], |r| {
        r.get(0)
    })?;
    if n > 0
        || doc_kind(tx, doc)
            .map(|k| k == DocKind::Binder)
            .unwrap_or(true)
    {
        return Ok(());
    }
    let binder: Option<Id> = tx
        .query_row("SELECT binder_id FROM binders WHERE doc_id=?", [doc], |r| {
            r.get(0)
        })
        .optional()?;
    tx.execute("DELETE FROM binders WHERE doc_id=?", [doc])?;
    delete_doc_row(tx, doc)?;
    if let Some(b) = binder {
        let left = binder_member_ids(tx, b)?;
        if left.is_empty() {
            delete_doc_row(tx, b)?;
        } else {
            let mut st =
                tx.prepare_cached("UPDATE binders SET ord=? WHERE binder_id=? AND doc_id=?")?;
            for (i, m) in left.iter().enumerate() {
                st.execute(params![i as i64, b, m])?;
            }
        }
    }
    Ok(())
}

/// Take a document out of the binder holding it (if any). A binder left empty is deleted.
fn detach_from_binder(tx: &Connection, doc: Id) -> Result<Option<Id>> {
    let binder: Option<Id> = tx
        .query_row("SELECT binder_id FROM binders WHERE doc_id=?", [doc], |r| {
            r.get(0)
        })
        .optional()?;
    let Some(b) = binder else { return Ok(None) };
    tx.execute("DELETE FROM binders WHERE doc_id=?", [doc])?;
    let left = binder_member_ids(tx, b)?;
    if left.is_empty() {
        delete_doc_row(tx, b)?;
    } else {
        let mut st =
            tx.prepare_cached("UPDATE binders SET ord=? WHERE binder_id=? AND doc_id=?")?;
        for (i, m) in left.iter().enumerate() {
            st.execute(params![i as i64, b, m])?;
        }
        touch(tx, b)?;
    }
    Ok(Some(b))
}

/// Deep copy of a document or binder (pages, annotations, tags, numbering).
fn duplicate_document(tx: &Connection, id: Id, folder: Option<Id>, pos: (f64, f64)) -> Result<Id> {
    let kind = doc_kind(tx, id)?;
    let name = first_name(tx, id)?;
    let nd = insert_document(tx, folder, kind, &name, pos)?;
    tx.execute(
        "UPDATE documents SET numbering=(SELECT numbering FROM documents WHERE id=?) WHERE id=?",
        params![id, nd],
    )?;
    tx.execute(
        "INSERT INTO doc_tags(doc_id, tag_id) SELECT ?, tag_id FROM doc_tags WHERE doc_id=?",
        params![nd, id],
    )?;
    if kind == DocKind::Binder {
        for (i, m) in binder_member_ids(tx, id)?.iter().enumerate() {
            let c = duplicate_document(tx, *m, None, (0.0, 0.0))?;
            tx.execute(
                "INSERT INTO binders(binder_id, doc_id, ord) VALUES(?,?,?)",
                params![nd, c, i as i64],
            )?;
        }
    } else {
        for (o, p) in page_ids_of(tx, id)?.iter().enumerate() {
            copy_page(tx, *p, nd, o as i64)?;
        }
    }
    Ok(nd)
}

fn delete_doc_row(tx: &Connection, id: Id) -> Result<()> {
    tx.execute("DELETE FROM doc_tags WHERE doc_id=?", [id])?;
    tx.execute("DELETE FROM documents WHERE id=?", [id])?;
    Ok(())
}

fn delete_document_deep(tx: &Connection, id: Id) -> Result<()> {
    let leaves = if doc_kind(tx, id)? == DocKind::Binder {
        binder_member_ids(tx, id)?
    } else {
        vec![]
    };
    for leaf in leaves {
        delete_document_deep(tx, leaf)?;
    }
    tx.execute(
        "DELETE FROM annotations WHERE page_id IN (SELECT id FROM pages WHERE doc_id=?)",
        [id],
    )?;
    tx.execute(
        "DELETE FROM ocr_text WHERE page_id IN (SELECT id FROM pages WHERE doc_id=?)",
        [id],
    )?;
    tx.execute("DELETE FROM pages WHERE doc_id=?", [id])?;
    tx.execute(
        "DELETE FROM binders WHERE binder_id=? OR doc_id=?",
        params![id, id],
    )?;
    delete_doc_row(tx, id)
}

fn add_tag_tx(tx: &Connection, docs: &[Id], tag: &str) -> Result<()> {
    tx.execute("INSERT OR IGNORE INTO tags(name) VALUES(?)", [tag])?;
    let tid: Id = tx.query_row("SELECT id FROM tags WHERE name=?", [tag], |r| r.get(0))?;
    for d in docs {
        tx.execute(
            "INSERT OR IGNORE INTO doc_tags(doc_id, tag_id) VALUES(?,?)",
            params![d, tid],
        )?;
    }
    Ok(())
}

/// First grid cell in the folder not overlapping an existing card.
fn next_free_slot(tx: &Connection, folder: Id) -> Result<(f64, f64)> {
    let mut st = tx.prepare_cached("SELECT x, y FROM documents WHERE folder_id=?")?;
    let occupied: Vec<(f64, f64)> = st
        .query_map([folder], |r| Ok((r.get(0)?, r.get(1)?)))?
        .collect::<rusqlite::Result<_>>()?;
    let cols = 8usize;
    for i in 0.. {
        let x = CARD_GAP + (i % cols) as f64 * (CARD_W + CARD_GAP);
        let y = CARD_GAP + (i / cols) as f64 * (CARD_H + CARD_GAP);
        let hit = occupied
            .iter()
            .any(|(ox, oy)| (ox - x).abs() < CARD_W * 0.6 && (oy - y).abs() < CARD_H * 0.6);
        if !hit {
            return Ok((x, y));
        }
    }
    unreachable!()
}

fn make_snippet(body: &str, term: &str) -> String {
    let lower = body.to_lowercase();
    let t = term.to_lowercase();
    match lower.find(&t) {
        Some(pos) if lower.len() == body.len() => {
            let chars_before = body[..pos].chars().count();
            let start: usize = body
                .char_indices()
                .nth(chars_before.saturating_sub(20))
                .map(|(i, _)| i)
                .unwrap_or(0);
            let end_char = chars_before + term.chars().count() + 20;
            let end: usize = body
                .char_indices()
                .nth(end_char)
                .map(|(i, _)| i)
                .unwrap_or(body.len());
            let hit_end = pos + t.len();
            format!(
                "{}{}[{}]{}{}",
                if start > 0 { "…" } else { "" },
                &body[start..pos],
                &body[pos..hit_end],
                &body[hit_end..end],
                if end < body.len() { "…" } else { "" }
            )
        }
        _ => body.chars().take(60).collect(),
    }
}

/// Natural sort: "doc2" < "doc10".
pub fn natural_cmp(a: &str, b: &str) -> std::cmp::Ordering {
    use std::cmp::Ordering;
    let (mut ai, mut bi) = (a.chars().peekable(), b.chars().peekable());
    loop {
        match (ai.peek().copied(), bi.peek().copied()) {
            (None, None) => return Ordering::Equal,
            (None, _) => return Ordering::Less,
            (_, None) => return Ordering::Greater,
            (Some(x), Some(y)) if x.is_ascii_digit() && y.is_ascii_digit() => {
                let mut na = String::new();
                while let Some(c) = ai.peek().copied().filter(|c| c.is_ascii_digit()) {
                    na.push(c);
                    ai.next();
                }
                let mut nb = String::new();
                while let Some(c) = bi.peek().copied().filter(|c| c.is_ascii_digit()) {
                    nb.push(c);
                    bi.next();
                }
                let o = na
                    .trim_start_matches('0')
                    .len()
                    .cmp(&nb.trim_start_matches('0').len())
                    .then(na.cmp(&nb));
                if o != Ordering::Equal {
                    return o;
                }
            }
            (Some(x), Some(y)) => {
                let o = x.to_lowercase().cmp(y.to_lowercase());
                if o != Ordering::Equal {
                    return o;
                }
                ai.next();
                bi.next();
            }
        }
    }
}

/// One document in the OCR 저장소.
#[derive(Debug, Clone, serde::Serialize)]
pub struct OcrEntry {
    pub doc_id: Id,
    pub name: String,
    pub folder_id: Option<Id>,
    pub pages_with_text: i64,
    pub page_count: i64,
    pub chars: i64,
    pub updated: i64,
}

/// Recognized text of one page (`page` is 1-based).
#[derive(Debug, Clone, serde::Serialize)]
pub struct PageText {
    pub page_id: Id,
    pub page: i64,
    pub source: String,
    pub text: String,
}
