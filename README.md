<img src="docs/icon.png" width="96" align="right" alt="FastDesk icon">

# FastDesk

**PDF 가상 데스크 문서 관리 시스템** — Windows 10/11 (x64)

## ⬇ 다운로드 / Download

[![Windows용 FastDesk 다운로드 (최신 설치 파일)](https://img.shields.io/badge/%EB%8B%A4%EC%9A%B4%EB%A1%9C%EB%93%9C-Windows%2010%2F11%20%EC%84%A4%EC%B9%98%20%ED%8C%8C%EC%9D%BC-d62026?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/herkss/fastdesk/releases/latest/download/FastDesk-Setup.exe)
[![최신 버전](https://img.shields.io/github/v/release/herkss/fastdesk?label=%EC%B5%9C%EC%8B%A0%20%EB%B2%84%EC%A0%84&style=for-the-badge&color=444)](https://github.com/herkss/fastdesk/releases/latest)

| | |
|---|---|
| **설치 프로그램 (권장)** | **[⬇ FastDesk-Setup.exe 다운로드 (최신 버전)](https://github.com/herkss/fastdesk/releases/latest/download/FastDesk-Setup.exe)** |
| 압축 버전 (설치 없이 실행) | [⬇ FastDesk-win-x64.zip](https://github.com/herkss/fastdesk/releases/latest/download/FastDesk-win-x64.zip) |
| 변경 내역 · 이전 버전 | [Releases](https://github.com/herkss/fastdesk/releases) |

처음 실행할 때 "Windows의 PC 보호" 창이 뜨면 **추가 정보 → 실행**을 누르세요 (코드 서명 전).
If Windows SmartScreen appears on first run, choose **More info → Run anyway** (the installer is not code-signed yet).

## 화면 / Screenshots

**데스크 + 미리보기** (다크 테마) — 왼쪽 폴더 창, 가운데 데스크의 문서 카드, 오른쪽 미리보기에서 페이지 넘기기
<img alt="데스크와 미리보기 (다크 테마)" src="https://github.com/user-attachments/assets/cdf20e3f-7d41-4762-91a5-c9fc12e0920a" width="100%" />

**뷰어** — 페이지 목록, 도형 · 포스트잇 · 형광펜 · 텍스트 · 도장 · 마스킹 주석 도구
<img alt="뷰어와 주석 도구" src="https://github.com/user-attachments/assets/2e711b24-ba3b-48c2-be6b-bcd3500826db" width="100%" />

**기본 테마** (Windows 11 스타일)
<img alt="데스크와 미리보기 (기본 테마)" src="https://github.com/user-attachments/assets/cb1c0b83-d2ac-459c-999b-1b9551b7bef6" width="100%" />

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
**공유 / Collaboration:** invite collaborators on the same network (found automatically) or by an e‑mail invite code. Once they accept, you can send each other documents, either editable FastDesk documents or flattened PDFs. Documents go directly between PCs, end‑to‑end encrypted, with no server. A transfer to an offline collaborator waits and is delivered when they come online. If you are not on the same network, save an encrypted `.fdshare` file and send it by e‑mail or messenger. Received documents land in **받은 문서**, and a copy of everything sent is kept in **보낸 문서**. You can also share a canvas: right-click a folder → **협업자와 이 캔버스 공유**. Collaborators on the same network then see that canvas live and read-only under **공유 › ○○님의 캔버스**, with cards, pages and preview, and use **내 캔버스로 가져오기** to copy documents onto their own canvas and edit them. Your originals are never changed. **채팅 / Chat:** talk with connected collaborators and send documents in the same conversation (paper clip, or drop cards / files in). Messages are end‑to‑end encrypted, go directly with no server, and wait until an offline collaborator is back.

**앙카 / 스리브 산출 (aiwa):** right-click a CAD drawing PDF → **도면 산출 (aiwa)**. The anchor / sleeve counting engine of aiwa (`ui/FastDesk.UI/Assets/anchor/engine`, copied unchanged with `tools/sync-aiwa-anchor.sh`) runs in WebView2 and counts symbols by legend (sleeves also by wall thickness); corrections are learned as samples on this PC, and the result can be copied for Excel, printed, or placed on the desk as an A3 PDF.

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
* **Sharing** (`core/src/share.rs`) works without any server.
  * **Pairing:** each desk has an X25519 identity. An invite carries a one‑time token, and the acceptance must prove it with the pair key, so nobody else can pair.
  * **Encryption:** documents are XChaCha20‑Poly1305 sealed with the pair key and travel over TCP 47811 (discovery on UDP 47810). The installer adds a firewall rule for private and domain networks.
  * **No undo:** received documents and the 보낸 문서 copy are not undo steps.
* **Image DPI:** images without reliable DPI metadata are sized so their long side is A4.
