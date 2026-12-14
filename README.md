# PixelForge

**A local Windows studio for converting, processing, upscaling, and OCR-ing media — without an account or cloud service.**

PixelForge brings image, audio, video, document, e-book, and archive conversion into one Windows application, alongside focused media tools, a persistent processing queue, local AI upscaling, video super-resolution, and OCR document generation. Everything runs on your PC.

[![CI](https://github.com/JuggyBob/PixelForge/actions/workflows/ci.yml/badge.svg)](https://github.com/JuggyBob/PixelForge/actions/workflows/ci.yml)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/JuggyBob/PixelForge)](https://github.com/JuggyBob/PixelForge/releases/latest)

![PixelForge Home](docs/screenshots/home.png)

## Download

| Package | Download |
|---|---|
| Windows x64 installer (Inno Setup) | [PixelForge-Setup-2.1.0-x64.exe](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Setup-2.1.0-x64.exe) |
| Windows x64 MSI (alternative installer) | [PixelForge-Setup-2.1.0-x64.msi](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Setup-2.1.0-x64.msi) |
| Portable ZIP | [PixelForge-Portable-2.1.0-x64.zip](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Portable-2.1.0-x64.zip) |
| Checksums | [SHA256SUMS.txt](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/SHA256SUMS.txt) |

> **These v2.1.0 assets are unsigned.** Windows SmartScreen may show a warning.
> Verify the SHA-256 values in `SHA256SUMS.txt` before running an installer.
> See [CODE_SIGNING.md](CODE_SIGNING.md).

The installers are per-user and do not require administrator rights. The MSI
refuses to install while the Inno Setup product is installed. The portable ZIP
can be extracted anywhere.

## Table of contents

- [Overview](#overview)
- [Visual tour](#visual-tour)
- [Features](#features)
- [Supported formats](#supported-formats)
- [Installation](#installation)
- [Quick start](#quick-start)
- [System requirements](#system-requirements)
- [Dependencies and AI models](#dependencies-and-ai-models)
- [Building from source](#building-from-source)
- [Configuration and data](#configuration-and-data)
- [Troubleshooting](#troubleshooting)
- [Privacy and security](#privacy-and-security)
- [Known limitations](#known-limitations)
- [Code signing policy](#code-signing-policy)
- [Contributing](#contributing)
- [License](#license)
- [Security reporting](#security-reporting)
- [Acknowledgments](#acknowledgments)

## Overview

PixelForge is a native Windows desktop application built with .NET 10 and WinUI 3. It orchestrates proven local engines: FFmpeg, ImageMagick through Magick.NET, Pandoc, Typst, 7-Zip, Zstandard, ONNX Runtime with DirectML, NCNN, and llama.cpp.

The application is designed for people who need a dependable local media workflow:

- Convert images, audio, video, documents, e-books, and archives in one place.
- Apply focused audio, image, and video operations without a scripting pipeline.
- Upscale images with traditional resampling or local AI models.
- Generate images locally from a prompt with stable-diffusion.cpp (GGUF and SafeTensors models), with live step previews while sampling.
- Upscale video frame by frame and interpolate frame rates with RIFE.
- Turn scanned pages into ordered DOCX and PDF documents.
- Automate repeat work with watch folders, reusable visual pipelines, and a persistent queue.
- Keep a searchable local history without storing copies of your media.

PixelForge does not require a subscription, an account, a browser, Docker, Python, or a web server. Optional model weights are downloaded only when you ask for them and are verified before use.

## Visual tour

### Image conversion

![Image converter](docs/screenshots/image-converter.png)

The Converter adapts to the selected category. Formats, codecs, quality controls, destination, collision handling, and metadata options are shown only when they apply.

### Audio conversion

![Audio converter](docs/screenshots/audio-converter.png)

Choose a container and compatible codec, then control bitrate or quality, sample rate, channels, metadata, and destination.

### Video conversion

![Video converter](docs/screenshots/video-converter.png)

Transcode or remux video with codec-aware presets, hardware encoding where a real encode probe succeeds, subtitle handling, and FFprobe verification.

### AI image upscaling

![AI image upscaling](docs/screenshots/ai-upscaling.png)

Use five traditional resampling algorithms or local AI models including Real-ESRGAN, SwinIR, SPAN, SCUNet, NAFNet, Waifu2x, and Real-CUGAN. Tiled inference keeps memory bounded.

### AI image generation

![AI image generation](docs/screenshots/ai-images.png)

Generate images locally with a downloadable stable-diffusion.cpp runtime. Pick a GGUF bundle or SafeTensors checkpoint, write a prompt, and watch live step previews appear in the Results pane while sampling finishes. Create, Edit, Transform, Inpaint, Extend, and Reference modes share one workspace with presets and a results gallery. The runtime backend (ROCm, Vulkan, CUDA 12, or CPU) is chosen for your GPU and can be overridden in the panel.

### OCR documents

![OCR documents](docs/screenshots/ocr-documents.png)

Order scanned pages, choose PP-OCRv6 or an optional advanced model, and produce one DOCX with an optional PDF companion. Reading order is column-aware.

### Pipelines

![Pipelines](docs/screenshots/pipelines.png)

Chain operations into reusable visual workflows. Start from a built-in template or add actions from the searchable action library, then run the result through the shared queue.

![Pipeline editor](docs/screenshots/pipeline-editor.png)

The editor shows a saved Input → Resize image → Convert image → Output graph with the Convert step expanded to reveal its settings.

![Pipeline generating and upscaling images](docs/screenshots/pipeline-generate.png)

Generation pipelines are source-first: the Generate image action seeds its own inputs, so the "Generate and upscale images" template runs Generate → AI upscale → Output with no Input node. Add an Input node whenever a graph should also consume on-disk files.

### Processing queue

![Processing queue](docs/screenshots/processing-queue.png)

Jobs, progress, cancellation, retries, verification, and output access live in one persistent queue. Interrupted jobs are recovered on restart.

### Model management

![AI model management](docs/screenshots/model-management.png)

Inspect installed and available models, install from the catalogue or a local file, verify hashes, and remove models without removing shared runtimes.

### Settings

![Settings](docs/screenshots/settings.png)

The General page includes a runtime Language selector with native labels and bundled flags, alongside themes, accent colour, fonts, and font scaling. Conversion defaults, OCR options, processing concurrency, storage retention, and diagnostics are persisted locally.

More screenshots are available in [docs/SCREENSHOTS.md](docs/SCREENSHOTS.md).

## Features

### Converter workspace

- Six categories: Images, Audio, Video, Documents, E-books, and Archives.
- Shared staged-file session across categories, so you can prepare a mixed batch and queue every category together.
- File picker, drag and drop, folder scanning, recursive scans, duplicate suppression, output-folder exclusion, and ignored-file reporting.
- Collision policies: add a unique number, overwrite, skip, or fail.
- Per-format output destinations and optional filename suffixes.
- Metadata controls for documents, e-books, audio, and video where the target supports them.

### Image processing and upscaling

- Image conversion through ImageMagick with PNG, JPEG, WebP, AVIF, TIFF, BMP, GIF, ICO, JPEG XL, TGA, PNM, OpenEXR, Radiance HDR, QOI, and DDS output where the installed build supports them.
- Animated and multipage preservation where the target permits it; explicit flattening when it does not.
- EXIF orientation normalization, alpha handling, ICC preservation, and bounded memory for large images.
- Traditional upscaling: nearest, bilinear, bicubic, Lanczos, and Mitchell.
- ONNX models: Real-ESRGAN x4plus/x2plus/Anime 6B/General x4 v3/AnimeVideo v3, SwinIR Real-SR, SPAN, SCUNet, and NAFNet.
- NCNN/Vulkan models: Waifu2x CUnet, Upconv Anime, Upconv Photo, Real-CUGAN SE, and Real-CUGAN Pro.
- CPU, DirectML, and Vulkan providers where appropriate; automatic tiling and configurable tile overlap.
- Folder scanning, recursive output structure, batch import, and a before/after inspector with synchronized zoom and pan.

### Audio and video

- Audio containers: MP3, WAV, FLAC, M4A, AAC, OGG, and Opus, with codec-aware bitrate, quality, sample rate, channel, and metadata controls.
- Video containers: MP4, MKV, MOV, WebM, AVI, and animated GIF; stream copy or re-encode.
- H.264, H.265/HEVC, AV1, VP9, VP8, MPEG-4 Part 2, and Apple ProRes video codecs where available.
- AAC, ALAC, FLAC, MP3, Opus, Vorbis, and PCM audio codecs depending on the container.
- Hardware encoders are exposed only after a real encode probe succeeds; CPU fallback remains available.
- Video super-resolution frame by frame with compatible image models, plus RIFE 4.25 interpolation at 2x, 3x, or 4x.
- Scene-cut detection, audio preservation or re-encoding, output dimensions, frame rate, duration, and readability verification.

### Media tools

- Audio: EBU R128/LUFS two-pass loudness normalisation, spectral denoise, RNNoise, silence removal, trim, merge, channel and sample-rate conversion, metadata and cover art, and extraction from video.
- Image: optimise/compress, deterministic batch edit (crop, resize, denoise, sharpen, colour, watermark, metadata), EXIF/IPTC editing, and local u2netp background removal.
- Video: target-size compression, trim, merge, stabilisation, thumbnail, GIF, audio extraction/replacement, subtitle extraction/conversion/embedding/dropping, metadata, HDR-to-SDR, and resolution/frame-rate conversion.

### OCR documents

- Page picker, drag and drop, clipboard paste, folder scan, manual ordering, and sort modes.
- PP-OCRv6 Tiny, Small, and Medium through ONNX Runtime with DirectML or CPU.
- Optional GLM-OCR, MiniCPM-OCR 1.0, and Xiaomi-OCR-0 through a local llama.cpp runtime.
- Column-aware reading order; headings, paragraphs, lists, simple tables, and page breaks reconstructed into DOCX.
- Optional PDF generated from the same ordered DOCX content.
- Low-confidence page warnings and explicit unsupported-input reporting.

### Pipelines

- Visual, pannable node canvas for chaining operations into reusable workflows.
- Built-in templates and a searchable action library for quickly assembling a graph.
- Expand individual nodes to configure their settings, with undo/redo and autosave.
- Run a pipeline through the shared processing queue with per-file failure isolation and cancellation.

### Queue, history, and automation

- Persistent central queue with configurable concurrency, per-job and per-item cancellation, retry, failure reasons, and interrupted-job recovery.
- Watch folders that wait for stable files, respect subfolder settings, avoid output loops, persist processed-file state, and enqueue ordinary queue jobs.
- SQLite-backed history with search, filters, open/reveal/repeat/compare actions, and retention controls.
- In-app notification centre with unread badge and live progress.
- Local-only processing; no telemetry. An optional GitHub update check is off by default.

### 2.0.0 additions

- **Visual Pipelines** under Converter: chain operations on a pannable node canvas with templates, undo/redo, autosave, batch execution through the shared queue, per-file failure isolation, cancellation, and localized output policies. See [docs/PIPELINES.md](docs/PIPELINES.md).
- **Ten-language runtime localization**: English, German, Spanish, Portuguese (Brazil), Korean, Italian, French, Japanese, Simplified Chinese, and Russian, with a Settings > General > Language selector, bundled flags, native labels, English per-key fallback, CLDR plural forms, and locale-aware formatting. Technical identifiers remain unchanged.
- **Headless `pixelforge` CLI** for conversion, image/video upscaling, OCR, and media tools using the same engines and queue. See [docs/CLI.md](docs/CLI.md).
- **Windows Explorer integration**: submenu and folder command that activate the running app and stage files on the correct page. See [docs/EXPLORER_INTEGRATION.md](docs/EXPLORER_INTEGRATION.md).
- **Optional GitHub update checks** in Settings > About, off by default, with no telemetry and no automatic installation. See [docs/UPDATES.md](docs/UPDATES.md).
- **Inline Watch Folder rule editing**, image/video upscaling rules, persistent processed-file suppression, and safer reconfiguration. See [docs/WATCH_FOLDERS.md](docs/WATCH_FOLDERS.md).
- **MSI installer** alongside the existing Inno Setup EXE and portable ZIP.
- Optional temporal stability for video upscaling, resumable model/runtime downloads, requested-vs-actual provider reporting, copyable job reports, versioned history export/import, first-run onboarding, and automatic llama.cpp runtime upgrades.

### 2.1.0 additions

- **AI Images workspace** with local text-to-image generation through stable-diffusion.cpp: GGUF bundles (for example Z-Image Turbo) and SafeTensors checkpoints (for example SDXL-family models), Create/Edit/Transform/Inpaint/Extend/Reference modes, editable resolution/sampler/scheduler, seed controls, batch and runs, presets, a results gallery, and live step previews during sampling. Hardware-aware runtime selection (AMD: ROCm then Vulkan; NVIDIA: CUDA 12 then Vulkan; Intel: Vulkan) with an explicit backend picker; alternative-backend updates require confirmation and never silently replace the installed backend. See the AI Images panel in the app for the current runtime status and model list.
- **Generation in Pipelines**: the Generate image action is a source step that seeds its own inputs, and the "Generate and upscale images" template is source-first with no Input node. Input nodes remain addable and connectable for hybrid graphs.
- **Fixes**: model downloads failing validation through a mis-resolved validation host (only the bundled cli host is used now, with a gated in-process fallback); ROCm runtime loading (libhipblaslt.dll shim for ROCm's hipblaslt.dll); folder-imported SD bundles binding foreign VAE/encoders; the editor crash on Input deletion and absent-Input chain validation; blank editable AI combo boxes; clipped runtime-panel buttons. Repeat SD model resolves now skip full re-hashes via a size+mtime fingerprint (full SHA-256 verification still runs on first use per session).

## Supported formats

Format support is determined by the bundled engines at runtime. The converter only offers a target when the installed engine reports that it can write it.

| Category | Common outputs |
|---|---|
| Images | PNG, JPEG, WebP, AVIF, TIFF, BMP, GIF, ICO, JPEG XL, TGA, PNM, OpenEXR, HDR, QOI, DDS |
| Audio | MP3, WAV, FLAC, M4A, AAC, OGG, Opus |
| Video | MP4, MKV, MOV, WebM, AVI, animated GIF |
| Documents | PDF, DOCX, ODT, RTF, TXT, HTML, Markdown |
| E-books | EPUB |
| Archives | ZIP, 7Z, TAR, GZ, BZ2, XZ, Zstandard |

See [docs/SUPPORTED_FORMATS.md](docs/SUPPORTED_FORMATS.md) for detailed input/output tables, codec notes, OCR model limits, and archive safety behavior.

## Installation

### Setup installer

1. Download `PixelForge-Setup-2.1.0-x64.exe` from the [v2.0.0 release](https://github.com/JuggyBob/PixelForge/releases/tag/v2.1.0).
2. Run the installer. It installs per user by default to `%LOCALAPPDATA%\Programs\PixelForge`.
3. Start PixelForge from the Start menu. A desktop shortcut is optional.
4. To remove it, use **Settings > Apps > PixelForge > Uninstall**, or the uninstaller in the installation folder.

> Unsigned release: verify the SHA-256 checksum before running the installer.

The installer does not require administrator rights. It includes FFmpeg, Pandoc, Typst, 7-Zip, Zstandard, ImageMagick, ONNX Runtime, the bundled offline helper models, and the required Windows App SDK runtime.

### MSI installer

1. Download `PixelForge-Setup-2.1.0-x64.msi` from the [v2.0.0 release](https://github.com/JuggyBob/PixelForge/releases/tag/v2.1.0).
2. Run the MSI. It installs per user to `%LOCALAPPDATA%\Programs\PixelForge`, does not require administrator rights, and refuses to install while the Inno Setup product is installed. Windows may list it in the machine-wide Add/Remove Programs view while the files remain under the current user.
3. Start PixelForge from the Start menu; remove it via **Settings > Apps > PixelForge > Uninstall**.

The MSI is unsigned for v2.1.0; Windows SmartScreen may warn.

### Portable ZIP

1. Download `PixelForge-Portable-2.1.0-x64.zip`.
2. Extract it to a folder you can write to.
3. Run `PixelForge.exe`.
4. By default, user data lives in `%LOCALAPPDATA%\PixelForge`; set `PIXELFORGE_DATA_DIR` to keep a profile beside the application.

The portable package contains the same runtime engines as the installers. It does not register shortcuts or an uninstaller. The executable inside the ZIP is unsigned for v2.1.0.

### Optional AI models

Real-ESRGAN, SwinIR, SPAN, SCUNet, NAFNet, RIFE, PP-OCRv6 (Small/Medium), and advanced OCR models are **not** included in the base download. Open the shared **AI Models** panel from Settings, Image Upscaler, Video Upscaler, or OCR Documents to install them. Downloads are SHA-256 verified before installation, and advanced OCR runtimes are installed only when needed. The stable-diffusion.cpp runtime for AI Images is likewise a separate, verifiable download from the AI Images panel (ROCm, Vulkan, CUDA 12, or CPU build); your GGUF/SafeTensors image models can live in a folder you choose and import.

## Quick start

### Convert media

1. Open **Converter**.
2. Choose Images, Audio, Video, Documents, E-books, or Archives.
3. Add files, scan a folder, or drop files onto the workspace.
4. Select a target format and review the settings shown for that format.
5. Choose a destination and collision policy.
6. Select **Add all to queue**.

### Upscale an image

1. Open **Image Upscaler**.
2. Add images or scan a folder.
3. Choose a traditional algorithm or an AI model, scale, provider, and tiling options.
4. Add to the queue, then compare input and output in History.

### Generate an image

1. Open **AI Images** and download the stable-diffusion.cpp runtime for your GPU (or pick a build with the Runtime backend selector).
2. Add or import a GGUF or SafeTensors image model (models live in a folder you choose).
3. Write a prompt, set resolution, steps, and sampler/scheduler, then select **Generate image**.
4. Watch live step previews in Results; finished images are verified and added to the gallery and History.

### Create an OCR document

1. Open **OCR Documents**.
2. Add or paste page images and arrange their order.
3. Choose a recognition model and document name.
4. Optionally enable PDF output.
5. Add the job to the queue.

### Automate a folder

1. Open **Watch Folders**.
2. Choose input/output folders, a category, a format, and subfolder behavior.
3. Create the rule. Stable new files are validated and queued automatically.

## System requirements

| Requirement | Minimum | Recommended |
|---|---|---|
| Windows | Windows 10 version 1809 (build 17763) | Windows 11 |
| Architecture | x64 | x64 |
| Memory | 8 GB | 16 GB or more for AI/video work |
| Disk | 1 GB free for the application; additional space for models and outputs | SSD with room for model weights and temporary frames |
| Graphics | DirectX-capable system | DirectML-compatible GPU for AI acceleration; Vulkan GPU for NCNN/llama.cpp |

The self-contained installer and portable package include the .NET runtime and Windows App SDK runtime. No separate developer SDK is needed to run the application. Hardware acceleration depends on the GPU and driver; PixelForge falls back to CPU where supported and reports unavailable encoders instead of pretending they exist.

## Dependencies and AI models

PixelForge uses external engines as separate processes or local libraries:

- **FFmpeg/FFprobe** for audio/video conversion, probing, and media tools.
- **Pandoc** for document conversion and **Typst** for PDF generation.
- **7-Zip** and **Zstandard** for archive creation, extraction, and compression.
- **ImageMagick through Magick.NET** for image decoding, conversion, and processing.
- **ONNX Runtime with DirectML** for image models, PP-OCRv6, and video upscaling.
- **NCNN/Vulkan** for Waifu2x and Real-CUGAN, downloaded with the selected model.
- **llama.cpp/Vulkan** for optional advanced OCR, downloaded when needed.

Bundled offline helper models: u2netp background removal and RNNoise speech denoising. Large AI model weights are optional downloads. Each model's source, license, size, and SHA-256 are recorded in the application's model catalogue and in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Building from source

### Prerequisites

- Windows 10 1809 or later (Windows 11 recommended).
- .NET SDK 10.0.404 or later.
- Windows SDK 10.0.26100.
- Visual Studio 2022/2026 Build Tools with the Windows application development/C++ workload for WinUI native dependencies.
- PowerShell 7.
- Inno Setup 7 only if you want to build the installer; place `ISCC.exe` under `tools\InnoSetup`.

### Restore, build, and test

```powershell
dotnet restore PixelForge.sln
dotnet build PixelForge.sln -c Release -p:Platform=x64
dotnet test tests\PixelForge.Tests.Unit\PixelForge.Tests.Unit.csproj -c Release --no-build
```

Integration and UI tests require the external engines and optional model fixtures. See [docs/BUILDING.md](docs/BUILDING.md).

### Build release packages

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version 2.0.0
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-msi.ps1 -Version 2.0.0
```

Outputs:

```text
artifacts\installer\PixelForge-2.0.0-Setup.exe
artifacts\installer-msi\PixelForge-2.0.0-Setup.msi
artifacts\portable\PixelForge-2.0.0-portable.zip
artifacts\SHA256SUMS.txt
```

The release script publishes a self-contained x64 build, removes development symbols, creates the portable ZIP, builds the per-user installer, and generates SHA-256 checksums. The v2.0.0 assets were built locally and published unsigned; the SignPath staged-build workflow is not used for this release.

## Configuration and data

| Data | Default location |
|---|---|
| Settings, queue database, history, logs, caches | `%LOCALAPPDATA%\PixelForge` |
| Installed application | `%LOCALAPPDATA%\Programs\PixelForge` |
| Default output | `%USERPROFILE%\Pictures\PixelForge Output` (configurable) |
| Downloaded models and runtimes | `%LOCALAPPDATA%\PixelForge\models` and `%LOCALAPPDATA%\PixelForge\runtimes` |

Set `PIXELFORGE_DATA_DIR` to a writable folder to use an isolated profile. PixelForge creates missing directories on first launch.

## Troubleshooting

### The application does not start

Confirm that the package was extracted completely (portable) or reinstalled (setup). Check the latest log under `%LOCALAPPDATA%\PixelForge\logs`. If the window opens but remains empty, update the graphics driver and try again.

### FFmpeg or Pandoc is reported missing

The installer and portable archive include the required engines. A source build needs `scripts\fetch-dependencies.ps1` and the document tools described in [docs/BUILDING.md](docs/BUILDING.md). Verify that the `ffmpeg`, `documents`, and `archives` folders are next to `PixelForge.exe`.

### Hardware encoding is unavailable

PixelForge probes hardware encoders with a short real encode. Encoder availability depends on the GPU, driver, codec, and FFmpeg build. Use a software encoder or update the graphics driver.

### AI model download fails

Check network access and free disk space. Model downloads are explicit and SHA-256 verified. Use **AI Models > Install from file** if the upstream host is unavailable. Advanced OCR requires the llama.cpp runtime; NCNN models require a Vulkan-capable GPU or a working CPU fallback.

### An OCR page needs review

Dense columns, tables with merged cells, seals, handwriting, and decorative layouts can still require manual review. Try a higher PP-OCRv6 tier or an advanced OCR model. OCR does not translate content.

## Privacy and security

All normal processing runs locally. PixelForge does not include telemetry, analytics, or background cloud calls. Network access occurs only for an optional update check you enable in Settings > About (off by default), explicit model/runtime downloads, a required runtime upgrade after an app update, or links you open. The llama.cpp advanced-OCR server binds to loopback for the duration of a job.

PixelForge stores settings, queue state, history, logs, and optional models in its local application-data folder. It does not upload media. See [PRIVACY.md](PRIVACY.md) for the full privacy policy and [SECURITY.md](SECURITY.md) for vulnerability reporting.

## Known limitations

- Windows x64 only in 2.0.0; ARM64 is deferred. macOS and Linux are not supported.
- MSIX is not produced. PixelForge is an unpackaged, self-contained WinUI build; the MSI is an alternative per-user package, not an MSIX.
- Hardware acceleration is not universal; the application reports unavailable providers and falls back to CPU where supported.
- Advanced OCR models and AI upscalers are optional downloads and add significant disk usage.
- OCR is page-level reconstruction, not full document-layout analysis; complex forms and handwriting may need review.
- Video super-resolution uses frame-by-frame AI models; fast motion can show temporal shimmer. Temporal VSR models are not integrated.
- On Windows 11, classic Explorer verbs appear under **Show more options**; a compact-menu `IExplorerCommand` extension requires a packaged app and is not included.
- DRM-protected e-books are refused; PixelForge does not bypass DRM.
- The v2.0.0 assets, including the MSI, are **unsigned**. Windows SmartScreen may warn; verify SHA-256 checksums from `SHA256SUMS.txt`. PixelForge 1.0.0 was also unsigned.

## Code signing policy

Free code signing is provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org). **No PixelForge release published to date is signed.** PixelForge 1.0.0 was unsigned, and v2.0.0 is also published **unsigned**: SignPath enrollment and the GitHub secret/variables are not configured, so no signing request was submitted for v2.0.0. Windows SmartScreen may warn; verify the SHA-256 checksums in `SHA256SUMS.txt` before running any installer. Existing 1.0.0 assets are unchanged.

| Role | Member |
|---|---|
| Author and committer | [JuggyBob](https://github.com/JuggyBob) |
| Reviewer | [JuggyBob](https://github.com/JuggyBob) |
| Approver | [JuggyBob](https://github.com/JuggyBob) |

When SignPath is configured, a future release will be the first signed one: GitHub-hosted runners build the app, SignPath signs `PixelForge.exe`, the installer and portable ZIP are rebuilt around the signed app, the setup EXE is signed, and checksums are generated after signing. Every signing request needs manual approval. The certificate is issued to SignPath Foundation, so Windows will display SignPath Foundation as the publisher. **Do not assume the v2.0.0 assets are signed.** See [CODE_SIGNING.md](CODE_SIGNING.md) and [docs/SIGNPATH.md](docs/SIGNPATH.md).

## Contributing

Contributions are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) for development setup, build/test expectations, branch naming, and pull-request guidance. Participation is governed by [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).

## License

PixelForge is licensed under the **Apache License 2.0**. See [LICENSE](LICENSE) and [NOTICE](NOTICE). Third-party components and optional model weights retain their own licenses; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and the `licenses/` directory.

## Security reporting

Please do not disclose security issues publicly before they are investigated. Use GitHub's private vulnerability reporting on this repository, or open a minimal issue asking for a private contact channel without including exploit details. See [SECURITY.md](SECURITY.md).

## Acknowledgments

PixelForge builds on the work of the FFmpeg, ImageMagick, Magick.NET, Pandoc, Typst, 7-Zip, Zstandard, ONNX Runtime, DirectML, NCNN, llama.cpp, PaddleOCR, Real-ESRGAN, SwinIR, SPAN, SCUNet, NAFNet, RIFE, Waifu2x, Real-CUGAN, and JetBrains Mono projects. Their licenses and source links are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
