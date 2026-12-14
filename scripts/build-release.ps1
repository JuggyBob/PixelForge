param(
    [string]$Version = "2.1.0",
    [ValidateSet("all", "publish", "package")]
    [string]$Stage = "all",
    [string]$SignedAppPath,
    [switch]$AllowUnsigned,
    [switch]$Verify,
    [switch]$SkipInstaller,
    [switch]$SkipPortable
)

$ErrorActionPreference = "Stop"
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be MAJOR.MINOR.PATCH (got '$Version')." }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\PixelForge.Presentation.WinUI\PixelForge.Presentation.WinUI.csproj"
$cliProject = Join-Path $root "src\PixelForge.Cli\PixelForge.Cli.csproj"
$publish = Join-Path $root "artifacts\publish\PixelForge"
$cliPublish = Join-Path $root "artifacts\publish\cli"
$installerDir = Join-Path $root "artifacts\installer"
$portableDir = Join-Path $root "artifacts\portable"
$iscc = Join-Path $root "tools\InnoSetup\ISCC.exe"

# Shared publish assertions, FFmpeg manifest gate, and SHA256SUMS updating
# live in PublishChecks.ps1 so the Inno/portable and MSI channels enforce
# exactly the same payload rules (BPR-07/BPR-10) through one SUMS helper
# (BPR-12).
. (Join-Path $PSScriptRoot "PublishChecks.ps1")

function Assert-SignedExePolicy {
    # Full policy from scripts\verify-signatures.ps1 (BPR-06): Valid status,
    # expected SignPath signer, timestamp countersignature -- plus a
    # FileVersion binding to -Version so a stale signed apphost from an
    # older build cannot be substituted. Always run BEFORE copying.
    param([Parameter(Mandatory = $true)][string]$Path)

    $signature = Get-AuthenticodeSignature -FilePath $Path
    if ($signature.Status -ne "Valid") {
        throw "Signed application signature is not valid ($Path): $($signature.Status) $($signature.StatusMessage)"
    }
    $subject = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { "" }
    if (-not $signature.SignerCertificate -or $subject -notmatch [regex]::Escape("SignPath Foundation")) {
        throw "Signed application has an unexpected signer ($Path): $subject. Expected a signer containing 'SignPath Foundation' (same policy as scripts\verify-signatures.ps1)."
    }
    if (-not $signature.TimeStamperCertificate) {
        throw "Signed application has no timestamp countersignature ($Path). Re-sign with a timestamp (same policy as scripts\verify-signatures.ps1)."
    }
    $fileVersion = (Get-Item $Path).VersionInfo.FileVersion
    $versionParts = if ($fileVersion) { @($fileVersion.Split('.')) } else { @() }
    if ($versionParts.Count -lt 3 -or (($versionParts[0..2] -join '.') -ne $Version)) {
        throw "Signed application FileVersion '$fileVersion' does not bind to -Version $Version ($Path). Sign the apphost built for this version; refusing to substitute a stale signed exe."
    }
}

function Resolve-Iscc {
    if (Test-Path $iscc) { return $iscc }
    $isccCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($isccCommand) { return $isccCommand.Source }
    return $null
}

if ($Verify) {
    # BPR-12: re-hash every artefact named in artifacts\SHA256SUMS.txt and
    # fail on any missing file or hash mismatch. Read-only: runs before any
    # build/packaging work and deletes nothing.
    $verifySumsPath = Join-Path $root "artifacts\SHA256SUMS.txt"
    if (-not (Test-Path $verifySumsPath)) {
        throw "Checksum file not found: $verifySumsPath. Run a package build first."
    }
    $verifyLines = @(Get-Content $verifySumsPath | Where-Object { $_.Trim() -ne "" })
    if ($verifyLines.Count -eq 0) {
        throw "Checksum file is empty: $verifySumsPath"
    }
    $verifyFailures = @()
    foreach ($verifyLine in $verifyLines) {
        if ($verifyLine -notmatch '^([0-9a-fA-F]{64})\s+(.+)$') {
            $verifyFailures += "Malformed SHA256SUMS line: $verifyLine"
            continue
        }
        $expectedHash = $Matches[1].ToLowerInvariant()
        $artefactName = $Matches[2].Trim()
        $foundArtefact = Get-ChildItem (Join-Path $root "artifacts") -Recurse -File -Filter $artefactName -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $foundArtefact) {
            $verifyFailures += "Missing artefact for checksum entry: $artefactName"
            continue
        }
        $actualHash = Get-Sha256 $foundArtefact.FullName
        if ($actualHash -ne $expectedHash) {
            $verifyFailures += "Checksum mismatch for $artefactName ($($foundArtefact.FullName)): expected $expectedHash, got $actualHash"
        } else {
            Write-Host "PASS  $artefactName" -ForegroundColor Green
        }
    }
    if ($verifyFailures.Count -gt 0) {
        $verifyFailures | ForEach-Object { Write-Host "FAIL  $_" -ForegroundColor Red }
        throw "Artefact checksum verification failed with $($verifyFailures.Count) issue(s) against $verifySumsPath."
    }
    Write-Host "All artefacts match $verifySumsPath." -ForegroundColor Green
    return
}

Write-Host "PixelForge release $Version (stage: $Stage)" -ForegroundColor Cyan
Write-Host "Repository: $root"

$running = Get-Process -Name PixelForge -ErrorAction SilentlyContinue
if ($running) {
    throw "PixelForge is already running (PID(s): $($running.Id -join ', ')). Close PixelForge first, then re-run the release build. The build does not stop running instances, to avoid losing unsaved work."
}

# BPR-05/BPR-06: validate every packaging prerequisite BEFORE any output
# directory is wiped (publish wipe below, installer/portable wipes in the
# package stage), so a failed run cannot destroy the last good artefacts.
$isccResolved = $null
if ($Stage -in @("all", "package") -and -not $SkipInstaller) {
    $isccResolved = Resolve-Iscc
    if (-not $isccResolved) {
        throw "Inno Setup 7 compiler not found (looked for $iscc and ISCC.exe on PATH). Install Inno Setup or place ISCC.exe under tools\InnoSetup, or pass -SkipInstaller. Checked before any output was deleted."
    }
}

if ($SignedAppPath) {
    if (-not (Test-Path $SignedAppPath)) {
        throw "Signed application not found at $SignedAppPath. Nothing was deleted."
    }
    Assert-SignedExePolicy $SignedAppPath
    Write-Host "Signed application validated: $SignedAppPath" -ForegroundColor Green
}

if ($Stage -in @("all", "package") -and -not $SignedAppPath -and -not $AllowUnsigned) {
    throw "Refusing to build an unsigned release package. Pass -AllowUnsigned to acknowledge the unsigned internal policy, or pass -SignedAppPath with a SignPath-signed PixelForge.exe built for -Version $Version. Nothing was deleted."
}

if ($Stage -in @("all", "package") -and -not $SignedAppPath) {
    Write-Host "================================================================================" -ForegroundColor Yellow
    Write-Host "UNSIGNED RELEASE: -AllowUnsigned was passed and no -SignedAppPath was given." -ForegroundColor Yellow
    Write-Host "PixelForge.exe, the CLI, the Inno installer and the MSI will be UNSIGNED." -ForegroundColor Yellow
    Write-Host "SmartScreen/AV warnings are expected. There is no SignPath authorization for this policy." -ForegroundColor Yellow
    Write-Host "================================================================================" -ForegroundColor Yellow
}

$releaseBinPath = $null

if ($Stage -in @("all", "publish")) {
    $payloadSources = @(
        "third_party\ffmpeg\bin\ffmpeg.exe",
        "third_party\ffmpeg\bin\ffprobe.exe",
        "third_party\fonts\JetBrainsMono\JetBrainsMono-Regular.ttf",
        "third_party\documents\pandoc\pandoc.exe",
        "third_party\documents\typst\typst.exe",
        "third_party\archives\7z.exe",
        "third_party\archives\zstd.exe",
        "third_party\audio\rnnoise\std.rnnn",
        "third_party\models\segmentation\u2netp.onnx"
    )
    $missingPayload = $payloadSources | Where-Object { -not (Test-Path (Join-Path $root $_)) }
    if ($missingPayload) {
        throw "Release payload sources are missing: $($missingPayload -join '; '). Run scripts\fetch-dependencies.ps1 first, then re-run the release build."
    }
    # BPR-11 residual: pin the bundled segmentation model at preflight. The
    # pin source is the git-tracked model: third_party\models\segmentation\
    # u2netp.onnx and third_party\downloads\u2netp.onnx are both tracked and
    # byte-identical; publish output is re-checked against the same pin in
    # Assert-PublishOutput (scripts\PublishChecks.ps1).
    $segmentationSource = Join-Path $root "third_party\models\segmentation\u2netp.onnx"
    $expectedSegmentationSha256 = "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8"
    $actualSegmentationSha256 = Get-Sha256 $segmentationSource
    if ($actualSegmentationSha256 -ne $expectedSegmentationSha256) {
        throw "Bundled segmentation model $segmentationSource failed pinned SHA-256 verification (expected $expectedSegmentationSha256, got $actualSegmentationSha256). Restore the git-tracked copy or copy third_party\downloads\u2netp.onnx, then re-run."
    }
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    New-Item -ItemType Directory -Path (Split-Path $publish) -Force | Out-Null

    Write-Host "Publishing self-contained x64 build..." -ForegroundColor Cyan
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:Platform=x64 `
        -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false `
        -p:PublishReadyToRun=true `
        -p:Version=$Version -p:AssemblyVersion="$Version.0" -p:FileVersion="$Version.0" -p:InformationalVersion="$Version" `
        -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    Write-Host "Publishing headless CLI..." -ForegroundColor Cyan
    if (Test-Path $cliPublish) { Remove-Item $cliPublish -Recurse -Force }
    dotnet publish $cliProject -c Release -r win-x64 --self-contained true -p:Platform=x64 `
        -p:PublishSingleFile=true -p:PublishTrimmed=false -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$Version `
        -p:AssemblyVersion="$Version.0" -p:FileVersion="$Version.0" -p:InformationalVersion="$Version" `
        -o $cliPublish
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed with exit code $LASTEXITCODE." }
    $cliExe = Join-Path $cliPublish "pixelforge.exe"
    if (-not (Test-Path $cliExe)) { throw "CLI publish did not produce pixelforge.exe." }
    $cliDir = Join-Path $publish "cli"
    New-Item -ItemType Directory -Force -Path $cliDir | Out-Null
    Get-ChildItem $cliPublish -File | Where-Object { $_.Extension -notin '.pdb', '.lib' } |
        Copy-Item -Destination $cliDir -Force
    # OCR dictionaries: the OCR project's None items (Resources\**) are not
    # reliably emitted as a loose Resources\ folder by the single-file CLI
    # publish, so do not depend on that layout. Copy the dictionaries
    # explicitly under ocr\ (LinkBase="ocr" in PixelForge.Engines.OCR.csproj;
    # the GUI likewise links them to ocr\). The runtime looks in
    # <base>\ocr\<dictionary> for both the GUI (publish root) and the CLI
    # (publish\cli), so place them at both ocr\ locations.
    $ocrResources = Join-Path $root "src\PixelForge.Engines.OCR\Resources"
    foreach ($ocrDir in @((Join-Path $publish "ocr"), (Join-Path $cliDir "ocr"))) {
        New-Item -ItemType Directory -Force -Path $ocrDir | Out-Null
        Copy-Item (Join-Path $ocrResources "*") $ocrDir -Force
    }
    Remove-Item $cliPublish -Recurse -Force

    # WinUI-generated XAML resources (BPR-16). The csproj
    # CopyWinUIXamlResourcesToPublish target (AfterTargets=Publish) already
    # copies .xbf/.pri from its output directory to the publish dir; repeat
    # that copy from the DERIVED build-output directory (newest
    # PixelForge.pri under bin\x64\Release, no hardcoded TFM segment) so
    # packaging stays resilient to SDK publish changes, then
    # Assert-PublishOutput below requires bin-vs-publish .xbf set equality.
    $releaseBinPath = Resolve-ReleaseBinPath $root
    if ($releaseBinPath) {
        $priSourcePath = Join-Path $releaseBinPath "PixelForge.pri"
        if (Test-Path $priSourcePath) {
            Copy-Item $priSourcePath (Join-Path $publish "PixelForge.pri") -Force
        }
        Get-ChildItem $releaseBinPath -Recurse -Filter *.xbf -File | ForEach-Object {
            $relative = $_.FullName.Substring($releaseBinPath.Length + 1)
            $destination = Join-Path $publish $relative
            New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
            Copy-Item $_.FullName $destination -Force
        }
    } else {
        Write-Warning "Could not derive the WinUI build-output directory (no PixelForge.pri under src\PixelForge.Presentation.WinUI\bin\x64\Release); relying on the csproj AfterTargets=Publish copy and the fallback .xbf assertion."
    }

    # Debug symbols and import libraries are not useful in the installed application.
    Get-ChildItem $publish -Recurse -File | Where-Object { $_.Extension -in '.pdb', '.lib' } | Remove-Item -Force -ErrorAction SilentlyContinue

    Copy-Item (Join-Path $root "LICENSE") (Join-Path $publish "LICENSE.txt") -Force
    Copy-Item (Join-Path $root "NOTICE") (Join-Path $publish "NOTICE.txt") -Force
    Copy-Item (Join-Path $root "THIRD_PARTY_NOTICES.md") (Join-Path $publish "THIRD_PARTY_NOTICES.md") -Force
    Copy-Item (Join-Path $root "docs\THIRD-PARTY-NOTICES.md") (Join-Path $publish "THIRD-PARTY-NOTICES.md") -Force
    if (Test-Path (Join-Path $root "licenses")) {
        New-Item -ItemType Directory -Path (Join-Path $publish "licenses") -Force | Out-Null
        Copy-Item (Join-Path $root "licenses\*") (Join-Path $publish "licenses") -Recurse -Force
    }

    Assert-PublishOutput $publish -Root $root -ReleaseBinPath $releaseBinPath

    if ($SignedAppPath) {
        # BPR-06: never silently ignore -SignedAppPath in the publish stage.
        # Re-validate immediately before copying, then run the standalone
        # verifier policy against the substituted apphost.
        Assert-SignedExePolicy $SignedAppPath
        Copy-Item $SignedAppPath (Join-Path $publish "PixelForge.exe") -Force
        & (Join-Path $PSScriptRoot "verify-signatures.ps1") -Path (Join-Path $publish "PixelForge.exe")
        Write-Host "Applied signed application to publish output: $SignedAppPath" -ForegroundColor Green
    }

    $files = Get-ChildItem $publish -Recurse -File
    $sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 1)
    Write-Host ("Published {0:N0} files ({1} MB)." -f $files.Count, $sizeMb) -ForegroundColor Green
} else {
    Write-Host "Skipping publish stage; using existing publish output." -ForegroundColor Yellow
}

if ($Stage -in @("all", "package")) {

    if (-not (Test-Path $publish)) {
        throw "Publish output not found at $publish. Run the publish stage first."
    }

    # Gates run before anything is wiped or substituted (BPR-05/BPR-06):
    # ISCC existence, the unsigned opt-in, and the signed-exe policy were
    # already validated before the publish wipe; here the payload gates run
    # before the signed copy and before the installer/portable wipes.
    $releaseBinPath = Resolve-ReleaseBinPath $root
    Assert-PublishOutput $publish -Root $root -ReleaseBinPath $releaseBinPath

    $binManifestPath = Join-Path $root "third_party\ffmpeg\bin-manifest.json"
    # Ship the manifest beside the payload so the packaged app can
    # hash-verify bundled FFmpeg at runtime (X-11); Assert-FfmpegPayload
    # deliberately tolerates this one non-manifest file.
    if (Test-Path $binManifestPath) { Copy-Item $binManifestPath (Join-Path $publish "ffmpeg\bin-manifest.json") -Force }
    Assert-FfmpegPayload $publish $binManifestPath

    if ($SignedAppPath) {
        Assert-SignedExePolicy $SignedAppPath
        Copy-Item $SignedAppPath (Join-Path $publish "PixelForge.exe") -Force
        # BPR-06: the package stage runs the standalone verifier policy
        # whenever a signed artefact is substituted into the package.
        & (Join-Path $PSScriptRoot "verify-signatures.ps1") -Path (Join-Path $publish "PixelForge.exe")
        Write-Host "Using signed application: $SignedAppPath" -ForegroundColor Green
    }

    foreach ($dir in @($installerDir, $portableDir)) {
        if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    }
    New-Item -ItemType Directory -Path $installerDir -Force | Out-Null
    New-Item -ItemType Directory -Path $portableDir -Force | Out-Null

    $ffmpegManifestPath = Join-Path $root "artifacts\ffmpeg-manifest.txt"
    $ffmpegManifestLines = @(
        "PixelForge $Version FFmpeg payload (from publish output)",
        ("Generated: " + (Get-Date).ToUniversalTime().ToString("o")),
        ""
    )
    $ffmpegManifestLines += Get-ChildItem (Join-Path $publish "ffmpeg") -File | Sort-Object Name | ForEach-Object { "$(Get-Sha256 $_.FullName)  $($_.Name)  $($_.Length)" }
    $ffmpegManifestLines | Set-Content $ffmpegManifestPath -Encoding ascii
    Write-Host "FFmpeg payload manifest: $ffmpegManifestPath" -ForegroundColor Green

    $artifacts = @()
    $installerPath = Join-Path $installerDir "PixelForge-$Version-Setup.exe"

    if (-not $SkipPortable) {
        Write-Host "Creating portable ZIP..." -ForegroundColor Cyan
        $zip = Join-Path $portableDir "PixelForge-$Version-portable.zip"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $artifacts += $zip
        Write-Host ("Portable ZIP: {0} ({1:N1} MB)" -f $zip, ((Get-Item $zip).Length / 1MB)) -ForegroundColor Green
    }

    if (-not $SkipInstaller) {
        $iscc = $isccResolved
        Write-Host "Building per-user installer..." -ForegroundColor Cyan
        & $iscc "/DAppVersion=$Version" (Join-Path $root "packaging\PixelForge.iss")
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
        if (-not (Test-Path $installerPath)) { throw "Installer was not produced at $installerPath." }
        $artifacts += $installerPath
        Write-Host ("Installer: {0} ({1:N1} MB)" -f $installerPath, ((Get-Item $installerPath).Length / 1MB)) -ForegroundColor Green
    }

    if ($artifacts.Count -gt 0) {
        $checksums = Join-Path $root "artifacts\SHA256SUMS.txt"
        Update-Sha256Sums -SumsPath $checksums -ArtifactPath $artifacts
        Write-Host "Checksums updated in $checksums (lines for other channels, e.g. the MSI, are preserved; verify with -Verify)" -ForegroundColor Green
    } else {
        $checksums = Join-Path $root "artifacts\SHA256SUMS.txt"
        if (Test-Path $checksums) {
            Remove-Item $checksums -Force
            Write-Warning "No packages were built (-SkipInstaller and -SkipPortable); deleted stale $checksums so it cannot describe missing artefacts."
        } else {
            Write-Warning "No packages were requested; no checksums were written."
        }
    }

    Write-Host "Release packaging complete." -ForegroundColor Cyan
} else {
    Write-Host "Publish stage complete; no packages created." -ForegroundColor Cyan
}
