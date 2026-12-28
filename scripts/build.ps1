# Build FrameCam.exe using the built-in Windows .NET Framework x64 C# compiler (no Visual Studio needed)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$csc  = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$iconArgs = @()
$icoPath = Join-Path $root "assets\FrameCam.ico"
if (Test-Path $icoPath) {
    $iconArgs = @("/win32icon:$icoPath")
}

& $csc /nologo /unsafe /optimize+ /target:winexe /platform:x64 @iconArgs `
    /out:"$root\FrameCam.exe" `
    "$root\src\FrameCam.cs" `
    "$root\src\DirectVirtualCam.cs" `
    "$root\src\MfVirtualCam.cs" `
    "$root\src\VideoProcessor.cs" `
    "$root\src\LiquidGlassUI.cs" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Web.Extensions.dll

if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
Write-Host "Built: $root\FrameCam.exe" -ForegroundColor Green
