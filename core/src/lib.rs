//! FastDesk core engine.
//!
//! * `blob_store`  – immutable SHA-256 content-addressed originals
//! * `recipe_db`   – SQLite WAL/FTS5 recipe database with trigger-based undo/redo
//! * `pdf_engine`  – PDFium wrapper: probe, render, flatten/export
//! * `tile_cache`  – L1 memory LRU + L2 disk mip-map tile pyramid with background workers
//! * `ocr_engine`  – local OCR interface (Tesseract CLI) + FTS indexing
//! * `package`     – `.fdesk` ZIP package save/restore
//! * `ingest`      – inbox spool / watched-folder importer
//! * `share`     – collaborators: LAN discovery, invite codes, encrypted document transfer
//! * `desk`        – orchestrator tying everything together
//! * `ffi`         – C ABI for the Windows UI (P/Invoke)

pub mod blob_store;
pub mod desk;
pub mod error;
pub mod events;
pub mod ffi;
pub mod ingest;
pub mod model;
pub mod ocr_engine;
pub mod package;
pub mod pdf_engine;
pub mod recipe_db;
pub mod share;
pub mod tile_cache;

pub use desk::{Desk, DeskOptions, ImportOptions};
pub use error::{FdError, Result};
