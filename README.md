<img src="docs/icon.png" width="96" align="right" alt="FastDesk icon">

# FastDesk

**PDF 가상 데스크 문서 관리 시스템** — Windows 10/11 (x64)

## ⬇ 다운로드 / Download

| | |
|---|---|
| **설치 프로그램 (권장)** | [FastDesk-Setup-0.1.0.exe](https://github.com/herkss/fastdesk/releases/latest/download/FastDesk-Setup-0.1.0.exe) |
| 압축 버전 (설치 없이 실행) | [FastDesk-win-x64.zip](https://github.com/herkss/fastdesk/releases/latest/download/FastDesk-win-x64.zip) |
| 모든 버전 | [Releases](https://github.com/herkss/fastdesk/releases) |

처음 실행할 때 "Windows의 PC 보호" 창이 뜨면 **추가 정보 → 실행**을 누르세요 (코드 서명 전).
If Windows SmartScreen appears on first run, choose **More info → Run anyway** (the installer is not code-signed yet).

---

A DocuWorks‑style virtual desk for Windows 10/11. Its Rust core keeps originals immutable and stores every edit as a recipe in SQLite. The spec is in [CLAUDE.md](CLAUDE.md).

```
core/      Rust engine (cdylib, C ABI): blob store · recipe DB (WAL/FTS5, undo) · PDFium · tile pyramid · OCR · .fdesk · ingest
ui/        WPF + SkiaSharp desktop (FastDesk.UI) and the P/Invoke binding (FastDesk.Core.Binding)
printer/   User‑mode virtual printer agent (named‑pipe port → Inbox spool)
tests/     Rust acceptance tests + C# binding smoke test
installer/ Inno Setup script (built by CI on every push; tags publish a Release)
```

Made by 허경수 · http://www.herks.co.kr

**UI languages:** follows Windows by default; Korean, English, Japanese, Spanish and Chinese (Simplified) can be picked in Settings or View → Language. Korean is the source text. Translations live in `ui/FastDesk.UI/Services/Strings.cs`, and a language change takes effect after a restart.
**Themes:** Default (Windows 11), Dark, Mac, iPhone, Galaxy and Paper. They switch live from Settings or View → Theme (`Services/Themes.cs`).
**Help:** Help → View Help (F1), Visit Website, About FastDesk (version, engine, author).

## Build & test

```bash
# core (Linux or Windows) — PDFium: https://github.com/bblanchon/pdfium-binaries (chromium/8179)
export FASTDESK_PDFIUM_DIR=/path/to/pdfium      # dir containing lib/libpdfium.so or bin/pdfium.dll
cargo build --release && cargo test --all && cargo bench

# Windows UI / printer
dotnet publish ui/FastDesk.UI/FastDesk.UI.csproj -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true
dotnet publish printer/FastDeskPrinter/FastDeskPrinter.csproj -c Release -r win-x64 --self-contained
# put fastdesk_core.dll and pdfium.dll next to FastDesk.exe (CI does this)
```

## Measured (Ubuntu, release)

| Acceptance criterion | Result |
|---|---|
| Reorder all 500 pages (full reverse), one transaction | 1.8 ms |
| Rotate 50 pages / move 1 page in 500 / add annotation | 0.33 ms / 1.1 ms / 0.11 ms |
| Undo + redo | 0.11 ms |
| Print → inbox card / low‑res thumbnail | ~45 ms / ~80 ms |
| Watched folder → card | ~27 ms |
| FTS5 search, Korean/English/Japanese, 500 OCR pages | 0.1–5.5 ms |

## Design notes and deviations from the spec

* **Undo/redo** uses SQLite triggers. Every tracked table writes the inverse SQL for each change to `undo_log`, so any recipe operation can be undone.
* **Korean search** uses an FTS5 `trigram` tokenizer, which matches substrings. Terms shorter than 3 characters fall back to `LIKE`. Tesseract's spacing between Hangul syllables is normalized away before indexing.
* **Export text** is embedded as CID TrueType fonts (Malgun Gothic on Windows). It uses an explicit CIDToGIDMap, because PDFium's generic font loader drops CJK glyphs. Text is split into font runs: Helvetica for ASCII, the CJK font for everything else.
* **Masks are always flattened**, even in "editable annotations" export mode, so a recipient cannot remove the white‑out.
* **Virtual printer:** uses Windows' built‑in *Microsoft Print To PDF* driver with a Local Port named `\\.\pipe\FastDeskPrinter`. No kernel or C++ driver is needed. It is built with `dotnet` instead of `msbuild`. XPS/EMF spool files are rejected with a clear message.
* **Scanning:** WIA 2.0, which covers TWAIN scanners through their WIA drivers. A native TWAIN source can plug into `IScanSource`.
* **OCR:** uses Tesseract when it is installed; otherwise the UI uses the built‑in Windows OCR. Both write into the same FTS5 index.
* **Image DPI:** images without reliable DPI metadata are sized so their long side is A4.
