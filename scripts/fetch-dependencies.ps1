param(
    [switch]$SkipModels,
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$ffmpegRoot = Join-Path $root "third_party\ffmpeg"
$ffmpegZip = Join-Path $ffmpegRoot "ffmpeg-lgpl-shared.zip"
$ffmpegBin = Join-Path $ffmpegRoot "bin"
$fontZip = Join-Path $root "third_party\fonts\JetBrainsMono-2.304.zip"
$fontTarget = Join-Path $root "third_party\fonts\JetBrainsMono"
$pandocRoot = Join-Path $root "third_party\documents\pandoc"
$typstRoot = Join-Path $root "third_party\documents\typst"
$modelTarget = Join-Path $root "third_party\models\downloads"
$archivesRoot = Join-Path $root "third_party\archives"
$rnnoiseRoot = Join-Path $root "third_party\audio\rnnoise"
$downloadsRoot = Join-Path $root "third_party\downloads"

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Download([string]$url, [string]$destination, [string]$sha256) {
    Write-Host "Downloading $url" -ForegroundColor Cyan
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $destination -TimeoutSec 600
    if ($sha256) {
        $actual = (Get-FileHash $destination -Algorithm SHA256).Hash
        if ($actual -ne $sha256.ToUpperInvariant()) {
            throw "SHA-256 mismatch for $destination. Expected $sha256, got $actual."
        }
    }
}

function Get-Sha256Hex([string]$path) {
    return (Get-FileHash $path -Algorithm SHA256).Hash
}

function Assert-Sha256Hex([string]$path, [string]$expected, [string]$what) {
    $actual = Get-Sha256Hex $path
    if ($actual -ne $expected.ToUpperInvariant()) {
        throw "$what SHA-256 mismatch for $path. Expected $expected, got $actual."
    }
}

function Test-Sha256Hex([string]$path, [string]$expected) {
    if (-not (Test-Path $path)) { return $false }
    return ((Get-Sha256Hex $path) -eq $expected.ToUpperInvariant())
}

if ($Force -or -not (Test-Path (Join-Path $ffmpegBin "ffmpeg.exe"))) {
    if ($Force -or -not (Test-Path $ffmpegZip)) {
        Download "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-13-12-49/ffmpeg-n9.1-34-g0cad0744d7-win64-lgpl-shared-9.1.zip" `
            $ffmpegZip "F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48"
    } else {
        $actual = (Get-FileHash $ffmpegZip -Algorithm SHA256).Hash
        if ($actual -ne "F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48") {
            throw "SHA-256 mismatch for cached FFmpeg ZIP $ffmpegZip (expected F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48, got $actual). Delete the cached ZIP or re-run with -Force to download the verified archive; refusing to extract an unverified archive."
        }
    }

    $temp = Join-Path $env:TEMP ("pixelforge-ffmpeg-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $ffmpegBin -Force | Out-Null
    try {
        Expand-Archive $ffmpegZip -DestinationPath $temp -Force
        $sourceRoot = Get-ChildItem $temp -Directory | Where-Object { $_.Name -like "ffmpeg-*-win64-lgpl-shared*" } | Select-Object -First 1
        if (-not $sourceRoot) { throw "Unexpected FFmpeg archive layout." }
        # BPR-R01: the manifest is built from the extracted source files in the
        # pinned zip's bin directory (hashed in temp, before copying), NOT from
        # a post-copy listing of $ffmpegBin. The copied set below is exactly
        # this list, so pre-existing/stale files already sitting in $ffmpegBin
        # are never blessed into the trust anchor; packaging rejects publish
        # extras that are not in this manifest instead.
        $sourceBin = Join-Path $sourceRoot.FullName "bin"
        $copiedFiles = @(Get-ChildItem $sourceBin -File | Where-Object { $_.Extension -in @(".exe", ".dll") } | Sort-Object Name)
        $manifestFiles = @($copiedFiles | ForEach-Object {
            @{ name = $_.Name; sizeBytes = $_.Length; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
        })
        foreach ($copiedFile in $copiedFiles) {
            Copy-Item $copiedFile.FullName $ffmpegBin -Force
        }
        $license = Join-Path $sourceRoot.FullName "LICENSE.txt"
        if (Test-Path $license) { Copy-Item $license (Join-Path $ffmpegRoot "LICENSE.txt") -Force }
        $ffmpegManifest = @{
            zipSha256 = "F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48"
            installedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
            files = $manifestFiles
        }
        $ffmpegManifest | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $ffmpegRoot "bin-manifest.json") -Encoding UTF8
    } finally {
        # BPR-R03: temp cleanup on success and on every failure path.
        if (Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "FFmpeg installed to $ffmpegBin" -ForegroundColor Green
}
else {
    # BPR-11 residual: an existing FFmpeg bin is re-verified against its
    # manifest on every run -- fail, never warn-and-trust. The manifest must
    # also anchor to the pinned zip hash, every listed file must match, and
    # no extra files may sit in bin (they would be glob-bundled by the csproj).
    $existingFfmpegManifestPath = Join-Path $ffmpegRoot "bin-manifest.json"
    if (-not (Test-Path $existingFfmpegManifestPath)) {
        throw "Existing FFmpeg in $ffmpegBin has no bin-manifest.json: it was not installed by this script, so it is unverified and release packaging will refuse it. Run scripts\fetch-dependencies.ps1 -Force to install the pinned build."
    }
    $existingFfmpegManifest = Get-Content $existingFfmpegManifestPath -Raw | ConvertFrom-Json
    if (-not $existingFfmpegManifest.zipSha256 -or $existingFfmpegManifest.zipSha256.ToUpperInvariant() -ne "F22A18F6978160BFBFA0F0BA25670155AD5A7BA00A6CBBDBEE052FD489D7DF48") {
        throw "FFmpeg bin-manifest.json zipSha256 ($($existingFfmpegManifest.zipSha256)) does not match the pinned FFmpeg zip SHA-256. Re-run scripts\fetch-dependencies.ps1 -Force to reinstall the pinned build."
    }
    if (-not $existingFfmpegManifest.files) {
        throw "FFmpeg bin-manifest.json at $existingFfmpegManifestPath lists no files; refusing to trust the existing FFmpeg bin. Re-run scripts\fetch-dependencies.ps1 -Force."
    }
    $existingManifestNames = @($existingFfmpegManifest.files | ForEach-Object { [string]$_.name })
    foreach ($existingEntry in $existingFfmpegManifest.files) {
        $existingCandidate = Join-Path $ffmpegBin $existingEntry.name
        if (-not (Test-Path $existingCandidate)) {
            throw "Existing FFmpeg bin is missing manifest file $($existingEntry.name) ($existingCandidate). Re-run scripts\fetch-dependencies.ps1 -Force to reinstall the pinned build."
        }
        $existingActualHash = Get-Sha256Hex $existingCandidate
        if ($existingActualHash -ne $existingEntry.sha256.ToUpperInvariant()) {
            throw "Existing FFmpeg bin file $($existingEntry.name) failed SHA-256 verification (expected $($existingEntry.sha256), got $existingActualHash). Re-run scripts\fetch-dependencies.ps1 -Force to reinstall the pinned build; refusing to trust an unverified binary."
        }
    }
    $existingExtras = @(Get-ChildItem $ffmpegBin -File | Where-Object { $_.Name -notin $existingManifestNames })
    if ($existingExtras) {
        throw "Existing FFmpeg bin contains files not listed in bin-manifest.json: $($existingExtras.Name -join '; '). Remove them or re-run scripts\fetch-dependencies.ps1 -Force; stale DLLs would otherwise be bundled by the csproj glob."
    }
    Write-Host "FFmpeg verified against bin-manifest.json: $ffmpegBin" -ForegroundColor Green
}

$requiredFonts = @(
    @{ Name = "JetBrainsMono-Regular.ttf"; Sha = "A0BF60EF0F83C5ED4D7A75D45838548B1F6873372DFAC88F71804491898D138F" },
    @{ Name = "JetBrainsMono-Bold.ttf"; Sha = "5590990C82E097397517F275F430AF4546E1C45CFF408BDE4255DAD142479DCB" },
    @{ Name = "JetBrainsMono-Italic.ttf"; Sha = "9D0A1F7A708E6AF183F1193B7E81D40DA294F5C67682C085D8401C60AAC8DED4" },
    @{ Name = "JetBrainsMono-BoldItalic.ttf"; Sha = "4039D5CE0ED225BF9C8B2C8C6436290AE2F356B7E90D70FA666227238324AA3B" }
)
$requiredFontOflSha = "30F0C136E3C88E422D0791ACD97238870F9054A9729BC34CF2FF0D4ED8CAC4AD"
# BPR-11 residual: the four required faces are re-hashed on the skip path.
# The pins were recorded from the pinned JetBrainsMono-2.304.zip (whose zip
# hash is verified below before extraction): each face extracted from that
# zip hashes to the value above, and the installed copies matched them.
$fontsVerified = $true
foreach ($requiredFont in $requiredFonts) {
    if (-not (Test-Sha256Hex (Join-Path $fontTarget $requiredFont.Name) $requiredFont.Sha)) { $fontsVerified = $false }
}
if ($fontsVerified -and -not $Force) {
    Write-Host "JetBrains Mono verified in $fontTarget" -ForegroundColor Green
} else {
    if ($Force -or -not (Test-Path $fontZip)) {
        Download "https://github.com/JetBrains/JetBrainsMono/releases/download/v2.304/JetBrainsMono-2.304.zip" $fontZip "6F6376C6ED2960EA8A963CD7387EC9D76E3F629125BC33D1FDCD7EB7012F7BBF"
    } else {
        $actual = (Get-FileHash $fontZip -Algorithm SHA256).Hash
        if ($actual -ne "6F6376C6ED2960EA8A963CD7387EC9D76E3F629125BC33D1FDCD7EB7012F7BBF") {
            throw "SHA-256 mismatch for cached JetBrains Mono ZIP $fontZip (expected 6F6376C6ED2960EA8A963CD7387EC9D76E3F629125BC33D1FDCD7EB7012F7BBF, got $actual). Delete the cached ZIP or re-run with -Force to download the verified archive; refusing to extract an unverified archive."
        }
    }
    $temp = Join-Path $env:TEMP ("pixelforge-fonts-" + [guid]::NewGuid().ToString("N"))
    try {
        Expand-Archive $fontZip -DestinationPath $temp -Force
        foreach ($requiredFont in $requiredFonts) {
            $foundFont = Get-ChildItem $temp -Recurse -Filter $requiredFont.Name | Select-Object -First 1
            if (-not $foundFont) { throw "JetBrains Mono archive did not contain required face $($requiredFont.Name)." }
            Assert-Sha256Hex $foundFont.FullName $requiredFont.Sha "JetBrains Mono $($requiredFont.Name)"
        }
        $ofl = Get-ChildItem $temp -Recurse -Filter "OFL.txt" | Select-Object -First 1
        if ($ofl) { Assert-Sha256Hex $ofl.FullName $requiredFontOflSha "JetBrains Mono OFL.txt" }
        New-Item -ItemType Directory -Path $fontTarget -Force | Out-Null
        Get-ChildItem $temp -Recurse -Filter "JetBrainsMono-*.ttf" | Copy-Item -Destination $fontTarget -Force
        if ($ofl) { Copy-Item $ofl.FullName (Join-Path $fontTarget "OFL.txt") -Force }
    } finally {
        if (Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "JetBrains Mono installed to $fontTarget" -ForegroundColor Green
}

$pandocExe = Join-Path $pandocRoot "pandoc.exe"
$pandocSha = "7AB6244548BA15494FAB956230050516FE8F57C36EC2DFB50133719AD3B5A791"
# BPR-R06: pin the Pandoc zip itself. The hash was computed from the
# git-tracked third_party\downloads\pandoc-3.13-windows-x86_64.zip after
# verifying that its extracted pandoc.exe, COPYING.rtf and COPYRIGHT.txt
# match the installed pins below; the Download call now aborts on mismatch
# before anything is extracted. Side files are hash-asserted in temp
# before copying (hash-or-drop: hashed).
$pandocZipSha = "23E1F2E978A3DF80DB8BF65C9C59534F41A23140480CFB4F783A882AB7DC6A4E"
$pandocCopyingSha = "B2E44B72220D84E7EC7D5C7ED2B76E42B2C239AE1F179A2A2A9A34D1E40F315E"
$pandocCopyrightSha = "43575D901FD50CC06F49042B82F114667A82C17D63B429E99635AE9430C977C4"
if ((Test-Path $pandocExe) -and -not $Force) {
    $existingHash = Get-Sha256Hex $pandocExe
    if ($existingHash -ne $pandocSha) {
        throw "Existing Pandoc executable failed SHA-256 verification (expected $pandocSha, got $existingHash). Delete $pandocExe or re-run with -Force to reinstall the pinned build; refusing to trust an unverified binary."
    }
    Write-Host "Pandoc verified: $pandocExe" -ForegroundColor Green
}
if ($Force -or -not (Test-Path $pandocExe)) {
    $pandocZip = Join-Path $env:TEMP ("pandoc-3.13-" + [guid]::NewGuid().ToString("N") + ".zip")
    $temp = $null
    try {
        Download "https://github.com/jgm/pandoc/releases/download/3.13/pandoc-3.13-windows-x86_64.zip" $pandocZip $pandocZipSha
        $temp = Join-Path $env:TEMP ("pixelforge-pandoc-" + [guid]::NewGuid().ToString("N"))
        Expand-Archive $pandocZip -DestinationPath $temp -Force
        New-Item -ItemType Directory -Path $pandocRoot -Force | Out-Null
        $pandoc = Get-ChildItem $temp -Recurse -Filter "pandoc.exe" | Select-Object -First 1
        if (-not $pandoc) { throw "The Pandoc archive did not contain pandoc.exe." }
        $copying = Get-ChildItem $temp -Recurse -Filter "COPYING.rtf" | Select-Object -First 1
        $copyright = Get-ChildItem $temp -Recurse -Filter "COPYRIGHT.txt" | Select-Object -First 1
        Assert-Sha256Hex $pandoc.FullName $pandocSha "Pandoc"
        if ($copying) { Assert-Sha256Hex $copying.FullName $pandocCopyingSha "Pandoc COPYING.rtf" }
        if ($copyright) { Assert-Sha256Hex $copyright.FullName $pandocCopyrightSha "Pandoc COPYRIGHT.txt" }
        Copy-Item $pandoc.FullName $pandocExe -Force
        if ($copying) { Copy-Item $copying.FullName (Join-Path $pandocRoot "COPYING.rtf") -Force }
        if ($copyright) { Copy-Item $copyright.FullName (Join-Path $pandocRoot "COPYRIGHT.txt") -Force }
    } finally {
        # BPR-R03: zip/temp cleanup on success and every failure path; a
        # mismatch above aborts before any copy, so nothing is installed.
        if (Test-Path $pandocZip) { Remove-Item $pandocZip -Force -ErrorAction SilentlyContinue }
        if ($temp -and (Test-Path $temp)) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "Pandoc installed to $pandocRoot" -ForegroundColor Green
}

$typstExe = Join-Path $typstRoot "typst.exe"
$typstSha = "081217A463ADB006F8894B44227FE4B9C9E91FC85F5463D5948E8370DB9BB31E"
# BPR-R06: pin the Typst zip itself. The hash was computed from the
# git-tracked third_party\downloads\typst-0.15.1-x86_64-pc-windows-msvc.zip
# after verifying that its extracted typst.exe, LICENSE and NOTICE match
# the installed pins below; the Download call now aborts on mismatch
# before anything is extracted. Side files are hash-asserted in temp
# before copying (hash-or-drop: hashed).
$typstZipSha = "19CE3551153C2FE7EE9FA2F95208310C8F4D3209FEDB699E0333FAF8913F6736"
$typstLicenseSha = "62C7A1E35F56406896D7AA7CA52D0CC0D272AC022B5D2796E7D6905DB8A3636A"
$typstNoticeSha = "1778244777547C281B6F5FA9FC0C18AB21F8D4491C803F64E09046800F5FCB26"
if ((Test-Path $typstExe) -and -not $Force) {
    $existingHash = Get-Sha256Hex $typstExe
    if ($existingHash -ne $typstSha) {
        throw "Existing Typst executable failed SHA-256 verification (expected $typstSha, got $existingHash). Delete $typstExe or re-run with -Force to reinstall the pinned build; refusing to trust an unverified binary."
    }
    Write-Host "Typst verified: $typstExe" -ForegroundColor Green
}
if ($Force -or -not (Test-Path $typstExe)) {
    $typstZip = Join-Path $env:TEMP ("typst-0.15.1-" + [guid]::NewGuid().ToString("N") + ".zip")
    $temp = $null
    try {
        Download "https://github.com/typst/typst/releases/download/v0.15.1/typst-x86_64-pc-windows-msvc.zip" $typstZip $typstZipSha
        $temp = Join-Path $env:TEMP ("pixelforge-typst-" + [guid]::NewGuid().ToString("N"))
        Expand-Archive $typstZip -DestinationPath $temp -Force
        New-Item -ItemType Directory -Path $typstRoot -Force | Out-Null
        $typst = Get-ChildItem $temp -Recurse -Filter "typst.exe" | Select-Object -First 1
        if (-not $typst) { throw "The Typst archive did not contain typst.exe." }
        $license = Get-ChildItem $temp -Recurse -Filter "LICENSE" | Select-Object -First 1
        $notice = Get-ChildItem $temp -Recurse -Filter "NOTICE" | Select-Object -First 1
        Assert-Sha256Hex $typst.FullName $typstSha "Typst"
        if ($license) { Assert-Sha256Hex $license.FullName $typstLicenseSha "Typst LICENSE" }
        if ($notice) { Assert-Sha256Hex $notice.FullName $typstNoticeSha "Typst NOTICE" }
        Copy-Item $typst.FullName $typstExe -Force
        if ($license) { Copy-Item $license.FullName (Join-Path $typstRoot "LICENSE") -Force }
        if ($notice) { Copy-Item $notice.FullName (Join-Path $typstRoot "NOTICE") -Force }
    } finally {
        # BPR-R03: zip/temp cleanup on success and every failure path; a
        # mismatch above aborts before any copy, so nothing is installed.
        if (Test-Path $typstZip) { Remove-Item $typstZip -Force -ErrorAction SilentlyContinue }
        if ($temp -and (Test-Path $temp)) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "Typst installed to $typstRoot" -ForegroundColor Green
}

# 7-Zip, Zstandard, RNNoise: sources are tracked under third_party/downloads/
# (7z2606-x64.exe installer + 7z2606-extra.7z extracted with the tracked 7zr.exe).
$sevenZipFiles = @(
    @{ Name = "7z.exe"; Sha = "DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76" },
    @{ Name = "7z.dll"; Sha = "500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E" },
    @{ Name = "7za.exe"; Sha = "DD3757F31C97E33776F2590317D4FB12F2DA075DB3DBB1E3F94D0F2A01D84FFA" },
    @{ Name = "7za.dll"; Sha = "2FCF9CEA76D55F16C8C9113B63FFB82C66E96BC679B22459436031C252916551" },
    @{ Name = "7zxa.dll"; Sha = "25B19512A0482BCA7DB4B3E000F41EBE25BED40225DEE4CCB86417B7E35A4F57" }
)
$sevenZipOk = $true
foreach ($sevenZipFile in $sevenZipFiles) {
    if (-not (Test-Sha256Hex (Join-Path $archivesRoot $sevenZipFile.Name) $sevenZipFile.Sha)) { $sevenZipOk = $false }
}
if ($sevenZipOk -and -not $Force) {
    Write-Host "7-Zip verified in $archivesRoot" -ForegroundColor Green
} else {
    $sevenZr = Join-Path $downloadsRoot "7zr.exe"
    $sevenInstaller = Join-Path $downloadsRoot "7z2606-x64.exe"
    $sevenExtra = Join-Path $downloadsRoot "7z2606-extra.7z"
    foreach ($sevenSource in @($sevenZr, $sevenInstaller, $sevenExtra)) {
        if (-not (Test-Path $sevenSource)) { throw "Tracked 7-Zip source missing: $sevenSource. Restore third_party/downloads from git." }
    }
    Assert-Sha256Hex $sevenZr "E80DB2DAD715A6C5ADABE292D31ED54E11F4E9B99CA349827B50573B175891BC" "7zr bootstrap"
    Assert-Sha256Hex $sevenInstaller "9B697F65ECC2D9B0152F5EE96D72DDE522A7827690349D9307935DACF40F42EC" "7-Zip installer"
    Assert-Sha256Hex $sevenExtra "396C180F12D2247C24B0B1FCD482C6FC2A2700F61211FFEDE1061DD971F5E104" "7-Zip extra archive"
    $tempInst = Join-Path $env:TEMP ("pixelforge-7zip-inst-" + [guid]::NewGuid().ToString("N"))
    $tempExtra = Join-Path $env:TEMP ("pixelforge-7zip-extra-" + [guid]::NewGuid().ToString("N"))
    try {
        New-Item -ItemType Directory -Path $tempInst, $tempExtra, $archivesRoot -Force | Out-Null
        & $sevenZr x $sevenInstaller "-o$tempInst" -y *> $null
        if ($LASTEXITCODE -ne 0) { throw "7zr failed to extract the 7-Zip installer." }
        & $sevenZr x $sevenExtra "-o$tempExtra" -y *> $null
        if ($LASTEXITCODE -ne 0) { throw "7zr failed to extract the 7-Zip extra archive." }
        $sevenMap = @(
            @{ Src = (Join-Path $tempInst "7z.exe"); Name = "7z.exe"; Sha = "DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76" },
            @{ Src = (Join-Path $tempInst "7z.dll"); Name = "7z.dll"; Sha = "500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E" },
            @{ Src = (Join-Path $tempExtra "x64\7za.exe"); Name = "7za.exe"; Sha = "DD3757F31C97E33776F2590317D4FB12F2DA075DB3DBB1E3F94D0F2A01D84FFA" },
            @{ Src = (Join-Path $tempExtra "x64\7za.dll"); Name = "7za.dll"; Sha = "2FCF9CEA76D55F16C8C9113B63FFB82C66E96BC679B22459436031C252916551" },
            @{ Src = (Join-Path $tempExtra "x64\7zxa.dll"); Name = "7zxa.dll"; Sha = "25B19512A0482BCA7DB4B3E000F41EBE25BED40225DEE4CCB86417B7E35A4F57" }
        )
        foreach ($sevenItem in $sevenMap) {
            if (-not (Test-Path $sevenItem.Src)) { throw ("Expected file missing from 7-Zip sources: " + $sevenItem.Src) }
            Assert-Sha256Hex $sevenItem.Src $sevenItem.Sha ("7-Zip payload " + $sevenItem.Name)
        }
        foreach ($sevenItem in $sevenMap) { Copy-Item $sevenItem.Src (Join-Path $archivesRoot $sevenItem.Name) -Force }
    } finally {
        # BPR-R03: temp cleanup on success and every failure path.
        if (Test-Path $tempInst) { Remove-Item $tempInst -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Path $tempExtra) { Remove-Item $tempExtra -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "7-Zip installed to $archivesRoot" -ForegroundColor Green
}

$zstdExe = Join-Path $archivesRoot "zstd.exe"
$zstdSha = "8076AAE03FEAC7C66B319579E82172EED168DEED2A3F25E5E2D3C60F55E84111"
if ((Test-Sha256Hex $zstdExe $zstdSha) -and -not $Force) {
    Write-Host "Zstandard verified: $zstdExe" -ForegroundColor Green
} else {
    $zstdArchive = Join-Path $downloadsRoot "zstd-v1.5.7-win64.zip"
    if (-not (Test-Path $zstdArchive)) { throw "Tracked Zstandard archive missing: $zstdArchive. Restore third_party/downloads from git." }
    Assert-Sha256Hex $zstdArchive "ACB4E8111511749DC7A3EBEDCA9B04190E37A17AFEB73F55D4425DBF0B90FAD9" "Zstandard archive"
    $tempZstd = Join-Path $env:TEMP ("pixelforge-zstd-" + [guid]::NewGuid().ToString("N"))
    try {
        Expand-Archive $zstdArchive -DestinationPath $tempZstd -Force
        $zstdFound = Get-ChildItem $tempZstd -Recurse -Filter "zstd.exe" | Select-Object -First 1
        if (-not $zstdFound) { throw "Zstandard archive did not contain zstd.exe." }
        Assert-Sha256Hex $zstdFound.FullName $zstdSha "Zstandard"
        New-Item -ItemType Directory -Path $archivesRoot -Force | Out-Null
        Copy-Item $zstdFound.FullName $zstdExe -Force
    } finally {
        # BPR-R03: temp cleanup on success and every failure path.
        if (Test-Path $tempZstd) { Remove-Item $tempZstd -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "Zstandard installed to $archivesRoot" -ForegroundColor Green
}

$rnnnDest = Join-Path $rnnoiseRoot "std.rnnn"
$rnnnSha = "6B8943DC4A9B6B24425873992A44F29C0577503276456AF46A8854774FAEB294"
if ((Test-Sha256Hex $rnnnDest $rnnnSha) -and -not $Force) {
    Write-Host "RNNoise model verified: $rnnnDest" -ForegroundColor Green
} else {
    $rnnnSrc = Join-Path $downloadsRoot "std.rnnn"
    if (-not (Test-Path $rnnnSrc)) { throw "Tracked RNNoise model missing: $rnnnSrc. Restore third_party/downloads from git." }
    Assert-Sha256Hex $rnnnSrc $rnnnSha "RNNoise model source"
    New-Item -ItemType Directory -Path $rnnoiseRoot -Force | Out-Null
    Copy-Item $rnnnSrc $rnnnDest -Force
    Assert-Sha256Hex $rnnnDest $rnnnSha "RNNoise model"
    Write-Host "RNNoise model installed to $rnnoiseRoot" -ForegroundColor Green
}

if (-not $SkipModels) {
    New-Item -ItemType Directory -Path $modelTarget -Force | Out-Null
    $models = @(
        @{ Name = "real_esrgan_x4.onnx"; Url = "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/main/real_esrgan_x4.onnx"; Sha = "5C586662929CBC686C1A5C38D9C060DBDB4EA5863A1F7672B8C0761E6B89C033" },
        @{ Name = "real_esrgan_x2.onnx"; Url = "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/main/real_esrgan_x2.onnx"; Sha = "7115BA92E8A1BFA63D68558EF006EF3D91273A068D321B1439F8BB1C9179002C" },
        @{ Name = "realesrgan_anime6b.onnx"; Url = "https://huggingface.co/RekluzLabs/realesrgan_anime6b.onnx/resolve/main/realesrgan_anime6b.onnx"; Sha = "45BD54934AEABE8DF744C8FDACB9E8846C9B55CB4E60C499DB77405D1625A667" },
        @{ Name = "realesr-general-x4v3.onnx"; Url = "https://huggingface.co/Heliosoph/realesrgan-onnx/resolve/main/realesr-general-x4v3.onnx"; Sha = "09B757ACCD747D7E423C1D352B3E8F23E77CC5742D04BAE958D4EB8082B76FA4" },
        @{ Name = "realesr-animevideov3.onnx"; Url = "https://huggingface.co/skillsafe-ai/realesr-animevideov3/resolve/main/model.onnx"; Sha = "78BAA685A1A92CAC6E14AB2AF2A8AD0EF56FA48629563B1414E3A7ACC54D86E2" },
        @{ Name = "rife_v425lite.onnx"; Url = "https://huggingface.co/t9749/rife-4.25-lite-onnx/resolve/main/rife_v425lite.onnx"; Sha = "702802D0862AB78F2D72133C6BC3768E7E89B81756F7CD51D1055A2FE3D06577" }
    )
    foreach ($model in $models) {
        $destination = Join-Path $modelTarget $model.Name
        if (-not $Force -and (Test-Path $destination)) {
            $actual = (Get-FileHash $destination -Algorithm SHA256).Hash
            if ($actual -eq $model.Sha) { continue }
            throw "Existing model hash mismatch: $destination"
        }
        Download $model.Url $destination $model.Sha
        Write-Host "Installed $($model.Name)" -ForegroundColor Green
    }
}

Write-Host "Dependencies are ready." -ForegroundColor Cyan
