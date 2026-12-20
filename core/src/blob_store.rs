//! Immutable, content-addressed original store. Files are named by SHA-256 and are
//! never modified after being written; identical inputs are deduplicated.

use crate::error::Result;
use sha2::{Digest, Sha256};
use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone)]
pub struct BlobStore {
    root: PathBuf,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PutResult {
    pub sha256: String,
    pub size: u64,
    /// false when an identical blob already existed (0 bytes written).
    pub created: bool,
}

pub fn sha256_hex(bytes: &[u8]) -> String {
    hex::encode(Sha256::digest(bytes))
}

pub fn is_valid_hash(h: &str) -> bool {
    h.len() == 64
        && h.bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
}

impl BlobStore {
    pub fn open(root: impl Into<PathBuf>) -> Result<Self> {
        let root = root.into();
        fs::create_dir_all(&root)?;
        Ok(Self { root })
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    /// `ab/cdef…` fan-out keeps directories small.
    pub fn path_of(&self, sha: &str) -> PathBuf {
        self.root.join(&sha[..2]).join(sha)
    }

    pub fn contains(&self, sha: &str) -> bool {
        is_valid_hash(sha) && self.path_of(sha).is_file()
    }

    pub fn put_bytes(&self, bytes: &[u8]) -> Result<PutResult> {
        let sha = sha256_hex(bytes);
        let path = self.path_of(&sha);
        if path.is_file() {
            return Ok(PutResult {
                sha256: sha,
                size: bytes.len() as u64,
                created: false,
            });
        }
        fs::create_dir_all(path.parent().unwrap())?;
        // Write to a temp name then rename so readers never observe partial blobs.
        let tmp = path.with_extension(format!("tmp{}", std::process::id()));
        {
            let mut f = fs::File::create(&tmp)?;
            f.write_all(bytes)?;
        }
        if let Err(e) = fs::rename(&tmp, &path) {
            let _ = fs::remove_file(&tmp);
            if !path.is_file() {
                return Err(e.into());
            }
        }
        // Flushing a large original to disk (plus on-access antivirus scans on Windows) can
        // take hundreds of ms; do it off the import path so the desk card appears at once.
        // The rename above already guarantees readers never see a partial blob.
        let durable = path.clone();
        std::thread::spawn(move || {
            if let Ok(f) = fs::OpenOptions::new().write(true).open(&durable) {
                let _ = f.sync_all();
            }
            set_readonly(&durable);
        });
        Ok(PutResult {
            sha256: sha,
            size: bytes.len() as u64,
            created: true,
        })
    }

    pub fn put_file(&self, src: &Path) -> Result<PutResult> {
        let mut bytes = Vec::new();
        fs::File::open(src)?.read_to_end(&mut bytes)?;
        self.put_bytes(&bytes)
    }

    pub fn read(&self, sha: &str) -> Result<Vec<u8>> {
        if !is_valid_hash(sha) {
            return Err(crate::error::FdError::Invalid(format!(
                "bad blob hash {sha}"
            )));
        }
        fs::read(self.path_of(sha)).map_err(|e| {
            if e.kind() == std::io::ErrorKind::NotFound {
                crate::error::FdError::NotFound(format!("blob {sha}"))
            } else {
                e.into()
            }
        })
    }

    /// Re-hash a blob and confirm it matches its name.
    pub fn verify(&self, sha: &str) -> Result<bool> {
        Ok(sha256_hex(&self.read(sha)?) == sha)
    }

    /// Remove blobs not in `referenced` (garbage collection after permanent deletes).
    pub fn gc(&self, referenced: &std::collections::HashSet<String>) -> Result<usize> {
        let mut removed = 0;
        for fan in fs::read_dir(&self.root)? {
            let fan = fan?;
            if !fan.file_type()?.is_dir() {
                continue;
            }
            for e in fs::read_dir(fan.path())? {
                let e = e?;
                let name = e.file_name().to_string_lossy().to_string();
                if is_valid_hash(&name) && !referenced.contains(&name) {
                    let p = e.path();
                    clear_readonly(&p);
                    fs::remove_file(p)?;
                    removed += 1;
                }
            }
        }
        Ok(removed)
    }
}

fn set_readonly(p: &Path) {
    if let Ok(meta) = fs::metadata(p) {
        let mut perm = meta.permissions();
        perm.set_readonly(true);
        let _ = fs::set_permissions(p, perm);
    }
}

#[allow(clippy::permissions_set_readonly_false)]
fn clear_readonly(p: &Path) {
    if let Ok(meta) = fs::metadata(p) {
        let mut perm = meta.permissions();
        perm.set_readonly(false);
        let _ = fs::set_permissions(p, perm);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dedupe_and_read_back() {
        let dir = tempfile::tempdir().unwrap();
        let store = BlobStore::open(dir.path()).unwrap();
        let a = store.put_bytes(b"hello world").unwrap();
        assert!(a.created);
        assert_eq!(
            a.sha256,
            "b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9"
        );
        let b = store.put_bytes(b"hello world").unwrap();
        assert!(!b.created, "second put must be deduplicated");
        assert_eq!(store.read(&a.sha256).unwrap(), b"hello world");
        assert!(store.verify(&a.sha256).unwrap());
        assert!(store.contains(&a.sha256));
        assert!(store.read("zz").is_err());
    }

    #[test]
    fn gc_removes_unreferenced() {
        let dir = tempfile::tempdir().unwrap();
        let store = BlobStore::open(dir.path()).unwrap();
        let a = store.put_bytes(b"a").unwrap();
        let b = store.put_bytes(b"b").unwrap();
        let keep: std::collections::HashSet<String> = [a.sha256.clone()].into_iter().collect();
        assert_eq!(store.gc(&keep).unwrap(), 1);
        assert!(store.contains(&a.sha256));
        assert!(!store.contains(&b.sha256));
    }
}
