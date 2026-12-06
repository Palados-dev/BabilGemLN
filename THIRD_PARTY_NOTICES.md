# Third-Party Notices and Licenses

BabilGemLN itself is licensed under the [MIT License](./LICENSE).

Below are the third-party libraries bundled into BabilGemLN releases, as well as optional runtimes and AI models that users may download separately on demand inside the application.

---

## 1. Bundled Libraries & Frameworks

| Component | Version | License | Source / Link |
| --- | --- | --- | --- |
| .NET 8 Runtime & WPF | 8.x | MIT | https://github.com/dotnet/runtime · https://github.com/dotnet/wpf |
| SkiaSharp & SkiaSharp.Views.WPF | 2.88.8 | MIT | https://github.com/mono/SkiaSharp |
| PdfPig | 0.1.9 | Apache-2.0 | https://github.com/UglyToad/PdfPig |
| PdfSharpCore | 1.3.65 | MIT | https://github.com/ststeiger/PdfSharpCore |
| DocumentFormat.OpenXml | 3.1.1 | MIT | https://github.com/dotnet/Open-XML-SDK |
| Microsoft.Data.Sqlite | 8.0.10 | MIT | https://github.com/dotnet/efcore |
| SQLite | bundled via e_sqlite3 | Public Domain | https://www.sqlite.org/copyright.html |
| GTranslate | 2.3.1 | MIT | https://github.com/d4n3436/GTranslate |

---

## 2. Optional On-Demand Runtimes

These binaries are **not** bundled in the repository or in the portable release archive. If needed, BabilGemLN can download them into the portable `runtime/` directory upon user request. Each runtime remains governed by its own license:

| Component | Purpose | License | Source / Link |
| --- | --- | --- | --- |
| PDFium (`pdfium-binaries`) | Native PDF rasterization and page-object editing | Apache-2.0 / BSD-3-Clause | https://github.com/bblanchon/pdfium-binaries |
| Node.js v22 LTS | JavaScript runtime for browser automation scripts | MIT | https://nodejs.org |
| puppeteer-core | Chrome DevTools Protocol client for browser translation | Apache-2.0 | https://github.com/puppeteer/puppeteer |
| llama.cpp (`llama-server`) | Local Vulkan GGUF inference server | MIT | https://github.com/ggml-org/llama.cpp |
| ONNX Runtime DirectML | GPU inference runtime for OCR/inpainting models | MIT | https://github.com/microsoft/onnxruntime |
| LibreOffice Portable | Optional external Office-to-PDF conversion | MPL-2.0 | https://www.libreoffice.org |

---

## 3. Optional User-Downloaded AI Models

These model weights are **not** distributed with BabilGemLN. Downloading and using them is optional and subject to each model author's license terms:

| Model | Purpose | License / Terms | Source / Link |
| --- | --- | --- | --- |
| PaddleOCR / PP-OCRv6 | Optical character recognition (detection & recognition) | Apache-2.0 | https://github.com/PaddlePaddle/PaddleOCR |
| AOT-GAN | Image inpainting for masked regions | MIT | https://github.com/researchmm/AOT-GAN-for-Inpainting |
| LaMa | Large-mask image inpainting | Apache-2.0 | https://github.com/advimman/lama |
| Tencent HY-MT3 (1.8B / 7B) | Local multilingual translation LLM (GGUF) | Tencent HY-MT License | https://huggingface.co/tencent |
| Google Gemma 4 (E2B / E4B) | Local multilingual LLM (GGUF) | Gemma Terms of Use | https://ai.google.dev/gemma/terms |
| PLaMo 3 Translate (0.8B / 2B) | Lightweight JA<->EN translation model (GGUF) | PLaMo Community License | https://huggingface.co/pfnet |
