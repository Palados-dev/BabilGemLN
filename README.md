# BabilGemLN

BabilGemLN is a portable Windows (x64) WPF desktop application built with C# and .NET 8 for reading, editing, translating, and converting PDF files (such as light novels and technical documents), Office/e-book files, and subtitle scripts.

It keeps all configuration, SQLite translation memory, project files, caches, and optional runtimes inside its own application directory without writing to `%APPDATA%`, `%LOCALAPPDATA%`, system `%TEMP%`, or the Windows Registry.

---

## What It Does

### 1. PDF Viewing, Layout Modes & Translation
- **Two PDF Layout Modes:**
  - **FlowBook (`Akışlı Kitap`):** Reflows translated paragraphs cleanly with uniform font sizes, avoids collisions with embedded foreground illustrations, and creates continuation pages automatically when translated text expands beyond the page margin.
  - **CoordinateFit (`Koordinat / Sabit Kutu`):** Keeps exact page count and original paragraph bounding boxes, shrinking font size and line leading inside each box when needed.
- **Text-Free Background Rendering:**
  - Instead of covering original PDF text with solid white or black rectangles, BabilGemLN strips vector text objects (via native PDFium object editing or PDF content-stream filtering) or builds a textless fallback page so paper textures, blueprint grids, and watermarks remain intact behind translated text.
- **Live Typography Inspector:**
  - Adjust font family, size, line spacing, alignment, and text color at three scopes: **Selected Block**, **Current Page**, or **Whole Document**, with live block editing, snapshots, and undo/redo (`Ctrl+Z` / `Ctrl+Y`).

### 2. Light Novel Reading Mode (`F11` / `ESC`)
- Expands the document canvas and auto-hides the left/right panels (hovering screen edges reveals them temporarily).
- **Non-Forcing Translation Behavior:**
  - **Full Translated:** Displays translated paragraphs (clicking any paragraph toggles back to the original text if desired).
  - **Click-to-Translate:** Keeps pages in the original language and reveals or translates individual paragraphs on click, while pre-translating the current (`N`) and next (`N+1`) page in the background.
- **Paper & Ink Themes:** Supports White, Sepia, Night, and UI-matched dark mode with bottom-bar ink swatches. Foreground illustrations and cover pages are kept un-inverted, and dark inversion is skipped automatically on dark or richly colored backgrounds.

### 3. Subtitle Studio (`.ass`, `.ssa`, `.srt`, `.vtt`)
- Dedicated virtualized dialogue table displaying cue index, start/end timestamps, style name, original text, translated text, and status.
- Preserves `.ass`/`.ssa` headers (`[Script Info]`, `[V4+ Styles]`), drawing lines (`\p1..`), override tags (`{...}`), `\N` breaks, encoding/BOM, and `.srt`/`.vtt` HTML tags (`<i>`, `<b>`, `<font>`).
- Translates cues in small background batches with live row updates and cancellation support, and exports losslessly back to the original subtitle format or converts across `.ass`, `.srt`, `.vtt`, and `.txt`.

### 4. Format Support & X-to-X Converter

| Source Category | Supported Inputs | Supported Exports / Conversions |
| --- | --- | --- |
| Documents & E-Books | `.pdf`, `.docx`, `.epub`, `.html`, `.htm`, `.md`, `.txt`, `.bdoc` | `.pdf` (FlowBook, CoordinateFit, Bilingual), `.docx`, `.epub`, `.html`, `.md`, `.txt` |
| Subtitles | `.ass`, `.ssa`, `.srt`, `.vtt` | `.ass`, `.srt`, `.vtt`, `.txt` |
| Spreadsheets | `.xlsx`, `.csv`, `.tsv` | `.xlsx`, `.csv`, `.tsv`, `.html` |
| Presentations | `.pptx` | `.pdf`, `.docx`, `.html`, `.md`, `.txt` |

- Invalid cross-family conversions (such as PDF to SRT) are prevented.
- **Optional Export Compression (Off by Default):** Users can opt in to convert embedded PNG images to JPEG (composited over white matte), cap maximum image dimensions, and apply PDF stream compression during export or file conversion.

### 5. Translation Engines, Library & UI Languages
- **Translation Backends:** Offscreen Chrome/Edge CDP (`GoogleTranslate.js`, `YandexTranslate.js`), `GTranslate` providers, direct Google HTTP endpoints, Dual-Stage translation pipeline, and optional local Vulkan `llama-server` GGUF models (`HY-MT3`, `Gemma 4`, `PLaMo 3`).
- **Translation Memory & Library:** Engine-scoped SQLite Translation Memory (`data/translation_memory.db`), Terminology Glossary (`config/`), and a Library view tracking last-read page percentage and translated block counts across `.bdoc` project files.
- **UI Languages:** Native Turkish interface plus machine-translated English and 10 additional languages cached locally under `config/`.

---

## Türkçe Özet

**BabilGemLN**, Windows x64 için C# ve .NET 8 (WPF) ile geliştirilmiş taşınabilir bir **PDF / Light Novel, Belge, Altyazı Stüdyosu ve Format Dönüştürücüsü**dür. Ayarları, projeleri (`.bdoc`) ve SQLite çeviri veritabanını yalnızca kendi klasörü içinde saklar; sistem AppData veya Kayıt Defteri kullanmaz.

- **PDF Okuma & Düzenleme:** Akışlı Kitap ve Koordinat/Sabit Kutu modları; orijinal arka plan/filigran dokusunu bozmadan vektör metinleri temizleyip üzerine yazma; seçili blok, sayfa veya tüm belge düzeyinde yazı tipi/boyutu düzenleme.
- **Okuma Modu (`F11`):** Gizlenebilir yan paneller, direkt çeviri veya paragrafa tıklayınca çeviri seçeneği, sayfa arka planında gece/sepya/UI uyumu desteği.
- **Altyazı Editörü (`.ass`, `.ssa`, `.srt`, `.vtt`):** Stil, zamanlama, `\p1` çizim komutları ve `{...}` etiketlerini koruyarak toplu/tekli satır çevirisi ve kayıpsız dışa aktarma.
- **Dönüştürücü & İsteğe Bağlı Boyut Küçültme:** PDF, Word (`.docx`), EPUB 3, HTML, Markdown, PPTX, XLSX/CSV/TSV ve altyazı formatları arasında uyumlu dönüşüm; açık değilken kaliteye dokunmayan isteğe bağlı `PNG -> JPG` sıkıştırma.

---

## Usage (Portable Release)

1. Download the Windows x64 archive from **Releases** (`BabilGemLN-v1.0.0-win-x64-portable.zip`).
2. Extract it to any writable folder.
3. Run `BabilGemLN.exe` directly, or use `BabilGemLN_Portable.bat` to bind temporary/runtime environment variables explicitly to the folder.

When running, the application stores its portable state alongside the executable:
- `config/` — Settings, glossary, and cached UI localization files.
- `data/` — SQLite Translation Memory and session library databases.
- `projects/` — Saved `.bdoc` studio projects.
- `exports/` — Default export output directory.
- `runtime/`, `models/`, `cache/`, `logs/` — Optional downloaded runtimes, AI models, temporary files, and logs.

---

## Building from Source

### Requirements
- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Commands

```bat
:: Restore and run all unit & E2E tests
dotnet test BabilDoc.sln -c Release

:: Build standalone single-file executable into dist\BabilGemLN\
build.bat

:: Build (if needed) and launch immediately in portable mode
run.bat
```

---

## Repository Structure

```text
src/
  BabilDoc.Core/             Contracts, models, portable sandbox, SQLite TM, .bdoc project store
  BabilDoc.Infrastructure/   Translation engines (CDP, HTTP, GTranslate, llama-server) & downloader
  BabilDoc.Vision/           PDFium bindings, textless background rendering, Skia drawing, inpaint
  BabilDoc.Documents/        PDF layout/reflow, stream stripper, Office/EPUB/XLSX/Subtitle/Universal converters
  BabilDoc.App/              WPF application (BabilGemLN), themes, localization, canvas & UI views
tests/
  BabilDoc.UnitTests/        Unit test suite
  BabilDoc.E2ETests/         End-to-end pipeline and format tests
```

---

## License & Third-Party Notices

BabilGemLN source code is licensed under the [MIT License](./LICENSE). Full attributions are listed in [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md).

### Bundled Libraries (Included in Builds)
- [.NET 8 Runtime & WPF](https://github.com/dotnet/runtime) — MIT
- [SkiaSharp](https://github.com/mono/SkiaSharp) (`2.88.8`) — MIT
- [PdfPig](https://github.com/UglyToad/PdfPig) (`0.1.9`) — Apache-2.0
- [PdfSharpCore](https://github.com/ststeiger/PdfSharpCore) (`1.3.65`) — MIT
- [DocumentFormat.OpenXml](https://github.com/dotnet/Open-XML-SDK) (`3.1.1`) — MIT
- [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) (`8.0.10`) — MIT ([SQLite](https://www.sqlite.org/copyright.html): Public Domain)
- [GTranslate](https://github.com/d4n3436/GTranslate) (`2.3.1`) — MIT

### Optional On-Demand Runtimes & AI Models (Not Distributed)
Optional runtimes and model weights are **not** included in this repository or in release archives. If a user chooses to download them inside the application, each component remains governed by its own upstream license/terms:
- **Runtimes:** [PDFium](https://github.com/bblanchon/pdfium-binaries) (Apache-2.0 / BSD-3-Clause), [Node.js](https://nodejs.org) (MIT), [puppeteer-core](https://github.com/puppeteer/puppeteer) (Apache-2.0), [llama.cpp](https://github.com/ggml-org/llama.cpp) (MIT), [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT), [LibreOffice Portable](https://www.libreoffice.org) (MPL-2.0).
- **AI Models:** [PaddleOCR / PP-OCRv6](https://github.com/PaddlePaddle/PaddleOCR) (Apache-2.0), [AOT-GAN](https://github.com/researchmm/AOT-GAN-for-Inpainting) (MIT), [LaMa](https://github.com/advimman/lama) (Apache-2.0), [Tencent HY-MT3](https://huggingface.co/tencent) (Tencent HY-MT License), [Google Gemma 4](https://ai.google.dev/gemma/terms) (Gemma Terms of Use), [PLaMo 3 Translate](https://huggingface.co/pfnet) (PLaMo Community License).

> **Disclaimer:** BabilGemLN is an independent open-source project and is not affiliated with Google, Microsoft, Tencent, Preferred Networks, or Yandex. Users are responsible for complying with the terms of service and license agreements of any external translation services or third-party AI models they choose to use.
