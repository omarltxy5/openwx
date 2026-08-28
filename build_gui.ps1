# build_gui.ps1 - Build the FSX Live Weather GUI (single 32-bit exe)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$sdkDir = "C:\Users\Omar\Downloads\FSUIPC_SDK\dotnet_extracted\FSUIPCDotNetClient2.4"

$csc = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe"
$fsuipcDll = Join-Path $sdkDir "DLL\4.0 Framework\FSUIPCClient.dll"

Write-Host "=== FSX Live Weather GUI - Build ===" -ForegroundColor Cyan
if (-not (Test-Path $csc)) { Write-Host "[!!] csc not found"; exit 1 }
if (-not (Test-Path $fsuipcDll)) { Write-Host "[!!] FSUIPCClient.dll not found at $fsuipcDll"; exit 1 }

$outDir = Join-Path $root "Gui\bin"
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

& $csc /target:exe /platform:x86 /optimize `
    /reference:"$fsuipcDll" `
    /r:"$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\System.Windows.Forms.dll" `
    /r:"$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\System.Drawing.dll" `
    /res:"$fsuipcDll" `
    /out:"$outDir\FSXWeather.exe" `
    (Join-Path $root "Gui\WeatherGui.cs")

if ($LASTEXITCODE -ne 0) { Write-Host "[!!] Build failed"; exit 1 }
Write-Host "[OK] Built single-file $outDir\FSXWeather.exe" -ForegroundColor Green
Write-Host "     FSUIPCClient.dll is embedded, no side-by-side DLL needed" -ForegroundColor Gray
