//! Collaboration — pair with other FastDesk users and send each other documents.
//!
//! * **Pairing.** Every desk has an X25519 identity. Collaborators pair either on the local
//!   network (UDP broadcast discovery → "invite" over TCP) or with an invite code sent by
//!   e-mail (`FDINV1.…`). The invitee accepts; the acceptance (sent directly, or returned as
//!   an `FDACC1.…` reply code) proves knowledge of the one-time invite token, so nobody else
//!   can pair with an invite that wasn't meant for them.
//! * **Transfers.** Documents travel end-to-end encrypted (XChaCha20-Poly1305 with the
//!   pair's Diffie-Hellman key) either directly over TCP — queued in an outbox and delivered
//!   whenever the collaborator is reachable — or as an encrypted `.fdshare` file for e-mail,
//!   messengers or USB sticks.
//! * **Records.** Received documents land in 받은 문서, a copy of every sent document is kept
//!   in 보낸 문서, and every transfer is listed with its status. Neither is an undo step.
//! * **Chat.** Paired collaborators exchange text messages, sealed with the pair key and
//!   queued in the same outbox as documents (delivered as soon as the peer is reachable).
//!   A conversation shows the messages and the documents sent either way, in order.
//! * **Shared canvas.** A desk can share chosen folders with its collaborators. They browse
//!   those canvases live over the network (cards, pages, thumbnails — every request and reply
//!   sealed with the pair key) and copy documents to their own canvas. Nothing on the sharing
//!   desk is ever changed by a collaborator.

use crate::desk::{Desk, ImportOptions};
use crate::error::{invalid, FdError, Result};
use crate::events::Event;
use crate::model::{now_millis, Id};
use crate::pdf_engine::AnnotationMode;
use chacha20poly1305::aead::{Aead, KeyInit, Payload};
use chacha20poly1305::{XChaCha20Poly1305, XNonce};
use parking_lot::{Condvar, Mutex};
use rusqlite::{params, OptionalExtension};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::io::{Read, Write};
use std::net::{IpAddr, Ipv4Addr, SocketAddr, TcpListener, TcpStream, UdpSocket};
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU16, Ordering};
use std::sync::{Arc, Weak};
use std::time::{Duration, Instant};
use x25519_dalek::{PublicKey, StaticSecret};

pub const DISCOVERY_PORT: u16 = 47810;
pub const SERVICE_PORT: u16 = 47811;
const MAGIC: &[u8; 4] = b"FDS1";
const FILE_MAGIC: &[u8; 8] = b"FDSHARE1";
const INVITE_PREFIX: &str = "FDINV1.";
const ACCEPT_PREFIX: &str = "FDACC1.";
const MAX_BODY: u64 = 2 << 30;
/// A beacon younger than this means the collaborator is online.
const ONLINE_MS: i64 = 15_000;

// ---------------------------------------------------------------------------- records

#[derive(Debug, Clone, Serialize)]
pub struct Identity {
    pub device: String,
    pub name: String,
    pub email: String,
    pub public: String,
    pub running: bool,
    pub port: u16,
    pub addrs: Vec<String>,
    pub receive: bool,
}

#[derive(Debug, Clone, Serialize)]
pub struct Collaborator {
    pub id: Id,
    pub device: Option<String>,
    pub name: String,
    pub email: String,
    /// invited (waiting for them) · pending (waiting for me) · active · blocked
    pub status: String,
    pub message: String,
    pub online: bool,
    pub last_seen: i64,
    pub addrs: Vec<String>,
    pub created: i64,
    pub sent: i64,
    pub received: i64,
    /// Short fingerprint of the pair key, to compare by phone if in doubt.
    pub fingerprint: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ShareItem {
    pub id: Id,
    pub transfer: String,
    /// out | in
    pub direction: String,
    pub collaborator_id: Id,
    pub peer_name: String,
    pub name: String,
    pub message: String,
    /// fdesk (editable) | pdf (flattened)
    pub format: String,
    pub pages: i64,
    pub size: i64,
    /// out: queued · delivered · exported · cancelled   in: received
    pub status: String,
    pub error: Option<String>,
    pub doc_id: Option<Id>,
    pub unread: bool,
    pub attempts: i64,
    pub created: i64,
    pub updated: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct NearbyPeer {
    pub device: String,
    pub name: String,
    pub email: String,
    pub addr: String,
    /// Collaborator row for this device, if any.
    pub collaborator_id: Option<Id>,
    pub status: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(default)]
pub struct StartOptions {
    /// TCP port; 0 = 47811, or any free port if that is taken.
    pub port: u16,
    pub discovery_port: u16,
    /// Broadcast/listen for other desks on the LAN.
    pub discovery: bool,
}

/// Sent alongside the encrypted document.
#[derive(Debug, Clone, Serialize, Deserialize)]
struct Meta {
    name: String,
    #[serde(default)]
    message: String,
    format: String,
    #[serde(default)]
    pages: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct Code {
    d: String,
    #[serde(default)]
    n: String,
    #[serde(default)]
    e: String,
    k: String,
    #[serde(default)]
    a: Vec<String>,
    t: String,
    #[serde(default)]
    m: String,
    /// Acceptance proof (reply code only).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    p: Option<String>,
}

// ---------------------------------------------------------------------------- crypto

fn random<const N: usize>() -> [u8; N] {
    let mut b = [0u8; N];
    getrandom::fill(&mut b).expect("system random generator");
    b
}

fn unhex32(s: &str) -> Result<[u8; 32]> {
    let v = hex::decode(s).map_err(|_| FdError::Invalid("bad key".into()))?;
    v.try_into()
        .map_err(|_| FdError::Invalid("bad key length".into()))
}

fn pair_key(secret: &StaticSecret, their_public: &str) -> Result<[u8; 32]> {
    let pk = PublicKey::from(unhex32(their_public)?);
    let dh = secret.diffie_hellman(&pk);
    if !dh.was_contributory() {
        return invalid("weak public key");
    }
    let mut h = Sha256::new();
    h.update(b"fastdesk-share-v1");
    h.update(dh.as_bytes());
    Ok(h.finalize().into())
}

fn seal(key: &[u8; 32], aad: &[u8], msg: &[u8]) -> Result<Vec<u8>> {
    let cipher =
        XChaCha20Poly1305::new_from_slice(key).map_err(|_| FdError::Invalid("key".into()))?;
    let n: [u8; 24] = random();
    let ct = cipher
        .encrypt(&XNonce::from(n), Payload { msg, aad })
        .map_err(|_| FdError::Invalid("encrypt failed".into()))?;
    let mut out = Vec::with_capacity(24 + ct.len());
    out.extend_from_slice(&n);
    out.extend_from_slice(&ct);
    Ok(out)
}

fn open(key: &[u8; 32], aad: &[u8], data: &[u8]) -> Result<Vec<u8>> {
    if data.len() < 24 + 16 {
        return invalid("truncated message");
    }
    let cipher =
        XChaCha20Poly1305::new_from_slice(key).map_err(|_| FdError::Invalid("key".into()))?;
    let n: [u8; 24] = data[..24].try_into().unwrap();
    cipher
        .decrypt(
            &XNonce::from(n),
            Payload {
                msg: &data[24..],
                aad,
            },
        )
        .map_err(|_| FdError::Invalid("cannot decrypt: not sent by this collaborator".into()))
}

fn fingerprint(key: &[u8; 32]) -> String {
    let h: [u8; 32] = Sha256::digest(key).into();
    let x = hex::encode_upper(&h[..6]);
    format!("{}-{}-{}", &x[0..4], &x[4..8], &x[8..12])
}

const B64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

fn b64(data: &[u8]) -> String {
    let mut s = String::with_capacity(data.len() * 4 / 3 + 4);
    for c in data.chunks(3) {
        let n = (c[0] as u32) << 16
            | (*c.get(1).unwrap_or(&0) as u32) << 8
            | *c.get(2).unwrap_or(&0) as u32;
        for i in 0..=c.len() {
            s.push(B64[(n >> (18 - 6 * i) & 63) as usize] as char);
        }
    }
    s
}

fn unb64(s: &str) -> Result<Vec<u8>> {
    let mut out = vec![];
    let (mut acc, mut bits) = (0u32, 0);
    for ch in s.bytes().filter(|c| !c.is_ascii_whitespace()) {
        let v = B64
            .iter()
            .position(|&b| b == ch)
            .ok_or_else(|| FdError::Invalid("bad code".into()))? as u32;
        acc = acc << 6 | v;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
        }
    }
    Ok(out)
}

// ---------------------------------------------------------------------------- identity

fn setting(d: &Desk, key: &str) -> Result<Option<String>> {
    d.db.lock().setting(key)
}

fn secret(d: &Desk) -> Result<StaticSecret> {
    let db = d.db.lock();
    let s = match db.setting("share.secret")? {
        Some(s) => unhex32(&s)?,
        None => {
            let s: [u8; 32] = random();
            db.set_setting("share.secret", &hex::encode(s))?;
            db.set_setting("share.device", &hex::encode(random::<16>()))?;
            s
        }
    };
    Ok(StaticSecret::from(s))
}

fn device(d: &Desk) -> Result<String> {
    secret(d)?;
    setting(d, "share.device")?.ok_or_else(|| FdError::NotFound("device id".into()))
}

fn default_name() -> String {
    std::env::var("USERNAME")
        .or_else(|_| std::env::var("USER"))
        .unwrap_or_else(|_| "FastDesk".into())
}

pub fn identity(d: &Desk) -> Result<Identity> {
    let sk = secret(d)?;
    let svc = d.share.lock().clone();
    let port = svc
        .as_ref()
        .map(|s| s.port.load(Ordering::Relaxed))
        .unwrap_or(0);
    Ok(Identity {
        device: device(d)?,
        name: setting(d, "share.name")?
            .filter(|s| !s.is_empty())
            .unwrap_or_else(default_name),
        email: setting(d, "share.email")?.unwrap_or_default(),
        public: hex::encode(PublicKey::from(&sk).as_bytes()),
        running: svc.is_some(),
        port,
        addrs: if port > 0 { local_addrs(port) } else { vec![] },
        receive: setting(d, "share.receive")?.as_deref() != Some("false"),
    })
}

pub fn set_identity(
    d: &Desk,
    name: Option<&str>,
    email: Option<&str>,
    receive: Option<bool>,
) -> Result<Identity> {
    {
        let db = d.db.lock();
        if let Some(n) = name {
            db.set_setting("share.name", n.trim())?;
        }
        if let Some(e) = email {
            db.set_setting("share.email", e.trim())?;
        }
        if let Some(r) = receive {
            db.set_setting("share.receive", if r { "true" } else { "false" })?;
        }
    }
    identity(d)
}

/// LAN addresses others can reach this desk at (best first; loopback last for same-PC use).
fn local_addrs(port: u16) -> Vec<String> {
    let mut v = vec![];
    // Connecting a UDP socket sends nothing; it only picks the outgoing interface.
    for probe in ["192.168.0.1:9", "10.0.0.1:9", "8.8.8.8:9"] {
        if let Ok(s) = UdpSocket::bind("0.0.0.0:0") {
            if s.connect(probe).is_ok() {
                if let Ok(a) = s.local_addr() {
                    let ip = a.ip();
                    if !ip.is_unspecified() && !ip.is_loopback() {
                        let e = format!("{ip}:{port}");
                        if !v.contains(&e) {
                            v.push(e);
                        }
                    }
                }
            }
        }
    }
    v.push(format!("127.0.0.1:{port}"));
    v
}

// ---------------------------------------------------------------------------- db rows

fn row_collab(r: &rusqlite::Row, now: i64) -> rusqlite::Result<Collaborator> {
    let last_seen: i64 = r.get(8)?;
    Ok(Collaborator {
        id: r.get(0)?,
        device: r.get(1)?,
        name: r.get(2)?,
        email: r.get(3)?,
        status: r.get(5)?,
        message: r.get(7)?,
        online: now - last_seen < ONLINE_MS,
        last_seen,
        addrs: serde_json::from_str(&r.get::<_, String>(6)?).unwrap_or_default(),
        created: r.get(9)?,
        sent: r.get(10)?,
        received: r.get(11)?,
        fingerprint: r.get::<_, Option<String>>(4)?.unwrap_or_default(),
    })
}

const COLLAB_COLS: &str = "c.id, c.device, c.name, c.email, c.public, c.status, c.addrs, c.message, c.last_seen, c.created,
    (SELECT COUNT(*) FROM share_items s WHERE s.collab_id=c.id AND s.direction='out'),
    (SELECT COUNT(*) FROM share_items s WHERE s.collab_id=c.id AND s.direction='in')";

pub fn collaborators(d: &Desk) -> Result<Vec<Collaborator>> {
    let sk = secret(d)?;
    let db = d.db.lock();
    let now = now_millis();
    let mut st = db.conn().prepare(&format!(
        "SELECT {COLLAB_COLS} FROM collaborators c ORDER BY c.status='pending' DESC, c.name COLLATE NOCASE"
    ))?;
    let mut v = st
        .query_map([], |r| row_collab(r, now))?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    for c in &mut v {
        c.fingerprint = pair_key(&sk, &c.fingerprint)
            .map(|k| fingerprint(&k))
            .unwrap_or_default();
    }
    Ok(v)
}

pub fn collaborator(d: &Desk, id: Id) -> Result<Collaborator> {
    collaborators(d)?
        .into_iter()
        .find(|c| c.id == id)
        .ok_or_else(|| FdError::NotFound(format!("collaborator {id}")))
}

/// (device, public key, addrs, name) of an active collaborator.
fn peer(d: &Desk, id: Id) -> Result<(String, String, Vec<String>, String)> {
    let db = d.db.lock();
    let r: Option<(Option<String>, Option<String>, String, String, String)> = db
        .conn()
        .query_row(
            "SELECT device, public, addrs, name, status FROM collaborators WHERE id=?",
            [id],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
        )
        .optional()?;
    match r {
        Some((Some(dev), Some(pk), addrs, name, st)) if st == "active" => Ok((
            dev,
            pk,
            serde_json::from_str(&addrs).unwrap_or_default(),
            name,
        )),
        Some(_) => invalid("this collaborator has not accepted yet"),
        None => Err(FdError::NotFound(format!("collaborator {id}"))),
    }
}

fn merge_addrs(old: &str, new: &[String]) -> String {
    let mut v: Vec<String> = new.to_vec();
    for a in serde_json::from_str::<Vec<String>>(old).unwrap_or_default() {
        if !v.contains(&a) {
            v.push(a);
        }
    }
    v.truncate(8);
    serde_json::to_string(&v).unwrap_or_else(|_| "[]".into())
}

fn note_seen(d: &Desk, device: &str, addrs: &[String]) -> Result<Option<Id>> {
    let db = d.db.lock();
    let row: Option<(Id, String)> = db
        .conn()
        .query_row(
            "SELECT id, addrs FROM collaborators WHERE device=?",
            [device],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .optional()?;
    if let Some((id, old)) = row {
        db.conn().execute(
            "UPDATE collaborators SET last_seen=?, addrs=? WHERE id=?",
            params![now_millis(), merge_addrs(&old, addrs), id],
        )?;
        return Ok(Some(id));
    }
    Ok(None)
}

fn row_item(r: &rusqlite::Row) -> rusqlite::Result<ShareItem> {
    Ok(ShareItem {
        id: r.get(0)?,
        transfer: r.get(1)?,
        direction: r.get(2)?,
        collaborator_id: r.get(3)?,
        peer_name: r.get(4)?,
        name: r.get(5)?,
        message: r.get(6)?,
        format: r.get(7)?,
        pages: r.get(8)?,
        size: r.get(9)?,
        status: r.get(10)?,
        error: r.get(11)?,
        doc_id: r.get(12)?,
        unread: r.get::<_, i64>(13)? != 0,
        attempts: r.get(14)?,
        created: r.get(15)?,
        updated: r.get(16)?,
    })
}

const ITEM_COLS: &str = "s.id, s.transfer, s.direction, s.collab_id, COALESCE(c.name, s.peer_name), s.name, s.message, s.format,
    s.pages, s.size, s.status, s.error, s.doc_id, s.unread, s.attempts, s.created, s.updated";

pub fn items(
    d: &Desk,
    direction: Option<&str>,
    collab: Option<Id>,
    limit: i64,
) -> Result<Vec<ShareItem>> {
    let db = d.db.lock();
    let mut st = db.conn().prepare(&format!(
        "SELECT {ITEM_COLS} FROM share_items s LEFT JOIN collaborators c ON c.id=s.collab_id
         WHERE (?1 IS NULL OR s.direction=?1) AND (?2 IS NULL OR s.collab_id=?2)
         ORDER BY s.created DESC, s.id DESC LIMIT ?3"
    ))?;
    let v = st
        .query_map(params![direction, collab, limit.max(1)], row_item)?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    Ok(v)
}

fn item(d: &Desk, id: Id) -> Result<ShareItem> {
    let db = d.db.lock();
    Ok(db.conn().query_row(
        &format!("SELECT {ITEM_COLS} FROM share_items s LEFT JOIN collaborators c ON c.id=s.collab_id WHERE s.id=?"),
        [id],
        row_item,
    )?)
}

pub fn unread(d: &Desk) -> Result<i64> {
    Ok(d.db.lock().conn().query_row(
        "SELECT COUNT(*) FROM share_items WHERE direction='in' AND unread=1",
        [],
        |r| r.get(0),
    )?)
}

pub fn mark_read(d: &Desk, ids: &[Id], all: bool) -> Result<()> {
    let db = d.db.lock();
    if all {
        db.conn()
            .execute("UPDATE share_items SET unread=0 WHERE unread=1", [])?;
    }
    for id in ids {
        db.conn()
            .execute("UPDATE share_items SET unread=0 WHERE id=?", [id])?;
    }
    Ok(())
}

/// Mark the transfer record of a received desk item as read (opened from 받은 문서).
pub fn mark_doc_read(d: &Desk, doc: Id) -> Result<bool> {
    let n = d.db.lock().conn().execute(
        "UPDATE share_items SET unread=0 WHERE direction='in' AND doc_id=? AND unread=1",
        [doc],
    )?;
    Ok(n > 0)
}

/// Delete history rows (the documents themselves stay where they are).
pub fn forget(d: &Desk, ids: &[Id]) -> Result<()> {
    let db = d.db.lock();
    for id in ids {
        let t: Option<String> = db
            .conn()
            .query_row(
                "SELECT transfer FROM share_items WHERE id=? AND direction='out'",
                [id],
                |r| r.get(0),
            )
            .optional()?;
        if let Some(t) = t {
            let _ = std::fs::remove_file(outbox_path(d, &t));
        }
        db.conn()
            .execute("DELETE FROM share_items WHERE id=?", [id])?;
    }
    Ok(())
}

// ---------------------------------------------------------------------------- invites

fn code_of(d: &Desk, token: &str, message: &str, proof: Option<String>) -> Result<Code> {
    let me = identity(d)?;
    Ok(Code {
        d: me.device,
        n: me.name,
        e: me.email,
        k: me.public,
        a: me.addrs,
        t: token.to_string(),
        m: message.to_string(),
        p: proof,
    })
}

fn encode_code(prefix: &str, c: &Code) -> Result<String> {
    Ok(format!("{prefix}{}", b64(&serde_json::to_vec(c)?)))
}

fn decode_code(s: &str) -> Result<(bool, Code)> {
    let s: String = s.split_whitespace().collect();
    // Tolerate the code being pasted together with surrounding mail text.
    let (accept, at) = match (s.find(INVITE_PREFIX), s.find(ACCEPT_PREFIX)) {
        (Some(i), _) => (false, i + INVITE_PREFIX.len()),
        (None, Some(i)) => (true, i + ACCEPT_PREFIX.len()),
        _ => return invalid("this is not a FastDesk invite code"),
    };
    let body: String = s[at..]
        .chars()
        .take_while(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
        .collect();
    let c: Code = serde_json::from_slice(&unb64(&body)?)
        .map_err(|_| FdError::Invalid("damaged invite code".into()))?;
    unhex32(&c.k)?;
    Ok((accept, c))
}

/// Invite someone by e-mail: returns the code to put in the mail (`FDINV1.…`).
pub fn create_invite(d: &Desk, name: &str, email: &str, message: &str) -> Result<(Id, String)> {
    let token = hex::encode(random::<16>());
    let code = encode_code(INVITE_PREFIX, &code_of(d, &token, message, None)?)?;
    let db = d.db.lock();
    db.conn().execute(
        "INSERT INTO collaborators(name, email, status, token, message, created) VALUES(?,?,'invited',?,?,?)",
        params![name.trim(), email.trim(), token, message, now_millis()],
    )?;
    Ok((db.conn().last_insert_rowid(), code))
}

/// Paste a code: an invite (→ pending, waiting for 수락) or a reply code (→ active).
pub fn redeem(d: &Desk, code: &str) -> Result<Collaborator> {
    let (accept, c) = decode_code(code)?;
    if c.d == device(d)? {
        return invalid("this code was made on this desk");
    }
    let id = if accept {
        handle_accept(d, &c, &[])?
    } else {
        receive_invite(d, &c, &[])?
    };
    collaborator(d, id)
}

fn receive_invite(d: &Desk, c: &Code, seen: &[String]) -> Result<Id> {
    let mut addrs = seen.to_vec();
    addrs.extend(c.a.iter().cloned());
    let db = d.db.lock();
    let existing: Option<(Id, String, String)> = db
        .conn()
        .query_row(
            "SELECT id, status, addrs FROM collaborators WHERE device=?",
            [&c.d],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )
        .optional()?;
    match existing {
        Some((_, st, _)) if st == "blocked" => invalid("blocked"),
        Some((id, st, old)) => {
            // Already active: they re-invited (new key?) — refresh and ask again only if the key changed.
            let same_key: bool = db.conn().query_row(
                "SELECT public IS ? FROM collaborators WHERE id=?",
                params![c.k, id],
                |r| r.get(0),
            )?;
            let status = if st == "active" && same_key {
                "active"
            } else {
                "pending"
            };
            db.conn().execute(
                "UPDATE collaborators SET name=?, email=?, public=?, token=?, addrs=?, message=?, status=?, last_seen=? WHERE id=?",
                params![c.n, c.e, c.k, c.t, merge_addrs(&old, &addrs), c.m, status, now_millis(), id],
            )?;
            Ok(id)
        }
        None => {
            let pending: i64 = db.conn().query_row(
                "SELECT COUNT(*) FROM collaborators WHERE status='pending'",
                [],
                |r| r.get(0),
            )?;
            if pending >= 50 {
                return invalid("too many pending invites");
            }
            db.conn().execute(
                "INSERT INTO collaborators(device, name, email, public, status, token, addrs, message, last_seen, created)
                 VALUES(?,?,?,?,'pending',?,?,?,?,?)",
                params![c.d, c.n, c.e, c.k, c.t, merge_addrs("[]", &addrs), c.m, now_millis(), now_millis()],
            )?;
            Ok(db.conn().last_insert_rowid())
        }
    }
}

fn handle_accept(d: &Desk, c: &Code, seen: &[String]) -> Result<Id> {
    let sk = secret(d)?;
    let key = pair_key(&sk, &c.k)?;
    let proof = hex::decode(c.p.as_deref().unwrap_or(""))
        .map_err(|_| FdError::Invalid("bad proof".into()))?;
    if open(&key, b"accept", &proof)? != c.t.as_bytes() {
        return invalid("acceptance does not match the invite");
    }
    let mut addrs = seen.to_vec();
    addrs.extend(c.a.iter().cloned());
    let db = d.db.lock();
    let row: Option<(Id, String)> = db
        .conn()
        .query_row(
            "SELECT id, addrs FROM collaborators WHERE token=? AND status IN ('invited','active') AND (device IS NULL OR device=?)",
            params![c.t, c.d],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .optional()?;
    let Some((id, old)) = row else {
        return invalid("no open invite for this code (already used or cancelled)");
    };
    // The same person may already exist from an older pairing: keep one row.
    db.conn().execute(
        "DELETE FROM collaborators WHERE device=? AND id<>?",
        params![c.d, id],
    )?;
    db.conn().execute(
        "UPDATE collaborators SET device=?, name=CASE WHEN name='' THEN ? ELSE name END,
            email=CASE WHEN ?='' THEN email ELSE ? END, public=?, status='active', token=NULL, addrs=?, last_seen=? WHERE id=?",
        params![c.d, c.n, c.e, c.e, c.k, merge_addrs(&old, &addrs), now_millis(), id],
    )?;
    drop(db);
    d.events.emit(Event::Share {
        what: "paired".into(),
        id,
        name: c.n.clone(),
        from: c.d.clone(),
    });
    Ok(id)
}

/// Accept a pending invite. Tells the inviter directly when reachable; otherwise the returned
/// reply code (`FDACC1.…`) has to be sent back to them.
pub fn accept(d: &Desk, id: Id) -> Result<(bool, String)> {
    type Row = (
        Option<String>,
        Option<String>,
        String,
        String,
        Option<String>,
    );
    let (token, public, addrs, st, dev): Row = d.db.lock().conn().query_row(
        "SELECT token, public, addrs, status, device FROM collaborators WHERE id=?",
        [id],
        |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
    )?;
    let (Some(token), Some(public)) = (token, public) else {
        return invalid("nothing to accept");
    };
    if st != "pending" && st != "active" {
        return invalid("nothing to accept");
    }
    let key = pair_key(&secret(d)?, &public)?;
    let proof = hex::encode(seal(&key, b"accept", token.as_bytes())?);
    let c = code_of(d, &token, "", Some(proof))?;
    d.db.lock()
        .conn()
        .execute("UPDATE collaborators SET status='active' WHERE id=?", [id])?;
    let addrs: Vec<String> = serde_json::from_str(&addrs).unwrap_or_default();
    let delivered = request(
        &addrs,
        &json!({"kind": "accept", "code": c, "to": dev}),
        &[],
    )
    .is_ok();
    if delivered {
        d.db.lock()
            .conn()
            .execute("UPDATE collaborators SET token=NULL WHERE id=?", [id])?;
    }
    Ok((delivered, encode_code(ACCEPT_PREFIX, &c)?))
}

/// Decline a pending invite or cancel one I sent; also removes a collaborator.
pub fn remove(d: &Desk, id: Id) -> Result<()> {
    type Row = (String, Option<String>, String, Option<String>);
    let row: Option<Row> =
        d.db.lock()
            .conn()
            .query_row(
                "SELECT status, token, addrs, device FROM collaborators WHERE id=?",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
    if let Some((st, Some(token), addrs, dev)) = row {
        if st == "pending" {
            let me = device(d)?;
            let addrs: Vec<String> = serde_json::from_str(&addrs).unwrap_or_default();
            // Best effort; the inviter's row simply stays "invited" otherwise.
            std::thread::spawn(move || {
                let _ = request(
                    &addrs,
                    &json!({"kind": "decline", "token": token, "device": me, "to": dev}),
                    &[],
                );
            });
        }
    }
    let db = d.db.lock();
    db.conn().execute(
        "UPDATE share_items SET peer_name=(SELECT name FROM collaborators WHERE id=?1) WHERE collab_id=?1",
        [id],
    )?;
    db.conn().execute(
        "UPDATE share_items SET status='cancelled', error=NULL WHERE collab_id=? AND status='queued'",
        [id],
    )?;
    // the conversation goes with the collaborator (sent / received documents stay listed)
    db.conn()
        .execute("DELETE FROM chat_messages WHERE collab_id=?", [id])?;
    db.conn()
        .execute("DELETE FROM collaborators WHERE id=?", [id])?;
    Ok(())
}

pub fn set_blocked(d: &Desk, id: Id, blocked: bool) -> Result<()> {
    let db = d.db.lock();
    let has_key: bool = db.conn().query_row(
        "SELECT public IS NOT NULL AND device IS NOT NULL FROM collaborators WHERE id=?",
        [id],
        |r| r.get(0),
    )?;
    let st = if blocked {
        "blocked"
    } else if has_key {
        "active"
    } else {
        "invited"
    };
    db.conn().execute(
        "UPDATE collaborators SET status=? WHERE id=?",
        params![st, id],
    )?;
    Ok(())
}

pub fn rename(d: &Desk, id: Id, name: &str) -> Result<()> {
    d.db.lock().conn().execute(
        "UPDATE collaborators SET name=? WHERE id=?",
        params![name.trim(), id],
    )?;
    Ok(())
}

/// Invite a desk found on the local network.
pub fn invite_nearby(d: &Desk, device_id: &str, message: &str) -> Result<Id> {
    let svc = service(d)?;
    let peer = svc
        .nearby
        .lock()
        .get(device_id)
        .cloned()
        .ok_or_else(|| FdError::NotFound("this desk is no longer on the network".into()))?;
    let token = hex::encode(random::<16>());
    let c = code_of(d, &token, message, None)?;
    request(
        std::slice::from_ref(&peer.0.addr),
        &json!({"kind": "invite", "code": c, "to": device_id}),
        &[],
    )?;
    let db = d.db.lock();
    // Keep an existing row (e.g. re-inviting someone who removed me) instead of duplicating.
    let existing: Option<Id> = db
        .conn()
        .query_row(
            "SELECT id FROM collaborators WHERE device=?",
            [device_id],
            |r| r.get(0),
        )
        .optional()?;
    if let Some(id) = existing {
        db.conn().execute(
            "UPDATE collaborators SET status=CASE WHEN status='active' THEN 'active' ELSE 'invited' END, token=?, message=? WHERE id=?",
            params![token, message, id],
        )?;
        return Ok(id);
    }
    db.conn().execute(
        "INSERT INTO collaborators(device, name, email, status, token, addrs, message, last_seen, created)
         VALUES(?,?,?,'invited',?,?,?,?,?)",
        params![
            device_id,
            peer.0.name,
            peer.0.email,
            token,
            merge_addrs("[]", std::slice::from_ref(&peer.0.addr)),
            message,
            now_millis(),
            now_millis()
        ],
    )?;
    Ok(db.conn().last_insert_rowid())
}

pub fn nearby(d: &Desk) -> Result<Vec<NearbyPeer>> {
    let Some(svc) = d.share.lock().clone() else {
        return Ok(vec![]);
    };
    let me = device(d)?;
    let list: Vec<NearbyPeer> = svc
        .nearby
        .lock()
        .values()
        .filter(|(p, t)| t.elapsed() < Duration::from_millis(ONLINE_MS as u64) && p.device != me)
        .map(|(p, _)| p.clone())
        .collect();
    let db = d.db.lock();
    let mut out = vec![];
    for mut p in list {
        if let Some((id, st)) = db
            .conn()
            .query_row(
                "SELECT id, status FROM collaborators WHERE device=?",
                [&p.device],
                |r| Ok((r.get::<_, Id>(0)?, r.get::<_, String>(1)?)),
            )
            .optional()?
        {
            p.collaborator_id = Some(id);
            p.status = Some(st);
        }
        out.push(p);
    }
    out.sort_by_key(|p| p.name.to_lowercase());
    Ok(out)
}

// ---------------------------------------------------------------------------- sending

fn outbox_path(d: &Desk, transfer: &str) -> std::path::PathBuf {
    d.root()
        .join("share")
        .join("outbox")
        .join(format!("{transfer}.bin"))
}

/// Plain payload: u32 meta length · meta JSON · document bytes.
fn build_payload(d: &Desk, doc: Id, format: &str, message: &str) -> Result<(Meta, Vec<u8>)> {
    let (name, pages) = {
        let db = d.db.lock();
        (db.document(doc)?.name, db.pages(doc)?.len() as i64)
    };
    let bytes = match format {
        "pdf" => d.export_pdf_bytes(&[doc], AnnotationMode::Flatten)?,
        _ => {
            let tmp = d.temp_path("fdesk");
            d.save_package(&[doc], &tmp)?;
            let b = std::fs::read(&tmp);
            let _ = std::fs::remove_file(&tmp);
            b?
        }
    };
    let meta = Meta {
        name,
        message: message.to_string(),
        format: if format == "pdf" { "pdf" } else { "fdesk" }.into(),
        pages,
    };
    let mj = serde_json::to_vec(&meta)?;
    let mut out = Vec::with_capacity(4 + mj.len() + bytes.len());
    out.extend_from_slice(&(mj.len() as u32).to_be_bytes());
    out.extend_from_slice(&mj);
    out.extend_from_slice(&bytes);
    Ok((meta, out))
}

fn split_payload(p: &[u8]) -> Result<(Meta, &[u8])> {
    if p.len() < 4 {
        return invalid("empty payload");
    }
    let n = u32::from_be_bytes(p[..4].try_into().unwrap()) as usize;
    if p.len() < 4 + n {
        return invalid("truncated payload");
    }
    Ok((serde_json::from_slice(&p[4..4 + n])?, &p[4 + n..]))
}

/// Keep a copy of the sent desk items in 보낸 문서 (not undoable).
fn keep_sent_copy(d: &Desk, doc: Id) -> Result<Id> {
    let mut db = d.db.lock();
    let sent = db.system_folders()?.sent;
    let ids = db.untracked(|db| db.copy_into_folder(&[doc], sent))?;
    Ok(ids[0])
}

#[allow(clippy::too_many_arguments)]
fn insert_item(
    d: &Desk,
    transfer: &str,
    direction: &str,
    collab: Id,
    peer_name: &str,
    meta: &Meta,
    size: usize,
    status: &str,
    doc: Option<Id>,
) -> Result<Id> {
    let db = d.db.lock();
    let now = now_millis();
    db.conn().execute(
        "INSERT INTO share_items(transfer, direction, collab_id, peer_name, name, message, format, pages, size, status, doc_id, unread, created, updated)
         VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        params![
            transfer,
            direction,
            collab,
            peer_name,
            meta.name,
            meta.message,
            meta.format,
            meta.pages,
            size as i64,
            status,
            doc,
            (direction == "in") as i64,
            now,
            now
        ],
    )?;
    Ok(db.conn().last_insert_rowid())
}

/// Send desk items to collaborators. Each (item, collaborator) pair is one transfer, queued
/// in the outbox and delivered as soon as the collaborator is reachable.
pub fn send(
    d: &Desk,
    docs: &[Id],
    to: &[Id],
    message: &str,
    format: &str,
) -> Result<Vec<ShareItem>> {
    if docs.is_empty() || to.is_empty() {
        return invalid("choose documents and at least one collaborator");
    }
    let peers: Vec<(Id, String)> = to
        .iter()
        .map(|id| peer(d, *id).map(|p| (*id, p.3)))
        .collect::<Result<_>>()?;
    let dir = d.root().join("share").join("outbox");
    std::fs::create_dir_all(&dir)?;
    let mut out = vec![];
    for doc in docs {
        let (meta, payload) = build_payload(d, *doc, format, message)?;
        let copy = keep_sent_copy(d, *doc)?;
        for (cid, name) in &peers {
            let transfer = hex::encode(random::<16>());
            std::fs::write(outbox_path(d, &transfer), &payload)?;
            let id = insert_item(
                d,
                &transfer,
                "out",
                *cid,
                name,
                &meta,
                payload.len(),
                "queued",
                Some(copy),
            )?;
            out.push(item(d, id)?);
        }
    }
    if let Some(svc) = d.share.lock().clone() {
        svc.kick();
    }
    Ok(out)
}

/// Send by file: an encrypted `.fdshare` only this collaborator can open.
pub fn export_file(
    d: &Desk,
    doc: Id,
    to: Id,
    message: &str,
    format: &str,
    path: &Path,
) -> Result<ShareItem> {
    let (dev, public, _, name) = peer(d, to)?;
    let key = pair_key(&secret(d)?, &public)?;
    let (meta, payload) = build_payload(d, doc, format, message)?;
    let transfer = hex::encode(random::<16>());
    let me = identity(d)?;
    let header = serde_json::to_vec(&json!({
        "from": me.device, "from_name": me.name, "to": dev, "transfer": transfer, "name": meta.name,
    }))?;
    let sealed = seal(&key, transfer.as_bytes(), &payload)?;
    let mut f = Vec::with_capacity(16 + header.len() + sealed.len());
    f.extend_from_slice(FILE_MAGIC);
    f.extend_from_slice(&(header.len() as u32).to_be_bytes());
    f.extend_from_slice(&header);
    f.extend_from_slice(&sealed);
    crate::desk::write_atomic(path, &f)?;
    let copy = keep_sent_copy(d, doc)?;
    let id = insert_item(
        d,
        &transfer,
        "out",
        to,
        &name,
        &meta,
        payload.len(),
        "exported",
        Some(copy),
    )?;
    item(d, id)
}

/// Open a `.fdshare` file a collaborator sent: decrypts it into 받은 문서.
pub fn import_file(d: &Desk, path: &Path) -> Result<ShareItem> {
    let f = std::fs::read(path)?;
    if f.len() < 12 || &f[..8] != FILE_MAGIC {
        return invalid("not a FastDesk share file");
    }
    let n = u32::from_be_bytes(f[8..12].try_into().unwrap()) as usize;
    if f.len() < 12 + n {
        return invalid("damaged share file");
    }
    let h: Value = serde_json::from_slice(&f[12..12 + n])?;
    let s = |k: &str| h.get(k).and_then(|v| v.as_str()).unwrap_or("").to_string();
    if s("to") != device(d)? {
        return invalid(format!(
            "this file was sent to someone else (from {})",
            s("from_name")
        ));
    }
    let id = receive_doc(d, &s("from"), &s("transfer"), &f[12 + n..])?;
    item(d, id)
}

/// Decrypt + import a document from collaborator `from`. Idempotent per transfer.
fn receive_doc(d: &Desk, from: &str, transfer: &str, sealed: &[u8]) -> Result<Id> {
    if transfer.is_empty() || transfer.len() > 64 {
        return invalid("bad transfer id");
    }
    let row: Option<(Id, Option<String>, String, String)> =
        d.db.lock()
            .conn()
            .query_row(
                "SELECT id, public, status, name FROM collaborators WHERE device=?",
                [from],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
    let Some((cid, Some(public), status, peer_name)) = row else {
        return invalid("not a collaborator of this desk");
    };
    if status != "active" {
        return invalid(if status == "blocked" {
            "blocked"
        } else {
            "not a collaborator of this desk"
        });
    }
    let key = pair_key(&secret(d)?, &public)?;
    let payload = open(&key, transfer.as_bytes(), sealed)?;
    // Authenticated first: a replayed or tampered copy never matches an earlier transfer.
    if let Some(id) =
        d.db.lock()
            .conn()
            .query_row(
                "SELECT id FROM share_items WHERE transfer=? AND direction='in' AND collab_id=?",
                params![transfer, cid],
                |r| r.get(0),
            )
            .optional()?
    {
        return Ok(id);
    }
    let (meta, bytes) = split_payload(&payload)?;
    let folder = d.db.lock().system_folders()?.received;
    let doc = if meta.format == "pdf" {
        d.import_bytes(
            bytes,
            &format!("{}.pdf", meta.name),
            &ImportOptions {
                folder: Some(folder),
                name: Some(meta.name.clone()),
                source: Some("share".into()),
                untracked: true,
                ..Default::default()
            },
        )?
    } else {
        let tmp = d.temp_path("fdesk");
        std::fs::write(&tmp, bytes)?;
        let r = d.restore_package_with(&tmp, Some(folder), true);
        let _ = std::fs::remove_file(&tmp);
        *r?.first()
            .ok_or_else(|| FdError::Invalid("empty package".into()))?
    };
    let id = insert_item(
        d,
        transfer,
        "in",
        cid,
        &peer_name,
        &meta,
        payload.len(),
        "received",
        Some(doc),
    )?;
    d.events.emit(Event::Share {
        what: "received".into(),
        id,
        name: meta.name.clone(),
        from: peer_name,
    });
    d.events.emit(Event::Changed {
        what: "share".into(),
    });
    Ok(id)
}

pub fn retry(d: &Desk, id: Id) -> Result<()> {
    d.db.lock().conn().execute(
        "UPDATE share_items SET status='queued', attempts=0, error=NULL, updated=? WHERE id=? AND direction='out' AND status IN ('queued','cancelled')",
        params![now_millis(), id],
    )?;
    if let Some(svc) = d.share.lock().clone() {
        svc.kick();
    }
    Ok(())
}

pub fn cancel(d: &Desk, id: Id) -> Result<()> {
    d.db.lock().conn().execute(
        "UPDATE share_items SET status='cancelled', error=NULL, updated=? WHERE id=? AND direction='out' AND status='queued'",
        params![now_millis(), id],
    )?;
    Ok(())
}

// ---------------------------------------------------------------------------- wire

fn write_frame(s: &mut impl Write, header: &Value, body: &[u8]) -> std::io::Result<()> {
    let h = serde_json::to_vec(header)?;
    s.write_all(MAGIC)?;
    s.write_all(&(h.len() as u32).to_be_bytes())?;
    s.write_all(&h)?;
    s.write_all(&(body.len() as u64).to_be_bytes())?;
    s.write_all(body)?;
    s.flush()
}

fn read_frame(s: &mut impl Read) -> Result<(Value, Vec<u8>)> {
    let mut m = [0u8; 4];
    s.read_exact(&mut m)?;
    if &m != MAGIC {
        return invalid("not a FastDesk peer");
    }
    let mut n4 = [0u8; 4];
    s.read_exact(&mut n4)?;
    let hn = u32::from_be_bytes(n4) as usize;
    if hn > 1 << 20 {
        return invalid("header too large");
    }
    let mut h = vec![0u8; hn];
    s.read_exact(&mut h)?;
    let mut n8 = [0u8; 8];
    s.read_exact(&mut n8)?;
    let bn = u64::from_be_bytes(n8);
    if bn > MAX_BODY {
        return invalid("document too large");
    }
    let mut body = vec![];
    s.take(bn).read_to_end(&mut body)?;
    if body.len() as u64 != bn {
        return invalid("connection closed early");
    }
    Ok((serde_json::from_slice(&h)?, body))
}

/// One request/response round trip, trying each address in turn.
fn request(addrs: &[String], header: &Value, body: &[u8]) -> Result<Value> {
    Ok(request_full(addrs, header, body)?.0)
}

/// As `request`, also returning the reply body.
fn request_full(addrs: &[String], header: &Value, body: &[u8]) -> Result<(Value, Vec<u8>)> {
    let mut last = FdError::NotFound("no address for this collaborator".into());
    for a in addrs {
        let Ok(sa) = a.parse::<SocketAddr>() else {
            continue;
        };
        let r = (|| -> Result<(Value, Vec<u8>)> {
            let mut s = TcpStream::connect_timeout(&sa, Duration::from_millis(1500))?;
            s.set_write_timeout(Some(Duration::from_secs(60)))?;
            s.set_read_timeout(Some(Duration::from_secs(120)))?;
            write_frame(&mut s, header, body)?;
            let (resp, rbody) = read_frame(&mut s)?;
            if resp.get("ok").and_then(|v| v.as_bool()) == Some(true) {
                Ok((resp, rbody))
            } else if resp.get("skip").and_then(|v| v.as_bool()) == Some(true) {
                // Another desk answered at this address (e.g. 127.0.0.1 on the wrong PC): keep looking.
                Err(FdError::NotFound("a different desk answered".into()))
            } else {
                Err(FdError::Invalid(
                    resp.get("error")
                        .and_then(|v| v.as_str())
                        .unwrap_or("refused")
                        .to_string(),
                ))
            }
        })();
        match r {
            Ok(v) => return Ok(v),
            // The peer answered and said no: don't keep trying other addresses.
            Err(e @ FdError::Invalid(_)) => return Err(e),
            Err(e) => last = e,
        }
    }
    Err(last)
}

fn handle(d: &Desk, peer_ip: IpAddr, header: &Value, body: &[u8]) -> Result<Value> {
    let kind = header.get("kind").and_then(|v| v.as_str()).unwrap_or("");
    if let Some(to) = header.get("to").and_then(|v| v.as_str()) {
        if to != device(d)? {
            return Ok(json!({"ok": false, "skip": true, "error": "wrong desk"}));
        }
    }
    let port = |c: &Code| -> Vec<String> {
        // The address they connected from + their announced port, tried first next time.
        c.a.first()
            .and_then(|a| a.rsplit(':').next())
            .map(|p| vec![format!("{peer_ip}:{p}")])
            .unwrap_or_default()
    };
    match kind {
        "invite" => {
            let c: Code =
                serde_json::from_value(header.get("code").cloned().unwrap_or(Value::Null))?;
            unhex32(&c.k)?;
            let id = receive_invite(d, &c, &port(&c))?;
            if collaborator(d, id)?.status == "pending" {
                d.events.emit(Event::Share {
                    what: "invite".into(),
                    id,
                    name: c.n.clone(),
                    from: c.d.clone(),
                });
            }
            Ok(json!({"ok": true}))
        }
        "accept" => {
            let c: Code =
                serde_json::from_value(header.get("code").cloned().unwrap_or(Value::Null))?;
            handle_accept(d, &c, &port(&c))?;
            Ok(json!({"ok": true}))
        }
        "decline" => {
            let token = header.get("token").and_then(|v| v.as_str()).unwrap_or("");
            let dev = header.get("device").and_then(|v| v.as_str()).unwrap_or("");
            let db = d.db.lock();
            let row: Option<(Id, String)> = db
                .conn()
                .query_row(
                    "SELECT id, name FROM collaborators WHERE token=? AND status='invited' AND (device IS NULL OR device=?)",
                    params![token, dev],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .optional()?;
            if let Some((id, name)) = row {
                db.conn()
                    .execute("DELETE FROM collaborators WHERE id=?", [id])?;
                drop(db);
                d.events.emit(Event::Share {
                    what: "declined".into(),
                    id,
                    name,
                    from: dev.into(),
                });
            }
            Ok(json!({"ok": true}))
        }
        "doc" => {
            if setting(d, "share.receive")?.as_deref() == Some("false") {
                return invalid("this desk is not receiving documents right now");
            }
            let from = header.get("from").and_then(|v| v.as_str()).unwrap_or("");
            if header.get("to").is_none() {
                return invalid("wrong recipient");
            }
            let transfer = header
                .get("transfer")
                .and_then(|v| v.as_str())
                .unwrap_or("");
            receive_doc(d, from, transfer, body)?;
            if let Some(p) = header.get("port").and_then(|v| v.as_u64()) {
                note_seen(d, from, &[format!("{peer_ip}:{p}")])?;
            }
            Ok(json!({"ok": true}))
        }
        "chat" => {
            let from = header.get("from").and_then(|v| v.as_str()).unwrap_or("");
            let msg = header.get("msg").and_then(|v| v.as_str()).unwrap_or("");
            receive_chat(d, from, msg, body)?;
            if let Some(p) = header.get("port").and_then(|v| v.as_u64()) {
                note_seen(d, from, &[format!("{peer_ip}:{p}")])?;
            }
            Ok(json!({"ok": true}))
        }
        _ => invalid(format!("unknown request {kind}")),
    }
}

// ---------------------------------------------------------------------------- shared canvas

/// A folder this desk shares with its collaborators, as they see it.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RemoteFolder {
    pub id: Id,
    pub name: String,
    pub kind: String,
    pub count: i64,
}

/// Folders shared with the collaborators (setting `share.folders`, a JSON id list).
pub fn shared_folders(d: &Desk) -> Result<Vec<Id>> {
    let ids: Vec<Id> = setting(d, "share.folders")?
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default();
    let db = d.db.lock();
    let existing: Vec<Id> = db.list_folders()?.into_iter().map(|f| f.id).collect();
    let trash = db.system_folders()?.trash;
    Ok(ids
        .into_iter()
        .filter(|i| existing.contains(i) && *i != trash)
        .collect())
}

/// Share a folder's canvas with the collaborators (or stop sharing it).
pub fn set_folder_shared(d: &Desk, folder: Id, shared: bool) -> Result<()> {
    let mut ids = shared_folders(d)?;
    ids.retain(|i| *i != folder);
    if shared {
        let db = d.db.lock();
        if db.folder_kind(folder)? == crate::model::FolderKind::Trash {
            return invalid("the trash cannot be shared");
        }
        drop(db);
        ids.push(folder);
    }
    d.db.lock()
        .set_setting("share.folders", &serde_json::to_string(&ids)?)?;
    Ok(())
}

/// u32 JSON length · JSON · bytes.
fn pack(v: &Value, bytes: &[u8]) -> Result<Vec<u8>> {
    let j = serde_json::to_vec(v)?;
    let mut out = Vec::with_capacity(4 + j.len() + bytes.len());
    out.extend_from_slice(&(j.len() as u32).to_be_bytes());
    out.extend_from_slice(&j);
    out.extend_from_slice(bytes);
    Ok(out)
}

fn unpack(p: &[u8]) -> Result<(Value, Vec<u8>)> {
    if p.len() < 4 {
        return invalid("empty reply");
    }
    let n = u32::from_be_bytes(p[..4].try_into().unwrap()) as usize;
    if p.len() < 4 + n {
        return invalid("truncated reply");
    }
    Ok((serde_json::from_slice(&p[4..4 + n])?, p[4 + n..].to_vec()))
}

/// A document a collaborator may look at: on the canvas of a shared folder.
fn shared_doc(d: &Desk, doc: Id) -> Result<()> {
    let folder = d.db.lock().document(doc)?.folder_id;
    match folder {
        Some(f) if shared_folders(d)?.contains(&f) => Ok(()),
        _ => invalid("this document is not shared"),
    }
}

/// Answer one browse request of a collaborator (only shared folders, read-only).
fn serve(d: &Desk, req: &Value) -> Result<Vec<u8>> {
    let op = req.get("op").and_then(|v| v.as_str()).unwrap_or("");
    let num = |k: &str| req.get(k).and_then(|v| v.as_i64()).unwrap_or(-1);
    match op {
        "folders" => {
            let shared = shared_folders(d)?;
            let db = d.db.lock();
            let mut out = vec![];
            for f in db.list_folders()? {
                if shared.contains(&f.id) {
                    out.push(RemoteFolder {
                        id: f.id,
                        count: db.list_documents(f.id)?.len() as i64,
                        name: f.name,
                        kind: serde_json::to_value(f.kind)?
                            .as_str()
                            .unwrap_or("")
                            .to_string(),
                    });
                }
            }
            pack(&serde_json::to_value(out)?, &[])
        }
        "docs" => {
            let folder = num("folder");
            if !shared_folders(d)?.contains(&folder) {
                return invalid("this folder is not shared");
            }
            pack(
                &serde_json::to_value(d.db.lock().list_documents(folder)?)?,
                &[],
            )
        }
        "pages" => {
            let doc = num("doc");
            shared_doc(d, doc)?;
            pack(&serde_json::to_value(d.db.lock().pages(doc)?)?, &[])
        }
        "annots" => {
            let (doc, page) = (num("doc"), num("page"));
            shared_doc(d, doc)?;
            let db = d.db.lock();
            if !db.pages(doc)?.iter().any(|p| p.id == page) {
                return invalid("no such page");
            }
            pack(&serde_json::to_value(db.annotations(page)?)?, &[])
        }
        "tile" => {
            let doc = num("doc");
            shared_doc(d, doc)?;
            let blob = req.get("blob").and_then(|v| v.as_str()).unwrap_or("");
            let src = num("src");
            if !d
                .db
                .lock()
                .pages(doc)?
                .iter()
                .any(|p| p.blob == blob && p.src_index as i64 == src)
            {
                return invalid("no such page");
            }
            let level = num("level").clamp(0, 2) as u8;
            let (img, w, h) = d.tiles.export_level(blob, src as u32, level)?;
            pack(&json!({"w": w, "h": h, "level": level}), &img)
        }
        "fetch" => {
            let doc = num("doc");
            shared_doc(d, doc)?;
            let (_, payload) = build_payload(d, doc, "fdesk", "")?;
            pack(&json!({}), &payload)
        }
        _ => invalid(format!("unknown browse request {op}")),
    }
}

fn handle_browse(
    d: &Desk,
    peer_ip: IpAddr,
    header: &Value,
    body: &[u8],
) -> Result<(Value, Vec<u8>)> {
    if header.get("to").and_then(|v| v.as_str()) != Some(device(d)?.as_str()) {
        return Ok((
            json!({"ok": false, "skip": true, "error": "wrong desk"}),
            vec![],
        ));
    }
    let from = header.get("from").and_then(|v| v.as_str()).unwrap_or("");
    let nonce = header.get("nonce").and_then(|v| v.as_str()).unwrap_or("");
    if nonce.is_empty() || nonce.len() > 64 {
        return invalid("bad request");
    }
    let row: Option<(Option<String>, String)> =
        d.db.lock()
            .conn()
            .query_row(
                "SELECT public, status FROM collaborators WHERE device=?",
                [from],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
    let Some((Some(public), status)) = row else {
        return invalid("not a collaborator of this desk");
    };
    if status != "active" {
        return invalid("not a collaborator of this desk");
    }
    let key = pair_key(&secret(d)?, &public)?;
    let req: Value =
        serde_json::from_slice(&open(&key, format!("browse:{nonce}").as_bytes(), body)?)?;
    if let Some(p) = header.get("port").and_then(|v| v.as_u64()) {
        note_seen(d, from, &[format!("{peer_ip}:{p}")])?;
    }
    let reply = serve(d, &req)?;
    Ok((
        json!({"ok": true}),
        seal(&key, format!("reply:{nonce}").as_bytes(), &reply)?,
    ))
}

/// One sealed browse round trip to a collaborator's desk.
fn browse(d: &Desk, collab: Id, req: Value) -> Result<(Value, Vec<u8>)> {
    let (dev, public, addrs, _) = peer(d, collab)?;
    let key = pair_key(&secret(d)?, &public)?;
    let nonce = hex::encode(random::<12>());
    let body = seal(
        &key,
        format!("browse:{nonce}").as_bytes(),
        &serde_json::to_vec(&req)?,
    )?;
    let port = d
        .share
        .lock()
        .as_ref()
        .map(|s| s.port.load(Ordering::Relaxed));
    let (_, rbody) = request_full(
        &addrs,
        &json!({"kind": "browse", "from": device(d)?, "to": dev, "nonce": nonce, "port": port}),
        &body,
    )?;
    unpack(&open(&key, format!("reply:{nonce}").as_bytes(), &rbody)?)
}

/// Folders a collaborator shares with this desk.
pub fn remote_folders(d: &Desk, collab: Id) -> Result<Vec<RemoteFolder>> {
    Ok(serde_json::from_value(
        browse(d, collab, json!({"op": "folders"}))?.0,
    )?)
}

/// Cards on a collaborator's shared canvas (their ids are only meaningful on their desk).
pub fn remote_docs(d: &Desk, collab: Id, folder: Id) -> Result<Value> {
    Ok(browse(d, collab, json!({"op": "docs", "folder": folder}))?.0)
}

pub fn remote_pages(d: &Desk, collab: Id, doc: Id) -> Result<Value> {
    Ok(browse(d, collab, json!({"op": "pages", "doc": doc}))?.0)
}

pub fn remote_annots(d: &Desk, collab: Id, doc: Id, page: Id) -> Result<Value> {
    Ok(browse(d, collab, json!({"op": "annots", "doc": doc, "page": page}))?.0)
}

/// Make a page of a collaborator's document drawable here: its tiles at `level` (0 = card
/// thumbnail … 2) go into the local tile cache (a `tile_ready` event follows). Pages whose
/// source this desk already has render locally. Returns whether anything was fetched.
pub fn remote_tile(d: &Desk, collab: Id, doc: Id, blob: &str, src: u32, level: u8) -> Result<bool> {
    if d.blobs.contains(blob)
        || (d.tiles.is_foreign(blob, src) && d.tiles.has_l2_level(blob, src, level))
    {
        return Ok(false);
    }
    let (v, img) = browse(
        d,
        collab,
        json!({"op": "tile", "doc": doc, "blob": blob, "src": src, "level": level}),
    )?;
    let f = |k: &str| v.get(k).and_then(|x| x.as_f64()).unwrap_or(0.0);
    let level = v.get("level").and_then(|x| x.as_u64()).unwrap_or(0) as u8;
    d.tiles
        .import_level(blob, src, level, &img, (f("w"), f("h")))?;
    Ok(true)
}

/// Copy documents from a collaborator's shared canvas onto a canvas of this desk (an undo
/// step like any import). Returns the new document ids.
pub fn remote_take(
    d: &Desk,
    collab: Id,
    docs: &[Id],
    folder: Option<Id>,
    at: Option<(f64, f64)>,
) -> Result<Vec<Id>> {
    let mut out = vec![];
    for (i, doc) in docs.iter().enumerate() {
        let (_, payload) = browse(d, collab, json!({"op": "fetch", "doc": doc}))?;
        let (_, bytes) = split_payload(&payload)?;
        let tmp = d.temp_path("fdesk");
        crate::desk::write_atomic(&tmp, bytes)?;
        let ids = d.restore_package_with(&tmp, folder, false);
        let _ = std::fs::remove_file(&tmp);
        let ids = ids?;
        if let Some((x, y)) = at {
            let moves: Vec<(Id, f64, f64)> = ids
                .iter()
                .map(|id| (*id, x + i as f64 * 24.0, y + i as f64 * 24.0))
                .collect();
            d.db.lock().untracked(|db| db.set_positions(&moves))?;
        }
        out.extend(ids);
    }
    Ok(out)
}

// ---------------------------------------------------------------------------- service

pub struct ShareService {
    desk: Weak<Desk>,
    stop: AtomicBool,
    port: AtomicU16,
    discovery_port: u16,
    /// device → (peer, last beacon)
    nearby: Mutex<HashMap<String, (NearbyPeer, Instant)>>,
    kick: (Mutex<bool>, Condvar),
    threads: Mutex<Vec<std::thread::JoinHandle<()>>>,
}

impl ShareService {
    fn kick(&self) {
        *self.kick.0.lock() = true;
        self.kick.1.notify_all();
    }
}

fn service(d: &Desk) -> Result<Arc<ShareService>> {
    d.share
        .lock()
        .clone()
        .ok_or_else(|| FdError::Invalid("sharing is not running".into()))
}

/// Start listening for collaborators. Idempotent; returns the TCP port.
pub fn start(d: &Arc<Desk>, opts: &StartOptions) -> Result<u16> {
    if let Some(s) = d.share.lock().as_ref() {
        return Ok(s.port.load(Ordering::Relaxed));
    }
    secret(d)?;
    let want = if opts.port == 0 {
        SERVICE_PORT
    } else {
        opts.port
    };
    let listener =
        TcpListener::bind(("0.0.0.0", want)).or_else(|_| TcpListener::bind(("0.0.0.0", 0)))?;
    let port = listener.local_addr()?.port();
    let svc = Arc::new(ShareService {
        desk: Arc::downgrade(d),
        stop: AtomicBool::new(false),
        port: AtomicU16::new(port),
        discovery_port: if opts.discovery_port == 0 {
            DISCOVERY_PORT
        } else {
            opts.discovery_port
        },
        nearby: Mutex::new(HashMap::new()),
        kick: (Mutex::new(false), Condvar::new()),
        threads: Mutex::new(vec![]),
    });
    let mut threads = vec![];
    {
        let svc = svc.clone();
        threads.push(
            std::thread::Builder::new()
                .name("fd-share-listen".into())
                .spawn(move || listen(svc, listener))?,
        );
    }
    {
        let svc = svc.clone();
        threads.push(
            std::thread::Builder::new()
                .name("fd-share-outbox".into())
                .spawn(move || outbox(svc))?,
        );
    }
    if opts.discovery {
        if let Ok(sock) = UdpSocket::bind(("0.0.0.0", svc.discovery_port)) {
            let svc2 = svc.clone();
            threads.push(
                std::thread::Builder::new()
                    .name("fd-share-discovery".into())
                    .spawn(move || discovery(svc2, sock))?,
            );
        } else {
            log::warn!("share: discovery port {} busy", svc.discovery_port);
        }
    }
    *svc.threads.lock() = threads;
    *d.share.lock() = Some(svc);
    Ok(port)
}

pub fn stop(d: &Desk) {
    let Some(svc) = d.share.lock().take() else {
        return;
    };
    svc.stop.store(true, Ordering::Relaxed);
    svc.kick();
    // Unblock accept().
    let _ = TcpStream::connect_timeout(
        &SocketAddr::new(
            IpAddr::V4(Ipv4Addr::LOCALHOST),
            svc.port.load(Ordering::Relaxed),
        ),
        Duration::from_millis(300),
    );
    for t in svc.threads.lock().drain(..) {
        let _ = t.join();
    }
}

fn listen(svc: Arc<ShareService>, listener: TcpListener) {
    for conn in listener.incoming() {
        if svc.stop.load(Ordering::Relaxed) {
            break;
        }
        let Ok(mut s) = conn else { continue };
        let Some(d) = svc.desk.upgrade() else { break };
        std::thread::spawn(move || {
            let _ = s.set_read_timeout(Some(Duration::from_secs(120)));
            let ip = s
                .peer_addr()
                .map(|a| a.ip())
                .unwrap_or(IpAddr::V4(Ipv4Addr::LOCALHOST));
            let fail = |e: FdError| (json!({"ok": false, "error": e.to_string()}), vec![]);
            let (resp, rbody) = match read_frame(&mut s) {
                Ok((h, body)) if h.get("kind").and_then(|v| v.as_str()) == Some("browse") => {
                    handle_browse(&d, ip, &h, &body).unwrap_or_else(fail)
                }
                Ok((h, body)) => (
                    handle(&d, ip, &h, &body).unwrap_or_else(|e| fail(e).0),
                    vec![],
                ),
                Err(e) => fail(e),
            };
            let _ = write_frame(&mut s, &resp, &rbody);
        });
    }
}

/// Deliver queued transfers; retried with back-off, immediately when the peer shows up.
fn outbox(svc: Arc<ShareService>) {
    while !svc.stop.load(Ordering::Relaxed) {
        {
            let mut k = svc.kick.0.lock();
            if !*k {
                svc.kick.1.wait_for(&mut k, Duration::from_secs(5));
            }
            *k = false;
        }
        if svc.stop.load(Ordering::Relaxed) {
            break;
        }
        let Some(d) = svc.desk.upgrade() else { break };
        let now = now_millis();
        let due: Vec<(Id, String, Id, i64, i64, i64)> = {
            let db = d.db.lock();
            let Ok(mut st) = db.conn().prepare(
                "SELECT s.id, s.transfer, s.collab_id, s.attempts, s.updated, c.last_seen FROM share_items s
                 JOIN collaborators c ON c.id=s.collab_id
                 WHERE s.direction='out' AND s.status='queued' AND c.status='active' ORDER BY s.id",
            ) else { continue };
            st.query_map([], |r| {
                Ok((
                    r.get(0)?,
                    r.get(1)?,
                    r.get(2)?,
                    r.get(3)?,
                    r.get(4)?,
                    r.get(5)?,
                ))
            })
            .map(|it| it.flatten().collect())
            .unwrap_or_default()
        };
        deliver_chats(&d, &svc, now);
        for (id, transfer, cid, attempts, updated, last_seen) in due {
            // 2 s, 4 s … capped at 60 s — unless the collaborator was just seen online.
            let wait = (2000i64 << attempts.min(5)).min(60_000);
            let seen_recently = last_seen > updated;
            if attempts > 0 && now - updated < wait && !seen_recently {
                continue;
            }
            let r = deliver(&d, &svc, &transfer, cid);
            let db = d.db.lock();
            match &r {
                Ok(()) => {
                    let _ = db.conn().execute(
                        "UPDATE share_items SET status='delivered', error=NULL, updated=? WHERE id=?",
                        params![now_millis(), id],
                    );
                    let _ = std::fs::remove_file(outbox_path(&d, &transfer));
                }
                Err(e) => {
                    let _ = db.conn().execute(
                        "UPDATE share_items SET attempts=attempts+1, error=?, updated=? WHERE id=?",
                        params![e.to_string(), now_millis(), id],
                    );
                }
            }
            drop(db);
            if let Ok(it) = item(&d, id) {
                if r.is_ok() || attempts == 0 {
                    d.events.emit(Event::Share {
                        what: if r.is_ok() { "delivered" } else { "failed" }.into(),
                        id,
                        name: it.name,
                        from: it.peer_name,
                    });
                }
            }
        }
    }
}

fn deliver(d: &Desk, svc: &ShareService, transfer: &str, cid: Id) -> Result<()> {
    let (dev, public, addrs, _) = peer(d, cid)?;
    let payload = std::fs::read(outbox_path(d, transfer))
        .map_err(|_| FdError::NotFound("the outgoing copy is missing".into()))?;
    let key = pair_key(&secret(d)?, &public)?;
    let sealed = seal(&key, transfer.as_bytes(), &payload)?;
    let me = device(d)?;
    request(
        &addrs,
        &json!({"kind": "doc", "from": me, "to": dev, "transfer": transfer, "port": svc.port.load(Ordering::Relaxed)}),
        &sealed,
    )?;
    Ok(())
}

// ---------------------------------------------------------------------------- chat

/// One line of a conversation: a text message, or a document sent / received.
#[derive(Debug, Clone, Serialize)]
pub struct ChatEntry {
    /// chat_messages.id for text, share_items.id for a document
    pub id: Id,
    /// text | doc
    pub kind: String,
    /// out | in
    pub direction: String,
    pub collaborator_id: Id,
    /// the message, or the document's name
    pub body: String,
    /// text out: queued · delivered   text in: received   doc: as in [`ShareItem`]
    pub status: String,
    pub error: Option<String>,
    pub doc_id: Option<Id>,
    pub pages: i64,
    pub unread: bool,
    pub created: i64,
}

const MAX_CHAT: usize = 8000;

/// Queue a message for a collaborator; the outbox delivers it right away when they are reachable.
pub fn chat_send(d: &Desk, collab: Id, text: &str) -> Result<ChatEntry> {
    let text = text.trim_end();
    if text.trim().is_empty() {
        return invalid("empty message");
    }
    if text.len() > MAX_CHAT {
        return invalid("message too long");
    }
    peer(d, collab)?; // active collaborators only
    let msg = hex::encode(random::<16>());
    let now = now_millis();
    let id = {
        let db = d.db.lock();
        db.conn().execute(
            "INSERT INTO chat_messages(msg, direction, collab_id, body, status, created, updated) VALUES(?,?,?,?,?,?,?)",
            params![msg, "out", collab, text, "queued", now, now],
        )?;
        db.conn().last_insert_rowid()
    };
    if let Some(svc) = d.share.lock().clone() {
        svc.kick();
    }
    chat_entry(d, id)
}

fn chat_entry(d: &Desk, id: Id) -> Result<ChatEntry> {
    Ok(d.db.lock().conn().query_row(
        "SELECT id, direction, collab_id, body, status, error, unread, created FROM chat_messages WHERE id=?",
        [id],
        row_chat,
    )?)
}

fn row_chat(r: &rusqlite::Row) -> rusqlite::Result<ChatEntry> {
    Ok(ChatEntry {
        id: r.get(0)?,
        kind: "text".into(),
        direction: r.get(1)?,
        collaborator_id: r.get(2)?,
        body: r.get(3)?,
        status: r.get(4)?,
        error: r.get(5)?,
        doc_id: None,
        pages: 0,
        unread: r.get::<_, i64>(6)? != 0,
        created: r.get(7)?,
    })
}

/// The conversation with a collaborator, oldest first: messages and documents sent either way.
pub fn chat_history(d: &Desk, collab: Id, limit: usize) -> Result<Vec<ChatEntry>> {
    let limit = limit.clamp(1, 2000) as i64;
    let db = d.db.lock();
    let mut out: Vec<ChatEntry> = db
        .conn()
        .prepare(
            "SELECT id, direction, collab_id, body, status, error, unread, created FROM chat_messages
             WHERE collab_id=? ORDER BY created DESC, id DESC LIMIT ?",
        )?
        .query_map(params![collab, limit], row_chat)?
        .collect::<rusqlite::Result<_>>()?;
    let docs: Vec<ChatEntry> = db
        .conn()
        .prepare(
            "SELECT id, direction, collab_id, name, status, error, doc_id, pages, created FROM share_items
             WHERE collab_id=? ORDER BY created DESC, id DESC LIMIT ?",
        )?
        .query_map(params![collab, limit], |r| {
            Ok(ChatEntry {
                id: r.get(0)?,
                kind: "doc".into(),
                direction: r.get(1)?,
                collaborator_id: r.get(2)?,
                body: r.get(3)?,
                status: r.get(4)?,
                error: r.get(5)?,
                doc_id: r.get(6)?,
                pages: r.get(7)?,
                unread: false,
                created: r.get(8)?,
            })
        })?
        .collect::<rusqlite::Result<_>>()?;
    out.extend(docs);
    out.sort_by_key(|e| (e.created, e.kind == "text", e.id));
    let skip = out.len().saturating_sub(limit as usize);
    Ok(out.split_off(skip))
}

/// Mark a conversation as read.
pub fn chat_read(d: &Desk, collab: Id) -> Result<()> {
    d.db.lock().conn().execute(
        "UPDATE chat_messages SET unread=0 WHERE collab_id=? AND unread=1",
        [collab],
    )?;
    Ok(())
}

/// Unread messages per collaborator: [{collaborator_id, count}].
pub fn chat_unread(d: &Desk) -> Result<Vec<Value>> {
    let db = d.db.lock();
    let rows = db
        .conn()
        .prepare("SELECT collab_id, COUNT(*) FROM chat_messages WHERE unread=1 GROUP BY collab_id")?
        .query_map([], |r| {
            Ok(json!({"collaborator_id": r.get::<_, Id>(0)?, "count": r.get::<_, i64>(1)?}))
        })?
        .collect::<rusqlite::Result<_>>()?;
    Ok(rows)
}

fn receive_chat(d: &Desk, from: &str, msg: &str, sealed: &[u8]) -> Result<()> {
    if msg.is_empty() || msg.len() > 64 {
        return invalid("bad message id");
    }
    let row: Option<(Id, Option<String>, String, String)> =
        d.db.lock()
            .conn()
            .query_row(
                "SELECT id, public, status, name FROM collaborators WHERE device=?",
                [from],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
    let Some((cid, Some(public), status, peer_name)) = row else {
        return invalid("not a collaborator of this desk");
    };
    if status != "active" {
        return invalid("not a collaborator of this desk");
    }
    let key = pair_key(&secret(d)?, &public)?;
    let text = String::from_utf8(open(&key, format!("chat:{msg}").as_bytes(), sealed)?)
        .map_err(|_| FdError::Invalid("bad message".into()))?;
    let now = now_millis();
    let fresh = d.db.lock().conn().execute(
        "INSERT OR IGNORE INTO chat_messages(msg, direction, collab_id, body, status, unread, created, updated) VALUES(?,?,?,?,?,1,?,?)",
        params![msg, "in", cid, text, "received", now, now],
    )? > 0;
    if fresh {
        let preview: String = text.chars().take(120).collect();
        d.events.emit(Event::Share {
            what: "chat".into(),
            id: cid,
            name: preview,
            from: peer_name,
        });
    }
    Ok(())
}

fn deliver_chats(d: &Desk, svc: &ShareService, now: i64) {
    let due: Vec<(Id, String, Id, String, i64, i64, i64)> = {
        let db = d.db.lock();
        let Ok(mut st) = db.conn().prepare(
            "SELECT m.id, m.msg, m.collab_id, m.body, m.attempts, m.updated, c.last_seen FROM chat_messages m
             JOIN collaborators c ON c.id=m.collab_id
             WHERE m.direction='out' AND m.status='queued' AND c.status='active' ORDER BY m.id",
        ) else {
            return;
        };
        st.query_map([], |r| {
            Ok((
                r.get(0)?,
                r.get(1)?,
                r.get(2)?,
                r.get(3)?,
                r.get(4)?,
                r.get(5)?,
                r.get(6)?,
            ))
        })
        .map(|it| it.flatten().collect())
        .unwrap_or_default()
    };
    let mut unreachable: Vec<Id> = vec![];
    for (id, msg, cid, body, attempts, updated, last_seen) in due {
        let wait = (2000i64 << attempts.min(5)).min(60_000);
        if unreachable.contains(&cid)
            || (attempts > 0 && now - updated < wait && last_seen <= updated)
        {
            continue;
        }
        let r = (|| -> Result<()> {
            let (dev, public, addrs, _) = peer(d, cid)?;
            let key = pair_key(&secret(d)?, &public)?;
            let sealed = seal(&key, format!("chat:{msg}").as_bytes(), body.as_bytes())?;
            request(
                &addrs,
                &json!({"kind": "chat", "from": device(d)?, "to": dev, "msg": msg, "port": svc.port.load(Ordering::Relaxed)}),
                &sealed,
            )?;
            Ok(())
        })();
        let db = d.db.lock();
        let _ = match &r {
            Ok(()) => db.conn().execute(
                "UPDATE chat_messages SET status='delivered', error=NULL, updated=? WHERE id=?",
                params![now_millis(), id],
            ),
            Err(e) => db.conn().execute(
                "UPDATE chat_messages SET attempts=attempts+1, error=?, updated=? WHERE id=?",
                params![e.to_string(), now_millis(), id],
            ),
        };
        drop(db);
        if r.is_err() {
            // keep the order: later messages to the same person wait for this one
            unreachable.push(cid);
        }
        if r.is_ok() || attempts == 0 {
            d.events.emit(Event::Share {
                what: if r.is_ok() {
                    "chat_delivered"
                } else {
                    "chat_failed"
                }
                .into(),
                id: cid,
                name: String::new(),
                from: String::new(),
            });
        }
    }
}

fn discovery(svc: Arc<ShareService>, sock: UdpSocket) {
    let _ = sock.set_broadcast(true);
    let _ = sock.set_read_timeout(Some(Duration::from_millis(500)));
    let mut last_beacon = Instant::now() - Duration::from_secs(10);
    let mut buf = [0u8; 2048];
    while !svc.stop.load(Ordering::Relaxed) {
        let Some(d) = svc.desk.upgrade() else { break };
        if last_beacon.elapsed() >= Duration::from_secs(3) {
            last_beacon = Instant::now();
            if let Ok(me) = identity(&d) {
                let b = json!({"app": "fastdesk", "v": 1, "device": me.device, "name": me.name, "email": me.email, "port": me.port});
                let bytes = b.to_string().into_bytes();
                let _ = sock.send_to(&bytes, (Ipv4Addr::BROADCAST, svc.discovery_port));
            }
        }
        let Ok((n, from)) = sock.recv_from(&mut buf) else {
            continue;
        };
        let Ok(v) = serde_json::from_slice::<Value>(&buf[..n]) else {
            continue;
        };
        if v.get("app").and_then(|x| x.as_str()) != Some("fastdesk") {
            continue;
        }
        let s = |k: &str| v.get(k).and_then(|x| x.as_str()).unwrap_or("").to_string();
        let dev = s("device");
        let port = v.get("port").and_then(|x| x.as_u64()).unwrap_or(0) as u16;
        if dev.is_empty() || port == 0 || device(&d).map(|me| me == dev).unwrap_or(true) {
            continue;
        }
        let addr = format!("{}:{port}", from.ip());
        let peer = NearbyPeer {
            device: dev.clone(),
            name: s("name"),
            email: s("email"),
            addr: addr.clone(),
            collaborator_id: None,
            status: None,
        };
        let fresh = svc
            .nearby
            .lock()
            .insert(dev.clone(), (peer, Instant::now()))
            .map(|(_, t)| t.elapsed() > Duration::from_millis(ONLINE_MS as u64))
            .unwrap_or(true);
        if let Ok(Some(_)) = note_seen(&d, &dev, &[addr]) {
            if fresh {
                svc.kick();
            }
        }
        if fresh {
            d.events.emit(Event::Changed {
                what: "nearby".into(),
            });
        }
    }
}
