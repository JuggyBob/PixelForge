# Shared payload checks for the release packaging scripts.
#
# Dot-sourced by scripts\build-release.ps1 and scripts\build-msi.ps1 so the
# Inno/portable and MSI channels enforce exactly the same publish-output
# rules (BPR-07 / BPR-10 residuals) and update artifacts\SHA256SUMS.txt
# through one append/update helper (BPR-12 residual). Keep this file as the
# single source for these functions; do not copy them back into the callers.

function Get-Sha256 {
    param([Parameter(Mandatory = $true)][string]$Path)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            return ([System.BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant()
        } finally {
            $stream.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
}

function Update-Sha256Sums {
    # Append/update one "<hash>  <filename>" line per artefact in $ArtifactPath.
    # Existing lines for other artefacts (e.g. the MSI line written by
    # build-msi.ps1) are preserved, so run order cannot drop a channel.
    param(
        [Parameter(Mandatory = $true)][string]$SumsPath,
        [Parameter(Mandatory = $true)][string[]]$ArtifactPath
    )

    # BPR-R05: the SUMS parent directory may not exist yet when a custom
    # output directory outside artifacts\ is used; create it before writing.
    $sumsDir = Split-Path -Parent $SumsPath
    if ($sumsDir -and -not (Test-Path $sumsDir)) {
        New-Item -ItemType Directory -Path $sumsDir -Force | Out-Null
    }

    $names = @($ArtifactPath | ForEach-Object { [System.IO.Path]::GetFileName($_) })
    $existing = @()
    if (Test-Path $SumsPath) {
        $existing = @(Get-Content $SumsPath | Where-Object {
            $line = $_
            -not ($names | Where-Object { $line -match ("\s" + [regex]::Escape($_) + "$") })
        })
    }

    $lines = @($existing)
    foreach ($file in $ArtifactPath) {
        $lines += "$(Get-Sha256 $file)  $([System.IO.Path]::GetFileName($file))"
    }

    # Write atomically: a half-written SUMS file must never be left behind.
    $tempSums = "$SumsPath.tmp$PID"
    $lines | Set-Content $tempSums -Encoding ascii
    Move-Item $tempSums $SumsPath -Force
}

function Resolve-ReleaseBinPath {
    # BPR-16: derive the WinUI build-output directory from the newest
    # PixelForge.pri under bin\x64\Release instead of reconstructing a
    # hardcoded TFM path segment in the release script. The x64\Release
    # segments are the platform/configuration of the publish invocation
    # (-p:Platform=x64 -c Release); the TFM/RID segments below them are
    # discovered, never spelled out. Returns $null when no build output
    # exists (e.g. -Stage package on a clean tree).
    param([Parameter(Mandatory = $true)][string]$Root)

    $winuiReleaseBin = Join-Path $Root "src\PixelForge.Presentation.WinUI\bin\x64\Release"
    if (-not (Test-Path $winuiReleaseBin)) { return $null }

    $pri = Get-ChildItem $winuiReleaseBin -Recurse -Filter "PixelForge.pri" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $pri) { return $null }

    return $pri.Directory.FullName
}

function Assert-PublishOutput {
    param(
        [Parameter(Mandatory = $true)][string]$PublishPath,
        [string]$Root,
        [string]$ReleaseBinPath
    )

    $PublishPath = $PublishPath.TrimEnd([char]92, [char]47)

    # Core files that are bundled by name. Pattern-bundled payloads (FFmpeg
    # DLLs, archives siblings, every OCR resource, every font face, every
    # .xbf) are asserted by pattern/set below (BPR-10 residual), because a
    # name list silently misses siblings the csproj globs actually ship.
    $required = @(
        "PixelForge.exe",
        "cli\pixelforge.exe",
        "PixelForge.dll",
        "PixelForge.pri",
        "THIRD-PARTY-NOTICES.md",
        "THIRD_PARTY_NOTICES.md",
        "LICENSE.txt",
        "NOTICE.txt",
        "ffmpeg\ffmpeg.exe",
        "ffmpeg\ffprobe.exe",
        "ffmpeg\LICENSE.txt",
        "documents\pandoc\pandoc.exe",
        "documents\typst\typst.exe",
        "archives\7z.exe",
        "archives\zstd.exe",
        "archives\7z.dll",
        "archives\7za.exe",
        "archives\7za.dll",
        "archives\7zxa.dll",
        "audio\rnnoise\std.rnnn",
        "models\segmentation\u2netp.onnx",
        "licenses\JetBrainsMono-OFL.txt",
        "Assets\Fonts\JetBrainsMono-Regular.ttf",
        "Assets\Fonts\JetBrainsMono-Bold.ttf",
        "Assets\Fonts\JetBrainsMono-Italic.ttf",
        "Assets\Fonts\JetBrainsMono-BoldItalic.ttf"
    )
    foreach ($relative in $required) {
        if (-not (Test-Path (Join-Path $PublishPath $relative))) {
            throw "Publish output is missing required file: $relative"
        }
    }

    # Shared FFmpeg: the exe pair alone is not enough, the loader needs the
    # DLL set that fetch-dependencies.ps1 installs from the pinned zip.
    $ffmpegDlls = @(Get-ChildItem (Join-Path $PublishPath "ffmpeg") -Filter "*.dll" -File -ErrorAction SilentlyContinue)
    if ($ffmpegDlls.Count -eq 0) {
        throw "Publish output is missing required FFmpeg DLLs: ffmpeg\*.dll (none found)."
    }

    # OCR: every resource under src\PixelForge.Engines.OCR\Resources (all
    # dictionary tiers plus PaddleOCR-LICENSE.txt) must be present at both
    # ocr\ locations the GUI and CLI look in. The explicit list is only a
    # fallback for when the source tree is unavailable.
    $ocrExpected = @(
        "ppocrv6_small_dict.txt",
        "ppocrv6_medium_dict.txt",
        "ppocrv6_tiny_dict.txt",
        "PaddleOCR-LICENSE.txt"
    )
    if ($Root) {
        $ocrSourceDir = Join-Path $Root "src\PixelForge.Engines.OCR\Resources"
        if (Test-Path $ocrSourceDir) {
            $fromSource = @(Get-ChildItem $ocrSourceDir -File | Select-Object -ExpandProperty Name)
            if ($fromSource.Count -gt 0) { $ocrExpected = $fromSource }
        }
    }
    foreach ($ocrName in $ocrExpected) {
        foreach ($relative in @("ocr\$ocrName", "cli\ocr\$ocrName")) {
            if (-not (Test-Path (Join-Path $PublishPath $relative))) {
                throw "Publish output is missing required OCR resource: $relative"
            }
        }
    }

    # Bundled segmentation model: pinned SHA-256. The pin source is the
    # git-tracked model itself: third_party\models\segmentation\u2netp.onnx
    # and third_party\downloads\u2netp.onnx are both tracked and were
    # verified byte-identical (same SHA-256) before this pin was recorded.
    $segmentationPublish = Join-Path $PublishPath "models\segmentation\u2netp.onnx"
    $expectedSegmentationSha256 = "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8"
    $actualSegmentationSha256 = Get-Sha256 $segmentationPublish
    if ($actualSegmentationSha256 -ne $expectedSegmentationSha256) {
        throw "Bundled segmentation model models\segmentation\u2netp.onnx failed pinned SHA-256 verification (expected $expectedSegmentationSha256, got $actualSegmentationSha256). Restore the git-tracked copy (git checkout -- third_party\models\segmentation\u2netp.onnx) or copy third_party\downloads\u2netp.onnx, then re-publish."
    }

    # WinUI XAML resources (BPR-10/BPR-16): when the build-output directory
    # can be derived, require bin-vs-publish .xbf set equality so a new page
    # whose .xbf failed the copy chain cannot slip through. The .pri file
    # itself is in the required list above.
    $binXbfRoot = $null
    if ($ReleaseBinPath -and (Test-Path $ReleaseBinPath)) {
        $binXbfRoot = $ReleaseBinPath.TrimEnd([char]92, [char]47)
    }
    if ($binXbfRoot) {
        $binXbf = @(Get-ChildItem $binXbfRoot -Recurse -Filter "*.xbf" -File | ForEach-Object {
            $_.FullName.Substring($binXbfRoot.Length + 1)
        })
        $publishXbf = @(Get-ChildItem $PublishPath -Recurse -Filter "*.xbf" -File | ForEach-Object {
            $_.FullName.Substring($PublishPath.Length + 1)
        })
        $missingXbf = @($binXbf | Where-Object { $_ -notin $publishXbf })
        if ($missingXbf) {
            throw "Publish output is missing WinUI .xbf resources present in build output ($binXbfRoot): $($missingXbf -join '; '). Re-run the publish stage."
        }
        $extraXbf = @($publishXbf | Where-Object { $_ -notin $binXbf })
        if ($extraXbf) {
            throw "Publish output contains .xbf resources not present in build output ($binXbfRoot): $($extraXbf -join '; '). This usually means a stale publish tree; re-run the publish stage."
        }
    } else {
        # Fallback only when the build output cannot be derived (for
        # example -Stage package on a tree whose bin output was cleaned):
        # explicit snapshot list. Prefer the derived comparison above; if
        # you add a XAML page, update this list or (better) publish first
        # so the derived path is taken.
        $fallbackXbf = @(
            "App.xbf",
            "Views\ShellPage.xbf",
            "Views\ConverterPage.xbf",
            "Views\PipelinesPage.xbf",
            "Views\ToolsPage.xbf",
            "Views\WatchFoldersPage.xbf",
            "Controls\FormatPicker.xbf",
            "Controls\PipelineCanvas.xbf",
            "Controls\PipelineNodeControl.xbf",
            "Themes\Styles.xbf"
        )
        foreach ($relative in $fallbackXbf) {
            if (-not (Test-Path (Join-Path $PublishPath $relative))) {
                throw "Publish output is missing required file: $relative"
            }
        }
    }
}

function Assert-FfmpegPayload {
    param(
        [Parameter(Mandatory = $true)][string]$PublishPath,
        [Parameter(Mandatory = $true)][string]$BinManifestPath
    )

    if (-not (Test-Path $BinManifestPath)) {
        throw "FFmpeg payload is unverified (no third_party\ffmpeg\bin-manifest.json). Run scripts\fetch-dependencies.ps1 -Force to install the pinned FFmpeg build, then re-run this release build."
    }
    $binManifest = Get-Content $BinManifestPath -Raw | ConvertFrom-Json
    if (-not $binManifest.files) {
        throw "FFmpeg bin-manifest.json at $BinManifestPath lists no files; refusing to trust the FFmpeg payload. Re-run scripts\fetch-dependencies.ps1 -Force."
    }

    # Anchor the manifest to the pinned upstream zip (BPR-R01): a manifest
    # whose zipSha256 is missing or different does not describe the pinned
    # build, whatever its file list says.
    $pinnedFfmpegZipSha256 = "F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48"
    if (-not $binManifest.zipSha256 -or $binManifest.zipSha256.ToUpperInvariant() -ne $pinnedFfmpegZipSha256) {
        throw "FFmpeg bin-manifest.json zipSha256 ($($binManifest.zipSha256)) does not match the pinned FFmpeg zip SHA-256 ($pinnedFfmpegZipSha256); refusing to trust the payload. Re-run scripts\fetch-dependencies.ps1 -Force."
    }

    $manifestNames = @($binManifest.files | ForEach-Object { [string]$_.name })

    $ffmpegDir = Join-Path $PublishPath "ffmpeg"
    if (-not (Test-Path $ffmpegDir)) {
        throw "FFmpeg payload directory is missing from publish output: $ffmpegDir"
    }

    foreach ($manifestEntry in $binManifest.files) {
        $payloadFile = Join-Path $ffmpegDir $manifestEntry.name
        if (-not (Test-Path $payloadFile)) {
            throw "FFmpeg payload file listed in bin-manifest.json is missing from publish output: $($manifestEntry.name)"
        }
        $actualHash = Get-Sha256 $payloadFile
        if ($actualHash -ne $manifestEntry.sha256.ToLowerInvariant()) {
            throw "FFmpeg payload file $($manifestEntry.name) does not match bin-manifest.json (expected $($manifestEntry.sha256), got $actualHash). Re-run fetch-dependencies.ps1 -Force and re-publish."
        }
    }

    # Set equality, not just manifest -> publish: publish extras (stale or
    # planted DLLs swept in via the third_party\ffmpeg\bin\** publish
    # content) reject the package. LICENSE.txt is the one deliberate
    # non-manifest file under ffmpeg\ (copied from
    # third_party\ffmpeg\LICENSE.txt; required by Assert-PublishOutput).
    $publishRelative = @(Get-ChildItem $ffmpegDir -Recurse -File | ForEach-Object {
        $_.FullName.Substring($ffmpegDir.Length + 1)
    })
    $extras = @($publishRelative | Where-Object { $_ -notin $manifestNames -and $_ -ne "LICENSE.txt" -and $_ -ne "bin-manifest.json" })
    if ($extras) {
        throw "FFmpeg publish output contains files not listed in bin-manifest.json: $($extras -join '; '). Re-run scripts\fetch-dependencies.ps1 -Force, remove stale files from third_party\ffmpeg\bin, and re-publish."
    }
    $missing = @($manifestNames | Where-Object { $_ -notin $publishRelative })
    if ($missing) {
        throw "FFmpeg publish output is missing files listed in bin-manifest.json: $($missing -join '; ')"
    }
}