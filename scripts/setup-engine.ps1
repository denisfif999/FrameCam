# Downloads official scrcpy (adb + scrcpy-server) and FFmpeg essentials into engine/
$ErrorActionPreference = "Stop"
$root   = Split-Path -Parent $PSScriptRoot
$engine = Join-Path $root "engine"
New-Item -ItemType Directory -Force -Path $engine | Out-Null

# 1. scrcpy (Genymobile official release)
$scrcpyDir = Join-Path $engine "scrcpy"
if (-not (Get-ChildItem $scrcpyDir -Filter "scrcpy-server" -Recurse -ErrorAction SilentlyContinue)) {
    Write-Host "Downloading latest scrcpy for Windows x64..." -ForegroundColor Cyan
    $rel = Invoke-RestMethod "https://api.github.com/repos/Genymobile/scrcpy/releases/latest" -Headers @{ "User-Agent" = "FrameCam-Setup" }
    $asset = $rel.assets | Where-Object { $_.name -match "scrcpy-win64-.*\.zip$" } | Select-Object -First 1
    if (-not $asset) { throw "Could not find scrcpy win64 zip in latest release" }
    $zipPath = Join-Path $engine "scrcpy.zip"
    curl.exe -sSL -o $zipPath $asset.browser_download_url
    New-Item -ItemType Directory -Force -Path $scrcpyDir | Out-Null
    Expand-Archive -Path $zipPath -DestinationPath $scrcpyDir -Force
    Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
    Write-Host "scrcpy installed to $scrcpyDir" -ForegroundColor Green
} else {
    Write-Host "scrcpy already present." -ForegroundColor Gray
}

# 2. FFmpeg (gyan.dev release essentials)
$ffDir = Join-Path $engine "ffmpeg"
if (-not (Test-Path (Join-Path $ffDir "ffmpeg.exe"))) {
    Write-Host "Downloading FFmpeg essentials (Windows x64)..." -ForegroundColor Cyan
    $ffZip = Join-Path $engine "ffmpeg.zip"
    curl.exe -sSL -o $ffZip "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"
    $tmp = Join-Path $engine "_fftmp"
    Expand-Archive -Path $ffZip -DestinationPath $tmp -Force
    $ffExe = Get-ChildItem $tmp -Filter "ffmpeg.exe" -Recurse | Select-Object -First 1
    if (-not $ffExe) { throw "ffmpeg.exe not found inside archive" }
    New-Item -ItemType Directory -Force -Path $ffDir | Out-Null
    Copy-Item $ffExe.FullName (Join-Path $ffDir "ffmpeg.exe") -Force
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $ffZip -Force -ErrorAction SilentlyContinue
    Write-Host "ffmpeg.exe installed to $ffDir" -ForegroundColor Green
} else {
    Write-Host "ffmpeg.exe already present." -ForegroundColor Gray
}

Write-Host "`nAll engine components are ready! Run FrameCam.exe or scripts\build.ps1." -ForegroundColor Green
