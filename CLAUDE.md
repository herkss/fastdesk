# CLAUDE.md — FastDesk (DocuWorks 80%+ 동등 기능 초고속 가상 데스크톱 문서 관리 시스템)

이 파일은 Claude Code CLI가 **FastDesk** 프로젝트를 설계, 구현, 빌드, 테스트하기 위한 **단일 마스터 명세서 및 단계별 실행 지침**입니다. Claude Code는 세션 시작 시 이 파일의 모든 규칙, **80% 동등 기능 체크리스트**, 그리고 \*\*단계별 수용 기준(Acceptance Criteria)\*\*을 최우선으로 준수하며 임의로 기능을 MVP 수준으로 축소하지 마세요.

---

## 1. 프로젝트 목표 및 핵심 성능 지표

DocuWorks Desk의 실무 핵심 기능 **80% 이상을 동등 수준으로 구현**하면서도, 고해상도 그림·스캔 도면이 포함된 대용량 문서를 Windows 환경에서 **버벅임 없이 초고속으로 처리**하는 네이티브 데스크톱 애플리케이션을 개발합니다.

* **타깃 OS:** Windows 10 / 11 (x64)
* **개발/빌드 환경:** Ubuntu (Rust 코어 엔진·테스트·벤치마크) + GitHub Actions `windows-latest` (전체 네이티브 빌드·패키징)
* **성능 목표 (Non-Functional):**
  * **문서 조작 지연:** 바인딩/분할/회전/이동/주석 추가 시 `< 5ms` (SQLite 레시피 트랜잭션 기준, 원본 복사 0바이트)
  * **대용량 캔버스:** 500페이지 이상 혼합 PDF/이미지 문서에서 드래그·줌/팬 시 **UI 프레임 드랍 0** (60fps 목표)
  * **가상 프린터 반응:** 인쇄 완료 → 인박스 저해상도 카드 선표시 `< 0.5초` (고해상도 타일은 백그라운드 생성)
* **외부 호환성 및 포맷 전략:**
  * **최종 출력/공유:** 100% 표준 PDF (`.pdf`, 주석/마스킹 플래튼 및 편집 가능 어노테이션 옵션 지원)
  * **내부 작업:** 원본 불변 Blob 저장소(SHA-256) + SQLite WAL/FTS5 레시피 DB
  * **작업 상태 보관/전달:** ZIP 기반 단일 패키지 (`.fdesk` / `.fdb` — `manifest.json` + `annotations.json` + 원본 PDF)

---

## 2. DocuWorks 80%+ 동등 기능 필수 체크리스트 (Mandatory)

아래 **5개 영역의 포함 항목은 반드시 모두 구현**해야 합니다.

### A. 포함 범위 (Must Implement — 80%+ Core Parity)

1. **Virtual Desk & Organization (가상 데스크톱 및 정리)**
   * \[ \] 좌측 폴더 트리 (작업 공간, 사용자 폴더, 가상 프린터 수신함, 링크 폴더, 태그, 휴지통)
   * \[ \] 다중 선택 (드래그 박스, Ctrl/Shift 클릭) 및 자유 드래그 앤 드롭 배치
   * \[ \] 자동 정렬 (그리드 정렬, 스택 겹치기, 이름/날짜/페이지 수 기준 정렬)
   * \[ \] 무한 줌/팬 캔버스 및 뷰포트 컬링 (화면에 보이는 카드/타일만 렌더링)
2. **Bind / Unbind & Page Ops (문서 조합/분할 및 페이지 조작)**
   * \[ \] 문서 묶기 (Bind): 다중 PDF/이미지를 드래그로 하나의 바인더로 병합
   * \[ \] 문서 풀기/분할 (Unbind/Split): 바인더 해제, 특정 페이지 추출, 연속 분할
   * \[ \] 페이지 순서 변경, 삽입, 교체, 삭제
   * \[ \] 페이지 90°/180°/270° 회전 및 영역 크롭(Crop)
3. **Annotation & Masking Layer (오버레이 주석 및 편집)**
   * \[ \] 포스트잇 (색상별 메모 붙이기/접기/펴기)
   * \[ \] 형광펜 (반투명 프리핸드/직선 하이라이트)
   * \[ \] 텍스트 박스 (폰트/크기/색상 지정)
   * \[ \] 도형/선/화살표 (사각형, 원, 직선, 지시선)
   * \[ \] 도장/스탬프 (결재/승인/날짜 스탬프 및 사용자 이미지 스탬프)
   * \[ \] 흰색 마스킹 (수정테이프 — 원본 삭제 없이 오버레이 가림 처리)
   * \[ \] 페이지 넘버링 (위치/시작번호/서식 지정)
   * \[ \] 다단계 Undo / Redo (SQLite `undo_log` 기반)
4. **Virtual Printer & Ingestion (가상 프린터 및 유입)**
   * \[ \] Windows 스풀러 기반 가상 프린터 캡처 (XPS/EMF/PDF → 인박스 직결)
   * \[ \] 인쇄 시 자동 바인더 묶음 옵션 및 인박스 알림
   * \[ \] 감시 폴더(Watched Folder) 자동 임포트 및 초기 태그 부여
   * \[ \] 스캔(WIA/TWAIN) 이미지 유입 인터페이스
5. **Search & Export (검색 및 외부 호환 출력)**
   * \[ \] 로컬 OCR 엔진(Tesseract / Windows OCR) 연동 텍스트 추출
   * \[ \] SQLite FTS5 기반 파일명·태그·OCR 본문 초고속 검색
   * \[ \] 표준 PDF 내보내기 (주석/마스킹 플래튼 병합 또는 표준 PDF 어노테이션 유지)
   * \[ \] 이미지 내보내기 (PNG/JPEG/TIFF 페이지별 저장)
   * \[ \] `.fdesk` (manifest + annotations + 원본 Blob) 패키지 저장/복원

### B. 명시적 제외 범위 (Out of Scope — 나머지 20%)

* DocuWorks 독자 바이너리(`.xdw`, `.xbd`) 직접 읽기/쓰기 및 리버스 엔지니어링
* PKI 인증서 기반 전자서명, 고급 DRM 권한 제어, 감사 로그
* 다중 사용자 실시간 공동 편집 및 엔터프라이즈 협업 서버(Working Folder)

---

## 3. 아키텍처 및 기술 스택

| 계층 | 기술 스택 | 핵심 역할 |
| :--- | :--- | :--- |
| **Core Engine** | **Rust** (`cdylib` C ABI) | Blob 저장소, SQLite 레시피/FTS5, 타일 캐시, PDF 조작 |
| **PDF / 이미지** | **PDFium** 또는 **MuPDF** | 비동기 페이지 디코딩, 타일 렌더링, PDF 병합/플래튼 |
| **UI 캔버스** | **C# .NET 8 (WinUI 3 / WPF) + SkiaSharp / Direct2D** | DocuWorks 유사 3단 UI, 줌/팬, 뷰포트 컬링, 주석 오버레이 |
| **가상 프린터** | **C++ / C# (Windows 스풀러 연동)** | 유저모드 포트 리다이렉터 → Named Pipe/Inbox 전달 |
| **로컬 DB/검색** | **SQLite** (WAL + FTS5) | 레시피 트랜잭션, Undo/Redo, OCR 전문 검색 |
| **CI/CD** | **GitHub Actions** | Ubuntu 코어 테스트 + Windows x64 전체 릴리스 패키징 |

### 디렉토리 구조

```text
fastdesk/
├── CLAUDE.md                     # 이 마스터 지시서
├── Cargo.toml                    # Rust 워크스페이스
├── core/                         # Rust 코어 엔진 (C ABI export)
│   ├── src/
│   │   ├── lib.rs                # FFI 진입점
│   │   ├── blob_store.rs         # SHA-256 불변 원본 저장소
│   │   ├── recipe_db.rs          # SQLite WAL/FTS5 (문서/페이지/바인더/주석/Undo)
│   │   ├── tile_cache.rs         # L1(메모리 LRU) + L2(SSD WebP/Raw) 밉맵 타일 캐시
│   │   ├── pdf_engine.rs         # PDFium/MuPDF 래퍼 (렌더, 병합, 플래튼 익스포트)
│   │   ├── ocr_engine.rs         # 로컬 OCR 인터페이스 및 FTS5 인덱싱
│   │   └── package.rs            # .fdesk (ZIP) 패키지 저장/복원
│   └── Cargo.toml
├── ui/                           # Windows 네이티브 UI (DocuWorks Desk 스타일)
│   ├── FastDesk.UI/              # 좌측 폴더트리 + 중앙 캔버스 + 하단 기능/주석 툴바
│   └── FastDesk.Core.Binding/    # C# P/Invoke 바인딩
├── printer/                      # Windows 가상 프린터 (유저모드)
│   └── FastDeskPrinter/          # XPS/PDF 캡처 → %AppData%/FastDesk/Inbox/ & Named Pipe
├── tests/                        # 코어 단위 테스트 및 500p 벤치마크
└── .github/workflows/ci.yml      # Ubuntu 테스트 & Windows x64 빌드 파이프라인
```

---

## 4. 핵심 설계 원칙 (절대 준수)

1. **원본 불변(Immutable Blob) + 레시피(Recipe) 분리:** 모든 편집은 SQLite 트랜잭션으로 참조·좌표·레이어만 기록하고 원본 바이트는 절대 수정하지 않습니다.
2. **2단 피라미드(밉맵) 타일 캐시:** 유입 시 백그라운드 워커가 다중 배율(1/8, 1/4, 1/2, 1/1) 타일을 SSD에 캐시하고, 캔버스는 현재 뷰포트 영역만 L1 메모리 LRU에서 그립니다.
3. **UI 스레드 블로킹 금지:** 디스크 I/O, PDF 디코딩, OCR, 타일 생성은 모두 백그라운드 워커 스레드에서 비동기로 수행합니다.
4. **유니코드 안전성:** 내부 경로와 식별자는 UTF-8 및 해시 기반으로 통일하고, Win32 API 경계에서만 UTF-16으로 변환합니다.

---

## 5. 빌드 및 테스트 명령어

* **Rust 코어 (Ubuntu / Windows):**
  * `cargo build --release` / `cargo test --all` / `cargo bench` / `cargo fmt && cargo clippy`
* **UI (.NET / Windows):**
  * `dotnet restore ui/FastDesk.UI.sln`
  * `dotnet build ui/FastDesk.UI.sln -c Release -r win-x64 --self-contained`
  * `dotnet publish ui/FastDesk.UI.sln -c Release -r win-x64 -p:PublishReadyToRun=true`
* **가상 프린터 (Windows MSVC):**
  * `msbuild printer/FastDeskPrinter.sln /p:Configuration=Release /p:Platform=x64`

---

## 6. 단계별 상세 제작 로드맵 및 수용 기준 (Phase 1 \~ 7)

Claude Code는 **한 Phase가 끝나고 테스트를 통과하면 다음 Phase로 진행**하세요.

### Phase 1: 코어 엔진 기반 & SQLite 레시피 DB

* **구현 항목:** `Cargo.toml`, `core/` 스캐폴딩, `blob_store`(SHA-256 중복 제거), `recipe_db`(WAL/FTS5 스키마: `folders`, `documents`, `binders`, `pages`, `annotations`, `undo_log`, `ocr_text`).
* **수용 기준(Acceptance):**
  * Bind/Unbind/Split/Reorder/Rotate/Crop/Undo/Redo API 단위 테스트 100% 통과.
  * 500페이지 분량 레시피 생성 및 순서 변경 트랜잭션 `< 5ms` 확인.

### Phase 2: PDF 엔진 & 2단 피라미드 타일 캐시

* **구현 항목:** `pdf_engine`(PDFium/MuPDF 연동), `tile_cache`(L1 메모리 LRU + L2 SSD WebP/Raw 다중 배율 타일 생성 및 뷰포트 타일 요청).
* **수용 기준(Acceptance):**
  * 고해상도 이미지 포함 PDF 임포트 시 원본 보존 + 백그라운드 타일 비동기 생성.
  * 메모리 상한(LRU) 초과 시 오래된 타일 정상 퇴출 및 OOM 미발생 검증.

### Phase 3: DocuWorks 스타일 가상 데스크톱 UI & 문서 조작

* **구현 항목:** C# P/Invoke 바인딩, 3단 레이아웃(좌측 폴더 트리·인박스·휴지통 / 중앙 줌·팬 캔버스·뷰포트 컬링 / 하단 기능·주석 툴바). 다중 선택, 드래그 정렬, 그리드/스택 정렬, Bind/Unbind/회전/크롭 UI 연결.
* **수용 기준(Acceptance):**
  * UI 스레드 블로킹 없이 500페이지 가상 카드 드래그·줌/팬 동작.
  * 한글/일본어 파일명 및 다중 모니터 DPI 배율 정상 표시.

### Phase 4: 오버레이 주석, 마스킹 & Undo/Redo

* **구현 항목:** 포스트잇, 형광펜, 텍스트 박스, 도형/화살표, 도장(스탬프), 흰색 마스킹, 페이지 넘버링 오버레이 레이어 구현 및 다단계 Undo/Redo 연동.
* **수용 기준(Acceptance):**
  * 모든 주석이 원본 픽셀을 훼손하지 않고 `annotations` 테이블에 저장/복원됨.
  * 주석 추가/이동/삭제 후 Undo/Redo 시 즉시 캔버스 반영.

### Phase 5: 표준 PDF/이미지 익스포트 & `.fdesk` 패키지

* **구현 항목:** 선택 문서 표준 PDF 병합 출력(주석 플래튼/편집 가능 옵션), 이미지 내보내기(PNG/JPEG/TIFF), `.fdesk` ZIP 패키지 저장/복원(`manifest.json` + `annotations.json` + 원본 Blob).
* **수용 기준(Acceptance):**
  * 내보낸 PDF가 Adobe Acrobat 및 웹 브라우저에서 회전·주석·마스킹 정합성 그대로 열림.
  * `.fdesk` 확장자를 `.zip`으로 변경 시 원본 PDF 추출 가능.

### Phase 6: Windows 가상 프린터, 감시 폴더, 스캔 & OCR 검색

* **구현 항목:** 감시 폴더 워처 및 Named Pipe 수신기 우선 구현 → Windows 스풀러 유저모드 캡처(XPS/PDF) 연동 → 인쇄 시 저해상도 카드 선표시 및 자동 묶음 옵션. WIA/TWAIN 스캔 인터페이스, 로컬 OCR + SQLite FTS5 본문 검색 연동.
* **수용 기준(Acceptance):**
  * 외부 앱에서 인쇄/감시 폴더 투하 직후 `< 0.5초` 내 인박스에 카드 표시.
  * OCR 처리된 스캔 문서의 한국어/영어 키워드가 FTS5 검색으로 즉시 조회됨.

### Phase 7: GitHub Actions CI/CD & 패키징

* **구현 항목:** `.github/workflows/ci.yml` 작성 (`ubuntu-latest`: 코어 빌드·테스트·벤치마크, `windows-latest`: 코어 + UI + 가상 프린터 릴리스 빌드 및 아티팩트/인스톨러 패키징).
* **수용 기준(Acceptance):**
  * PR/Push 시 Ubuntu 테스트 통과, 태그 릴리스 시 Windows x64 아티팩트 자동 생성.

---

## 7. 세션 시작 시 Claude Code 즉시 행동 지침

이 파일을 읽었다면 아래 3가지를 먼저 수행하고 보고한 뒤 Phase 1을 시작하세요.

1. 현재 디렉토리 파일 구조 확인
2. Rust(`cargo`), .NET(`dotnet`), Git 환경 점검
3. 위 \*\*Phase 1 (Core Engine & SQLite 레시피 DB)\*\*의 모듈별 인터페이스 및 단위 테스트 계획 제시 후 즉시 스캐폴딩 착수 확인