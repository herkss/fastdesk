use fastdesk_core::model::*;
use fastdesk_core::pdf_engine;
fn main() {
    let out = std::env::args().nth(1).unwrap();
    let pdf = pdf_engine::sample_pdf(
        &[(595.0, 842.0)],
        &std::env::args().nth(2).unwrap(),
        None,
        0,
    )
    .unwrap();
    std::fs::write(format!("{out}/sample.pdf"), &pdf).unwrap();
    println!(
        "sample text: {:?}",
        pdf_engine::extract_text(&pdf, 0).unwrap()
    );
    let img = &pdf_engine::render_pdf_pages(&pdf, 72.0).unwrap()[0];
    img.save(format!("{out}/sample.png")).unwrap();
    let _ = AnnotationKind::Mask {
        x: 0.0,
        y: 0.0,
        w: 1.0,
        h: 1.0,
        color: "#fff".into(),
    };
}
