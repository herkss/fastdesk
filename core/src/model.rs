//! Shared data model. All coordinates are PDF points (1/72 inch) in the page's
//! *source display space*: origin top-left, y down, before the user's rotation/crop
//! is applied (but after the source PDF's own /Rotate, i.e. what PDFium renders).

use serde::{Deserialize, Serialize};

pub type Id = i64;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FolderKind {
    Workspace,
    User,
    Inbox,
    Link,
    Tags,
    Trash,
    /// 받은 문서 — documents collaborators sent to this desk.
    Received,
    /// 보낸 문서 — a copy of every document sent to a collaborator.
    Sent,
}

impl FolderKind {
    pub fn as_str(self) -> &'static str {
        match self {
            FolderKind::Workspace => "workspace",
            FolderKind::User => "user",
            FolderKind::Inbox => "inbox",
            FolderKind::Link => "link",
            FolderKind::Tags => "tags",
            FolderKind::Trash => "trash",
            FolderKind::Received => "received",
            FolderKind::Sent => "sent",
        }
    }
    pub fn parse(s: &str) -> Option<Self> {
        Some(match s {
            "workspace" => FolderKind::Workspace,
            "user" => FolderKind::User,
            "inbox" => FolderKind::Inbox,
            "link" => FolderKind::Link,
            "tags" => FolderKind::Tags,
            "trash" => FolderKind::Trash,
            "received" => FolderKind::Received,
            "sent" => FolderKind::Sent,
            _ => return None,
        })
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Folder {
    pub id: Id,
    pub parent_id: Option<Id>,
    pub name: String,
    pub kind: FolderKind,
    pub link_path: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SourceKind {
    Pdf,
    Image,
}

impl SourceKind {
    pub fn as_str(self) -> &'static str {
        match self {
            SourceKind::Pdf => "pdf",
            SourceKind::Image => "image",
        }
    }
}

/// A page to be inserted: a reference into an immutable blob.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct NewPage {
    pub blob: String,
    pub src_index: u32,
    pub width: f64,
    pub height: f64,
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Rect {
    pub x: f64,
    pub y: f64,
    pub w: f64,
    pub h: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Page {
    pub id: Id,
    pub doc_id: Id,
    pub ord: i64,
    pub blob: String,
    pub src_index: u32,
    /// Source display size (points), before user rotation/crop.
    pub width: f64,
    pub height: f64,
    /// User rotation, clockwise degrees: 0, 90, 180, 270.
    pub rotation: i32,
    pub crop: Option<Rect>,
}

impl Page {
    /// Size as shown to the user (after crop and rotation).
    pub fn display_size(&self) -> (f64, f64) {
        let (w, h) = match &self.crop {
            Some(c) => (c.w, c.h),
            None => (self.width, self.height),
        };
        if self.rotation % 180 == 0 {
            (w, h)
        } else {
            (h, w)
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DocKind {
    Doc,
    Binder,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Document {
    pub id: Id,
    pub folder_id: Option<Id>,
    pub kind: DocKind,
    pub name: String,
    pub x: f64,
    pub y: f64,
    pub z: i64,
    pub created: i64,
    pub modified: i64,
    pub page_count: i64,
    /// First page (for the desk card thumbnail).
    pub cover: Option<Page>,
    pub tags: Vec<String>,
    pub page_numbering: Option<PageNumbering>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum NumberPosition {
    TopLeft,
    TopCenter,
    TopRight,
    BottomLeft,
    BottomCenter,
    BottomRight,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PageNumbering {
    pub position: NumberPosition,
    /// Number printed on the first numbered page.
    #[serde(default = "one")]
    pub start: i64,
    /// `{n}` = page number, `{total}` = total pages. e.g. "- {n} -", "{n} / {total}".
    #[serde(default = "default_fmt")]
    pub format: String,
    #[serde(default = "default_num_size")]
    pub font_size: f64,
    #[serde(default = "default_margin")]
    pub margin: f64,
    /// Skip this many leading pages (e.g. cover page).
    #[serde(default)]
    pub skip_first: i64,
    #[serde(default = "black")]
    pub color: String,
}

fn one() -> i64 {
    1
}
fn default_fmt() -> String {
    "{n}".into()
}
fn default_num_size() -> f64 {
    10.0
}
fn default_margin() -> f64 {
    24.0
}
fn black() -> String {
    "#000000ff".into()
}

impl PageNumbering {
    pub fn label(&self, index: i64, total: i64) -> Option<String> {
        if index < self.skip_first {
            return None;
        }
        let n = self.start + index - self.skip_first;
        let total_n = self.start + total - 1 - self.skip_first;
        Some(
            self.format
                .replace("{n}", &n.to_string())
                .replace("{total}", &total_n.to_string()),
        )
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum StampStyle {
    Approved,
    Rejected,
    Received,
    Confidential,
    Date,
    Custom,
    Image,
}

/// Overlay annotation. Stored as JSON in `annotations.data`; never touches source pixels.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum AnnotationKind {
    /// Post-it note. When collapsed only a small tab is drawn.
    Sticky {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        #[serde(default = "sticky_yellow")]
        color: String,
        text: String,
        #[serde(default)]
        collapsed: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        shape: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        text_color: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        size: Option<f64>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        border: Option<String>,
        /// Turned this many degrees clockwise about its centre (as shown on the page).
        #[serde(default, skip_serializing_if = "is_zero")]
        angle: f64,
    },
    /// Semi-transparent marker; freehand polyline or straight segment.
    Highlight {
        points: Vec<[f64; 2]>,
        #[serde(default = "marker_yellow")]
        color: String,
        #[serde(default = "marker_width")]
        width: f64,
    },
    Text {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        text: String,
        #[serde(default)]
        font: Option<String>,
        #[serde(default = "default_text_size")]
        size: f64,
        #[serde(default = "black")]
        color: String,
        #[serde(default)]
        background: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        border: Option<String>,
        /// Turned this many degrees clockwise about its centre (as shown on the page).
        #[serde(default, skip_serializing_if = "is_zero")]
        angle: f64,
    },
    Rect {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        #[serde(default = "red")]
        stroke: String,
        #[serde(default = "line_width")]
        width: f64,
        #[serde(default)]
        fill: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        radius: Option<f64>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        dash: Option<String>,
    },
    Ellipse {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        #[serde(default = "red")]
        stroke: String,
        #[serde(default = "line_width")]
        width: f64,
        #[serde(default)]
        fill: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        dash: Option<String>,
    },
    /// Straight line / arrow / leader line.
    Line {
        x1: f64,
        y1: f64,
        x2: f64,
        y2: f64,
        #[serde(default = "red")]
        stroke: String,
        #[serde(default = "line_width")]
        width: f64,
        #[serde(default)]
        arrow_start: bool,
        #[serde(default)]
        arrow_end: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        dash: Option<String>,
    },
    Stamp {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        style: StampStyle,
        #[serde(default)]
        text: String,
        /// Date printed in the stamp (ISO yyyy-mm-dd); for Date/Approved styles.
        #[serde(default)]
        date: Option<String>,
        #[serde(default = "red")]
        color: String,
        /// Blob hash of a user image (style = Image).
        #[serde(default)]
        image_blob: Option<String>,
        /// Turned this many degrees clockwise about its centre (as shown on the page).
        #[serde(default, skip_serializing_if = "is_zero")]
        angle: f64,
    },
    /// White-out correction tape: opaque cover, source untouched.
    Mask {
        x: f64,
        y: f64,
        w: f64,
        h: f64,
        #[serde(default = "white")]
        color: String,
    },
}

fn sticky_yellow() -> String {
    "#fff176ff".into()
}
fn marker_yellow() -> String {
    "#ffeb3b66".into()
}
fn marker_width() -> f64 {
    12.0
}
fn default_text_size() -> f64 {
    12.0
}
fn red() -> String {
    "#e53935ff".into()
}
fn white() -> String {
    "#ffffffff".into()
}
fn line_width() -> f64 {
    2.0
}

impl AnnotationKind {
    /// A box that is turned on the page: (centre x, centre y, degrees clockwise).
    pub fn turn(&self) -> Option<(f64, f64, f64)> {
        match self {
            AnnotationKind::Stamp {
                x, y, w, h, angle, ..
            }
            | AnnotationKind::Text {
                x, y, w, h, angle, ..
            }
            | AnnotationKind::Sticky {
                x, y, w, h, angle, ..
            } if *angle != 0.0 => Some((x + w / 2.0, y + h / 2.0, *angle)),
            _ => None,
        }
    }

    pub fn kind_name(&self) -> &'static str {
        match self {
            AnnotationKind::Sticky { .. } => "sticky",
            AnnotationKind::Highlight { .. } => "highlight",
            AnnotationKind::Text { .. } => "text",
            AnnotationKind::Rect { .. } => "rect",
            AnnotationKind::Ellipse { .. } => "ellipse",
            AnnotationKind::Line { .. } => "line",
            AnnotationKind::Stamp { .. } => "stamp",
            AnnotationKind::Mask { .. } => "mask",
        }
    }

    /// Axis-aligned bounds in source display space.
    pub fn bounds(&self) -> Rect {
        use AnnotationKind::*;
        match self {
            Sticky { x, y, w, h, .. }
            | Text { x, y, w, h, .. }
            | Rect { x, y, w, h, .. }
            | Ellipse { x, y, w, h, .. }
            | Stamp { x, y, w, h, .. }
            | Mask { x, y, w, h, .. } => crate::model::Rect {
                x: *x,
                y: *y,
                w: *w,
                h: *h,
            },
            Line {
                x1,
                y1,
                x2,
                y2,
                width,
                ..
            } => {
                let pad = width * 4.0;
                crate::model::Rect {
                    x: x1.min(*x2) - pad,
                    y: y1.min(*y2) - pad,
                    w: (x1 - x2).abs() + 2.0 * pad,
                    h: (y1 - y2).abs() + 2.0 * pad,
                }
            }
            Highlight { points, width, .. } => {
                let (mut x0, mut y0, mut x1, mut y1) = (f64::MAX, f64::MAX, f64::MIN, f64::MIN);
                for p in points {
                    x0 = x0.min(p[0]);
                    y0 = y0.min(p[1]);
                    x1 = x1.max(p[0]);
                    y1 = y1.max(p[1]);
                }
                if points.is_empty() {
                    return crate::model::Rect {
                        x: 0.0,
                        y: 0.0,
                        w: 0.0,
                        h: 0.0,
                    };
                }
                let p = width / 2.0;
                crate::model::Rect {
                    x: x0 - p,
                    y: y0 - p,
                    w: x1 - x0 + 2.0 * p,
                    h: y1 - y0 + 2.0 * p,
                }
            }
        }
    }

    /// Move by (dx, dy).
    pub fn translate(&mut self, dx: f64, dy: f64) {
        use AnnotationKind::*;
        match self {
            Sticky { x, y, .. }
            | Text { x, y, .. }
            | Rect { x, y, .. }
            | Ellipse { x, y, .. }
            | Stamp { x, y, .. }
            | Mask { x, y, .. } => {
                *x += dx;
                *y += dy;
            }
            Line { x1, y1, x2, y2, .. } => {
                *x1 += dx;
                *x2 += dx;
                *y1 += dy;
                *y2 += dy;
            }
            Highlight { points, .. } => {
                for p in points {
                    p[0] += dx;
                    p[1] += dy;
                }
            }
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Annotation {
    pub id: Id,
    pub page_id: Id,
    pub z: i64,
    #[serde(flatten)]
    pub kind: AnnotationKind,
}

/// Parse "#RRGGBB" or "#RRGGBBAA" → (r, g, b, a).
pub fn parse_color(s: &str) -> (u8, u8, u8, u8) {
    let h = s.trim_start_matches('#');
    let p = |i: usize| u8::from_str_radix(h.get(i..i + 2).unwrap_or("ff"), 16).unwrap_or(255);
    match h.len() {
        6 => (p(0), p(2), p(4), 255),
        8 => (p(0), p(2), p(4), p(6)),
        _ => (0, 0, 0, 255),
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SearchHit {
    pub doc_id: Id,
    /// Top-level desk item containing the hit (binder when the doc is bound).
    pub desk_doc_id: Id,
    pub doc_name: String,
    pub page_id: Option<Id>,
    pub page_index: Option<i64>,
    /// "name" | "tag" | "ocr"
    pub field: String,
    pub snippet: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SortKey {
    Name,
    Created,
    Modified,
    Pages,
    None,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ArrangeMode {
    Grid,
    Stack,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct WatchedFolder {
    pub id: Id,
    pub path: String,
    pub target_folder_id: Id,
    pub tags: Vec<String>,
    pub auto_ocr: bool,
}

pub fn now_millis() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// Everything the "Properties" dialog shows for a desk item.
#[derive(Debug, Clone, Serialize)]
pub struct DocProperties {
    pub id: Id,
    pub name: String,
    pub kind: DocKind,
    /// Folder path, e.g. ["@workspace", "프로젝트"] (system folders as "@kind").
    pub folder_path: Vec<String>,
    pub folder_kind: Option<FolderKind>,
    /// Binder holding this document, when it is bound.
    pub in_binder: Option<String>,
    pub created: i64,
    pub modified: i64,
    pub page_count: usize,
    pub tags: Vec<String>,
    pub page_numbering: bool,
    /// Binder members: (name, pages).
    pub children: Vec<(String, usize)>,
    /// Original files (deduplicated): what was imported.
    pub sources: Vec<SourceInfo>,
    /// Distinct displayed page sizes in points: (width, height, count).
    pub page_sizes: Vec<(f64, f64, usize)>,
    pub rotated_pages: usize,
    pub cropped_pages: usize,
    /// Annotation counts by kind (sticky, highlight, …).
    pub annotations: Vec<(String, usize)>,
    pub text_pages: usize,
}

#[derive(Debug, Clone, Serialize)]
pub struct SourceInfo {
    pub name: String,
    pub kind: SourceKind,
    pub size: u64,
    pub sha256: String,
    pub pages: usize,
}

fn is_zero(v: &f64) -> bool {
    *v == 0.0
}
