use thiserror::Error;

#[derive(Debug, Error)]
pub enum FdError {
    #[error("sqlite: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("json: {0}")]
    Json(#[from] serde_json::Error),
    #[error("image: {0}")]
    Image(#[from] image::ImageError),
    #[error("zip: {0}")]
    Zip(#[from] zip::result::ZipError),
    #[error("pdf: {0}")]
    Pdf(String),
    #[error("not found: {0}")]
    NotFound(String),
    #[error("invalid argument: {0}")]
    Invalid(String),
    #[error("unsupported: {0}")]
    Unsupported(String),
}

impl From<pdfium_render::prelude::PdfiumError> for FdError {
    fn from(e: pdfium_render::prelude::PdfiumError) -> Self {
        FdError::Pdf(format!("{e:?}"))
    }
}

pub type Result<T> = std::result::Result<T, FdError>;

pub(crate) fn invalid<T>(msg: impl Into<String>) -> Result<T> {
    Err(FdError::Invalid(msg.into()))
}
