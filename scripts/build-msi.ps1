param(
    [string]$Version = "2.1.0",
    [string]$PublishDir = "",
    [string]$OutputDir = "",
    [string]$MsiPath = "",
    [switch]$AllowUnsigned
)

$ErrorActionPreference = "Stop"
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be MAJOR.MINOR.PATCH (got '$Version')." }
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    $PublishDir = Join-Path $root "artifacts\publish\PixelForge"
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\installer-msi"
}
$PublishDir = [System.IO.Path]::GetFullPath($PublishDir)
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
$wixproj = Join-Path $root "packaging\PixelForge.Msi.wixproj"
$icon = Join-Path $root "src\PixelForge.Presentation.WinUI\Assets\PixelForge.ico"

# Shared publish assertions, FFmpeg manifest gate, and SHA256SUMS updating
# live in PublishChecks.ps1 so the MSI channel enforces exactly the same
# payload rules as build-release.ps1 (BPR-07/BPR-10/BPR-12).
. (Join-Path $PSScriptRoot "PublishChecks.ps1")

# BPR-07 + BPR-R02: fail before any WiX work unless the publish tree is
# complete and its FFmpeg payload matches the pinned bin manifest.
Assert-PublishOutput $PublishDir -Root $root -ReleaseBinPath (Resolve-ReleaseBinPath $root)
$binManifestPath = Join-Path $root "third_party\ffmpeg\bin-manifest.json"
if (Test-Path $binManifestPath) { Copy-Item $binManifestPath (Join-Path $PublishDir "ffmpeg\bin-manifest.json") -Force }
Assert-FfmpegPayload $PublishDir $binManifestPath

if (-not (Test-Path $icon)) {
    throw "Application icon not found: $icon"
}

# BPR-06: honest unsigned policy for the MSI channel. A publish tree whose
# apphost carries the full signed policy (Valid + SignPath signer +
# timestamp, FileVersion bound to -Version) is run through
# verify-signatures.ps1; anything else requires -AllowUnsigned and prints
# the UNSIGNED RELEASE banner. Signing the MSI itself (SignTool/WiX) is a
# documented follow-up: no SignTool is available in this environment.
$publishExePath = Join-Path $PublishDir "PixelForge.exe"
$publishSignature = Get-AuthenticodeSignature -FilePath $publishExePath
$publishSubject = if ($publishSignature.SignerCertificate) { $publishSignature.SignerCertificate.Subject } else { "" }
$publishIsSigned = ($publishSignature.Status -eq "Valid" -and $publishSignature.SignerCertificate -and $publishSubject -match [regex]::Escape("SignPath Foundation") -and $publishSignature.TimeStamperCertificate)
if ($publishIsSigned) {
    $publishFileVersion = (Get-Item $publishExePath).VersionInfo.FileVersion
    $publishVersionParts = if ($publishFileVersion) { @($publishFileVersion.Split('.')) } else { @() }
    if ($publishVersionParts.Count -lt 3 -or (($publishVersionParts[0..2] -join '.') -ne $Version)) {
        throw "Signed PixelForge.exe in the publish tree has FileVersion '$publishFileVersion', which does not bind to -Version $Version. Re-publish/sign the apphost for this version before building the MSI."
    }
    & (Join-Path $PSScriptRoot "verify-signatures.ps1") -Path $publishExePath
    Write-Host "MSI payload apphost passed signature verification: $publishExePath" -ForegroundColor Green
} else {
    if (-not $AllowUnsigned) {
        throw "Refusing to build an unsigned MSI from an unsigned publish tree. Pass -AllowUnsigned to acknowledge the unsigned internal policy, or publish with -SignedAppPath first (scripts\build-release.ps1) so the apphost carries a full SignPath signature."
    }
    Write-Host "================================================================================" -ForegroundColor Yellow
    Write-Host "UNSIGNED RELEASE: -AllowUnsigned was passed and the publish apphost is not signed." -ForegroundColor Yellow
    Write-Host "The MSI will be UNSIGNED. SmartScreen/AV warnings are expected." -ForegroundColor Yellow
    Write-Host "================================================================================" -ForegroundColor Yellow
}

# BPR-08: consume one explicit MSI path. Record the build start, delete the
# stale candidate MSIs at the deterministic WiX output locations BEFORE
# building, and (after the build) require the selected MSI to be fresh.
$buildStart = Get-Date
$msiName = "PixelForge-$Version-Setup.msi"
if (-not [string]::IsNullOrWhiteSpace($MsiPath)) {
    $expectedMsiPaths = @([System.IO.Path]::GetFullPath($MsiPath))
} else {
    $expectedMsiPaths = @(
        (Join-Path $root "packaging\bin\Release\x64\$msiName"),
        (Join-Path $root "packaging\bin\x64\Release\$msiName"),
        (Join-Path $root "packaging\bin\Release\$msiName")
    )
    foreach ($candidateMsiPath in $expectedMsiPaths) {
        if (Test-Path $candidateMsiPath) {
            Remove-Item $candidateMsiPath -Force
            Write-Host "Deleted stale MSI before build: $candidateMsiPath" -ForegroundColor Yellow
        }
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
dotnet build $wixproj -c Release `
    -p:InstallerPlatform=x64 `
    -p:Version=$Version `
    -p:PublishDir=$PublishDir `
    -p:IconPath=$icon
if ($LASTEXITCODE -ne 0) {
    throw "WiX MSI build failed with exit code $LASTEXITCODE."
}

# Consume exactly one explicit MSI path (selected before the build above)
# instead of picking the newest *.msi anywhere under packaging. For the
# auto-detected candidates, also require freshness: a selected file older
# than this build's start is a stale MSI from an earlier run and must never
# be copied to the output directory or hashed as this build's artefact.
$msiPathFound = $expectedMsiPaths | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($null -eq $msiPathFound) {
    throw "WiX did not produce the expected MSI. Looked for: $($expectedMsiPaths -join '; '). Pass -MsiPath to specify the exact MSI produced by the build."
}
$msi = Get-Item $msiPathFound
if ([string]::IsNullOrWhiteSpace($MsiPath) -and $msi.LastWriteTime -lt $buildStart.AddSeconds(-2)) {
    throw "Selected MSI $msiPathFound predates this build (LastWriteTime $($msi.LastWriteTime.ToString('o')) < build start $($buildStart.ToString('o'))); refusing to publish a stale MSI. Delete packaging\bin and re-run scripts\build-msi.ps1."
}

$destination = Join-Path $OutputDir "PixelForge-$Version-Setup.msi"
if ($msi.FullName -ne $destination) {
    Copy-Item $msi.FullName $destination -Force
}
$hash = Get-Sha256 $destination
$sumsPath = Join-Path $root "artifacts\SHA256SUMS.txt"
Update-Sha256Sums -SumsPath $sumsPath -ArtifactPath $destination
"SHA256SUMS=$sumsPath"
"MSI=$destination"
"SIZE_BYTES=$((Get-Item $destination).Length)"
"SHA256=$hash"
