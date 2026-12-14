param(
    [string]$Installer,
    [string]$Version = "2.1.0",
    [switch]$AllowExistingInstall,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = "Stop"
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be MAJOR.MINOR.PATCH (got '$Version')." }
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Installer)) {
    $Installer = Join-Path $root ("artifacts\installer\PixelForge-" + $Version + "-Setup.exe")
}
$Installer = [System.IO.Path]::GetFullPath($Installer)
if (-not (Test-Path $Installer)) { throw "Installer not found: $Installer" }

# BPR-15: the test install uses the real Inno AppId, so on a machine with a
# real per-user install present it would repoint (and on uninstall remove)
# that install's registration/shortcuts. Refuse by default; -AllowExistingInstall
# is the explicit, loud override. Prefer a VM/sandbox for installer tests.
$innoAppIdKeyName = "{6F3D9B62-8B5A-4D68-9C7D-3E2A1F57C410}_is1"
$innoUninstallKeys = @(
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$innoAppIdKeyName",
    "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$innoAppIdKeyName"
)
$existingInstallKeys = @($innoUninstallKeys | Where-Object { Test-Path $_ })
if ($existingInstallKeys.Count -gt 0) {
    if (-not $AllowExistingInstall) {
        throw "Refusing to run the installer test: PixelForge is already installed (Inno uninstall key present: $($existingInstallKeys -join '; ')). The test install would repoint the real install's uninstall registration and shortcuts, and the test uninstall would then remove them. Uninstall PixelForge first, run this test in a VM/sandbox, or pass -AllowExistingInstall to proceed anyway."
    }
    Write-Warning "PixelForge is already installed (Inno uninstall key present: $($existingInstallKeys -join '; ')). Proceeding because -AllowExistingInstall was passed; the test install/uninstall WILL disturb the existing registration and shortcuts."
}

$testRoot = Join-Path $root "artifacts\install-test"
$installDir = Join-Path $testRoot "PixelForge"
$dataDir = Join-Path $testRoot "appdata"
$installLog = Join-Path $testRoot "install.log"
$uninstallLog = Join-Path $testRoot "uninstall.log"
$report = Join-Path $root "artifacts\installer\install-test.txt"
$shortcut = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\PixelForge.lnk"

function Resolve-ReparseChain {
    # Resolve each existing component of the path, substituting LinkTarget
    # for reparse points, and return the fully resolved absolute path.
    # Non-existing trailing components are appended lexically.
    param([Parameter(Mandatory = $true)][string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $pathRoot = [System.IO.Path]::GetPathRoot($fullPath)
    $remainder = $fullPath.Substring($pathRoot.Length).TrimStart([char]92, [char]47)
    $parts = if ($remainder) { @($remainder.Split([char]92, [char]47)) } else { @() }
    $current = $pathRoot
    foreach ($part in $parts) {
        if ($part -eq "") { continue }
        $candidate = Join-Path $current $part
        if (Test-Path -LiteralPath $candidate) {
            $candidateItem = Get-Item -LiteralPath $candidate -Force
            if (($candidateItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -and $candidateItem.LinkTarget) {
                $targetPath = [string]$candidateItem.LinkTarget
                if ([System.IO.Path]::IsPathRooted($targetPath)) {
                    $current = [System.IO.Path]::GetFullPath($targetPath)
                } else {
                    $current = [System.IO.Path]::GetFullPath((Join-Path (Split-Path $candidate -Parent) $targetPath))
                }
                continue
            }
        }
        $current = $candidate
    }
    return $current
}

function Assert-SafeTestRootDeletion {
    param([Parameter(Mandatory = $true)][string]$PathToCheck)

    # Containment + BPR-R04 reparse guard, checked before every recursive
    # delete of the test root in this script. $testRoot is hardcoded under
    # artifacts\ today; this keeps it that way even against junctions.
    $artifactsPath = [System.IO.Path]::GetFullPath((Join-Path $root "artifacts"))
    $fullCheckPath = [System.IO.Path]::GetFullPath($PathToCheck)
    $trimmedCheckPath = $fullCheckPath.TrimEnd([char]92, [char]47)
    $artifactsPrefix = $artifactsPath.TrimEnd([char]92, [char]47) + [char]92
    if (-not $trimmedCheckPath.StartsWith($artifactsPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to recursively delete test root outside the repo artifacts folder: $fullCheckPath"
    }
    if (Test-Path -LiteralPath $trimmedCheckPath) {
        $finalItem = Get-Item -LiteralPath $trimmedCheckPath -Force
        if (($finalItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to recursively delete test root because it is a reparse point: $trimmedCheckPath (target: $($finalItem.LinkTarget))."
        }
    }
    $resolvedPath = (Resolve-ReparseChain $trimmedCheckPath).TrimEnd([char]92, [char]47)
    $resolvedArtifacts = (Resolve-ReparseChain $artifactsPath).TrimEnd([char]92, [char]47) + [char]92
    if (-not $resolvedPath.StartsWith($resolvedArtifacts, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to recursively delete test root: resolved path $resolvedPath (from $fullCheckPath) escapes the repo artifacts folder (junction/reparse escape)."
    }
}

Assert-SafeTestRootDeletion $testRoot
if (Test-Path $testRoot) { Remove-Item $testRoot -Recurse -Force }
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

$results = [System.Collections.Generic.List[string]]::new()
function Check([string]$label, [scriptblock]$condition) {
    $ok = & $condition
    $results.Add("$(if ($ok) { 'PASS' } else { 'FAIL' })  $label")
    if (-not $ok) { throw "Installer verification failed: $label" }
    Write-Host "PASS  $label" -ForegroundColor Green
}

Write-Host "Installing to $installDir" -ForegroundColor Cyan
$installArgs = @(
    "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CURRENTUSER",
    "/DIR=$installDir", "/LOG=$installLog"
)
$install = Start-Process -FilePath $Installer -ArgumentList $installArgs -Wait -PassThru
Check "Setup exited successfully" { $install.ExitCode -eq 0 }
Check "PixelForge.exe installed" { Test-Path (Join-Path $installDir "PixelForge.exe") }
Check "FFmpeg bundled" { Test-Path (Join-Path $installDir "ffmpeg\ffmpeg.exe") }
Check "FFprobe bundled" { Test-Path (Join-Path $installDir "ffmpeg\ffprobe.exe") }
Check "Pandoc bundled" { Test-Path (Join-Path $installDir "documents\pandoc\pandoc.exe") }
Check "Typst bundled" { Test-Path (Join-Path $installDir "documents\typst\typst.exe") }
Check "7-Zip bundled" { Test-Path (Join-Path $installDir "archives\7z.exe") }
Check "Zstandard bundled" { Test-Path (Join-Path $installDir "archives\zstd.exe") }
Check "RNNoise model bundled" { Test-Path (Join-Path $installDir "audio\rnnoise\std.rnnn") }
Check "u2netp model bundled" { Test-Path (Join-Path $installDir "models\segmentation\u2netp.onnx") }
Check "Third-party notices installed" { Test-Path (Join-Path $installDir "THIRD-PARTY-NOTICES.md") }
Check "JetBrains Mono installed" { Test-Path (Join-Path $installDir "Assets\Fonts\JetBrainsMono-Regular.ttf") }
Check "Uninstaller installed" { Test-Path (Join-Path $installDir "unins000.exe") }
Check "Start menu shortcut created" { Test-Path $shortcut }

Write-Host "Launching the installed application..." -ForegroundColor Cyan
$previousDataDir = $env:PIXELFORGE_DATA_DIR
$env:PIXELFORGE_DATA_DIR = $dataDir
$app = $null
try {
    $app = Start-Process -FilePath (Join-Path $installDir "PixelForge.exe") -PassThru
    $deadline = (Get-Date).AddSeconds(30)
    $windowSeen = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $app.Refresh()
        if ($app.HasExited) { break }
        if ($app.MainWindowTitle -eq "PixelForge") { $windowSeen = $true; break }
    }
    Check "Installed application launches" { $windowSeen }
}
finally {
    if ($app -and -not $app.HasExited) {
        $app.CloseMainWindow() | Out-Null
        if (-not $app.WaitForExit(5000)) { $app.Kill($true); $app.WaitForExit(5000) }
    }
    $env:PIXELFORGE_DATA_DIR = $previousDataDir
}

Write-Host "Uninstalling..." -ForegroundColor Cyan
$uninstaller = Join-Path $installDir "unins000.exe"
$uninstall = Start-Process -FilePath $uninstaller -ArgumentList @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=$uninstallLog") -Wait -PassThru
Check "Uninstaller exited successfully" { $uninstall.ExitCode -eq 0 }

$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline -and (Test-Path (Join-Path $installDir "PixelForge.exe"))) {
    Start-Sleep -Milliseconds 500
}
Check "Application executable removed" { -not (Test-Path (Join-Path $installDir "PixelForge.exe")) }
Check "Start menu shortcut removed" { -not (Test-Path $shortcut) }

$header = @(
    "PixelForge installer verification",
    "Date: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')",
    "Installer: $Installer",
    "Installer SHA-256: $((Get-FileHash $Installer -Algorithm SHA256).Hash)",
    "Install directory: $installDir",
    ""
)
$reportDir = Split-Path -Parent $report
if ($reportDir -and -not (Test-Path $reportDir)) { New-Item -ItemType Directory -Path $reportDir -Force | Out-Null }
$header + $results | Set-Content $report -Encoding utf8
Write-Host "Installer verification complete: $report" -ForegroundColor Cyan

if (-not $KeepArtifacts) {
    Assert-SafeTestRootDeletion $testRoot
    if (Test-Path $testRoot) { Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
