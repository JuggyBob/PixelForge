# PixelForge 2.1.0

PixelForge is a local Windows studio for converting, processing, upscaling, and
OCR-ing media. It runs on your PC; no account or cloud upload is required.
2.1.0 adds local AI image generation through stable-diffusion.cpp, hardware-aware
runtime selection (ROCm/Vulkan/CUDA 12/CPU), generation steps and source-first
templates in Pipelines, and the December full-codebase hardening pass.

> **Unsigned release.** The v2.1.0 assets are not code-signed. Windows
> SmartScreen may show a warning. Verify the SHA-256 checksums below before
> running any installer. PixelForge 2.0.0 was also unsigned; SignPath signing
> is not yet configured. See [CODE_SIGNING.md](../CODE_SIGNING.md).

## Downloads

| Asset | Download |
|---|---|
| Inno Setup installer (per user, x64) | [PixelForge-Setup-2.1.0-x64.exe](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Setup-2.1.0-x64.exe) |
| MSI installer (per user, x64) | [PixelForge-Setup-2.1.0-x64.msi](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Setup-2.1.0-x64.msi) |
| Portable ZIP | [PixelForge-Portable-2.1.0-x64.zip](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/PixelForge-Portable-2.1.0-x64.zip) |
| Checksums | [SHA256SUMS.txt](https://github.com/JuggyBob/PixelForge/releases/download/v2.1.0/SHA256SUMS.txt) |

Final asset sizes and SHA-256 values:

| Asset | Size | SHA-256 |
|---|---|---|
| `PixelForge-Setup-2.1.0-x64.exe` | 212.4 MB | `f62ef6fa9c88dbb7517719def3b503fb4ffc3cb8f145114cdba29d37fde744a0` |
| `PixelForge-Setup-2.1.0-x64.msi` | 272.7 MB | `bbae40112157506dffbde360a48ca7c666a42e87c3a902ccf01f6445084f0f41` |
| `PixelForge-Portable-2.1.0-x64.zip` | 323.3 MB | `12edc65cf5ac7e9f835733baabb6fd947afec888a01d2ca4953cbcb161f3119a` |

## What's new

- **AI Images workspace with local text-to-image generation** through a downloadable stable-diffusion.cpp runtime: GGUF bundles (for example Z-Image Turbo) and SafeTensors checkpoints (for example SDXL-family models), Create/Edit/Transform/Inpaint/Extend/Reference modes, editable resolution/sampler/scheduler, seed controls, batch and runs, presets, a results gallery with copy and send-to-upscaler actions, and live step previews during sampling.
- **Hardware-aware runtime selection** (AMD: ROCm then Vulkan then CPU; NVIDIA: CUDA 12 then Vulkan then CPU; Intel: Vulkan then CPU) with an explicit backend picker in the AI Images panel and Settings. ROCm builds are supported on AMD hardware with automatic HIP library compatibility handling. Alternative-backend updates require confirmation and never silently replace the installed backend.
- **Generation in Pipelines**: the Generate image action seeds its own inputs, and the "Generate and upscale images" template is source-first (Generate, AI upscale, Output). Input nodes remain addable for hybrid graphs.
- The first-run onboarding tour now includes an AI Images step (11 steps total).

## Hardening and fixes

2.1.0 carries the December full-codebase audit pass: 273 findings catalogued across all subsystems, with all 30 High-severity issues fixed plus the highest-impact Mediums and follow-up residuals. Highlights for existing features:

- Model validation now runs in a subprocess host so a hostile or corrupt ONNX file cannot crash the app while being vetted; downloads remain SHA-256 verified before installation.
- Video upscaling streams frames with correct per-frame timestamps instead of assuming constant frame timing.
- Archive extraction rejects malicious tar links and fails closed over inspection caps; settings and watch-folder state decode strictly instead of silently defaulting on corruption.
- Runtime and model downloads verify against full-payload integrity manifests, and the release pipeline checks pinned hashes before packaging.

## Changed

- FFmpeg updated to the 9.1 build (the previous dated autobuild expired upstream).
- Repeat image generations start faster: model verification is cached per app session instead of re-reading multi-GB bundles before every generation (full SHA-256 verification still runs on first use).

## Verification

```powershell
Get-FileHash .\PixelForge-Setup-2.1.0-x64.exe -Algorithm SHA256
Get-FileHash .\PixelForge-Setup-2.1.0-x64.msi -Algorithm SHA256
Get-FileHash .\PixelForge-Portable-2.1.0-x64.zip -Algorithm SHA256
```

Compare the results with `SHA256SUMS.txt`. These assets are not signed, so `Get-AuthenticodeSignature` reports `NotSigned`, which is expected for this release.

## Links

- [README](https://github.com/JuggyBob/PixelForge/blob/main/README.md)
- [Changelog](https://github.com/JuggyBob/PixelForge/blob/main/CHANGELOG.md)
- [Code signing policy](https://github.com/JuggyBob/PixelForge/blob/main/CODE_SIGNING.md)
- [Build and test](https://github.com/JuggyBob/PixelForge/blob/main/docs/BUILDING.md)
- [Update checking](https://github.com/JuggyBob/PixelForge/blob/main/docs/UPDATES.md)