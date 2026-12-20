//! `.fdesk` work package: a plain ZIP containing
//!
//! * `manifest.json`    – documents, binders, pages (rotation/crop), tags, numbering, blobs
//! * `annotations.json` – overlay annotations keyed by page ref
//! * `originals/<sha256>.<ext>` – untouched source files (rename to .zip → extract the PDFs)

use crate::blob_store::{is_valid_hash, sha256_hex, BlobStore};
use crate::error::{FdError, Result};
use crate::model::*;
use crate::recipe_db::{RecipeDb, RestoreDoc, RestorePage};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap};
use std::io::{Read, Write};
use std::path::Path;

pub const FORMAT: &str = "fastdesk-package";
pub const VERSION: u32 = 1;

#[derive(Debug, Serialize, Deserialize)]
pub struct Manifest {
    pub format: String,
    pub version: u32,
    pub created: i64,
    pub generator: String,
    pub documents: Vec<ManifestDoc>,
    pub blobs: Vec<ManifestBlob>,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct ManifestDoc {
    pub name: String,
    pub kind: DocKind,
    pub x: f64,
    pub y: f64,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub numbering: Option<PageNumbering>,
    #[serde(default)]
    pub pages: Vec<ManifestPage>,
    #[serde(default)]
    pub children: Vec<ManifestDoc>,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct ManifestPage {
    #[serde(rename = "ref")]
    pub page_ref: String,
    pub blob: String,
    pub src_index: u32,
    pub width: f64,
    pub height: f64,
    pub rotation: i32,
    #[serde(default)]
    pub crop: Option<Rect>,
    #[serde(default)]
    pub text: Option<String>,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct ManifestBlob {
    pub sha256: String,
    pub file: String,
    pub kind: SourceKind,
    pub name: String,
    pub size: u64,
    /// Source display size of every page of the blob.
    pub pages: Vec<(f64, f64)>,
}

fn ext_for(kind: SourceKind, name: &str, bytes: &[u8]) -> String {
    if kind == SourceKind::Pdf {
        return "pdf".into();
    }
    if let Some(e) = Path::new(name).extension().and_then(|e| e.to_str()) {
        return e.to_ascii_lowercase();
    }
    image::guess_format(bytes)
        .ok()
        .and_then(|f| f.extensions_str().first().map(|s| s.to_string()))
        .unwrap_or_else(|| "bin".into())
}

/// Write the given desk items to a `.fdesk` package.
pub fn save(db: &RecipeDb, blobs: &BlobStore, doc_ids: &[Id], path: &Path) -> Result<Manifest> {
    let mut used: BTreeMap<String, ()> = BTreeMap::new();
    let mut annotations: BTreeMap<String, Vec<AnnotationKind>> = BTreeMap::new();
    let mut counter = 0usize;

    fn build(
        db: &RecipeDb,
        d: &Document,
        used: &mut BTreeMap<String, ()>,
        annotations: &mut BTreeMap<String, Vec<AnnotationKind>>,
        counter: &mut usize,
    ) -> Result<ManifestDoc> {
        let mut md = ManifestDoc {
            name: d.name.clone(),
            kind: d.kind,
            x: d.x,
            y: d.y,
            tags: d.tags.clone(),
            numbering: d.page_numbering.clone(),
            pages: vec![],
            children: vec![],
        };
        if d.kind == DocKind::Binder {
            for c in db.binder_children(d.id)? {
                md.children.push(build(db, &c, used, annotations, counter)?);
            }
            return Ok(md);
        }
        for p in db.pages(d.id)? {
            *counter += 1;
            let r = format!("p{counter}");
            used.insert(p.blob.clone(), ());
            for a in db.annotations(p.id)? {
                if let AnnotationKind::Stamp {
                    image_blob: Some(b),
                    ..
                } = &a.kind
                {
                    used.insert(b.clone(), ());
                }
                annotations.entry(r.clone()).or_default().push(a.kind);
            }
            md.pages.push(ManifestPage {
                page_ref: r,
                blob: p.blob.clone(),
                src_index: p.src_index,
                width: p.width,
                height: p.height,
                rotation: p.rotation,
                crop: p.crop,
                text: db.page_text(p.id)?.map(|(_, t)| t),
            });
        }
        Ok(md)
    }

    let mut docs = vec![];
    for id in doc_ids {
        let d = db.document(*id)?;
        docs.push(build(db, &d, &mut used, &mut annotations, &mut counter)?);
    }

    let file = std::fs::File::create(path)?;
    let mut zip = zip::ZipWriter::new(file);
    let deflate = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated);
    // Originals are usually already compressed (PDF/JPEG) → store.
    let stored = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Stored)
        .large_file(true);

    let mut mblobs = vec![];
    for sha in used.keys() {
        let bytes = blobs.read(sha)?;
        let (kind, name, size) = db.blob_info(sha)?;
        let file = format!("originals/{sha}.{}", ext_for(kind, &name, &bytes));
        zip.start_file(file.as_str(), stored)?;
        zip.write_all(&bytes)?;
        mblobs.push(ManifestBlob {
            sha256: sha.clone(),
            file,
            kind,
            name,
            size,
            pages: db.blob_pages(sha)?,
        });
    }
    let manifest = Manifest {
        format: FORMAT.into(),
        version: VERSION,
        created: now_millis(),
        generator: format!("FastDesk {}", env!("CARGO_PKG_VERSION")),
        documents: docs,
        blobs: mblobs,
    };
    zip.start_file("manifest.json", deflate)?;
    zip.write_all(&serde_json::to_vec_pretty(&manifest)?)?;
    zip.start_file("annotations.json", deflate)?;
    zip.write_all(&serde_json::to_vec_pretty(&annotations)?)?;
    zip.finish()?;
    Ok(manifest)
}

/// Restore a package into `folder`. Returns the new desk item ids.
pub fn restore(db: &mut RecipeDb, blobs: &BlobStore, path: &Path, folder: Id) -> Result<Vec<Id>> {
    let file = std::fs::File::open(path)?;
    let mut zip = zip::ZipArchive::new(file)?;
    let read_entry = |zip: &mut zip::ZipArchive<std::fs::File>, name: &str| -> Result<Vec<u8>> {
        let mut e = zip
            .by_name(name)
            .map_err(|_| FdError::Invalid(format!("package missing {name}")))?;
        let mut v = Vec::with_capacity(e.size() as usize);
        e.read_to_end(&mut v)?;
        Ok(v)
    };
    let manifest: Manifest = serde_json::from_slice(&read_entry(&mut zip, "manifest.json")?)?;
    if manifest.format != FORMAT || manifest.version > VERSION {
        return Err(FdError::Unsupported(format!(
            "package format {} v{}",
            manifest.format, manifest.version
        )));
    }
    let annotations: HashMap<String, Vec<AnnotationKind>> =
        match read_entry(&mut zip, "annotations.json") {
            Ok(b) => serde_json::from_slice(&b)?,
            Err(_) => HashMap::new(),
        };
    for b in &manifest.blobs {
        if !is_valid_hash(&b.sha256) {
            return Err(FdError::Invalid(format!("bad blob hash {}", b.sha256)));
        }
        let bytes = read_entry(&mut zip, &b.file)?;
        if sha256_hex(&bytes) != b.sha256 {
            return Err(FdError::Invalid(format!(
                "checksum mismatch for {}",
                b.file
            )));
        }
        let put = blobs.put_bytes(&bytes)?;
        db.register_blob(&put.sha256, put.size, b.kind, &b.name, b.pages.len() as u32)?;
        db.register_blob_pages(&put.sha256, &b.pages)?;
    }

    let mut texts: Vec<Option<String>> = vec![];
    fn conv(
        m: &ManifestDoc,
        ann: &HashMap<String, Vec<AnnotationKind>>,
        texts: &mut Vec<Option<String>>,
        top: bool,
    ) -> RestoreDoc {
        let mut children = vec![];
        for c in &m.children {
            children.push(conv(c, ann, texts, false));
        }
        let pages = m
            .pages
            .iter()
            .map(|p| {
                texts.push(p.text.clone());
                RestorePage {
                    blob: p.blob.clone(),
                    src_index: p.src_index,
                    width: p.width,
                    height: p.height,
                    rotation: p.rotation,
                    crop: p.crop,
                    annotations: ann.get(&p.page_ref).cloned().unwrap_or_default(),
                }
            })
            .collect();
        RestoreDoc {
            name: m.name.clone(),
            pos: if top { None } else { Some((m.x, m.y)) },
            tags: m.tags.clone(),
            numbering: m.numbering.clone(),
            pages,
            children,
        }
    }
    let docs: Vec<RestoreDoc> = manifest
        .documents
        .iter()
        .map(|d| conv(d, &annotations, &mut texts, true))
        .collect();
    let (ids, page_ids) = db.restore_documents(folder, &docs)?;
    for (pid, text) in page_ids.iter().zip(texts) {
        if let Some(t) = text {
            db.set_page_text(*pid, "package", None, &t)?;
        }
    }
    Ok(ids)
}
