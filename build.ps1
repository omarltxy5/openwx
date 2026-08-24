# build.ps1 - Build the FSUIPC bridge using csc.exe (no .NET SDK required)
# Run from the project root: .\build.ps1

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$sdkDir = "C:\Users\Omar\Downloads\FSUIPC_SDK\dotnet_extracted\FSUIPCDotNetClient2.4"

Write-Host ""
Write-Host "=== FSX Live Weather - Build Script ===" -ForegroundColor Cyan
Write-Host ""

# 1. Find 32-bit csc.exe
$csc = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    Write-Host "[!!] csc.exe not found at $csc" -ForegroundColor Yellow
    exit 1
}
Write-Host "[OK] Using csc: $csc" -ForegroundColor Green

# 2. Find FSUIPCClient.dll
$fsuipcDll = Join-Path $sdkDir "DLL\4.0 Framework\FSUIPCClient.dll"
if (-not (Test-Path $fsuipcDll)) {
    Write-Host "[!!] FSUIPCClient.dll not found at $fsuipcDll" -ForegroundColor Yellow
    Write-Host "     Extract FSUIPCDotNetClient2.4.zip first." -ForegroundColor Yellow
    exit 1
}
Write-Host "[OK] FSUIPCClient.dll: $fsuipcDll" -ForegroundColor Green

# 3. Prepare output dir
$outDir = Join-Path $root "Bridge\bin"
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

# 4. Compile (32-bit using /platform:x86)
Write-Host ""
Write-Host "Compiling Bridge (x86, .NET 4.0)..." -ForegroundColor Cyan

$sourceFiles = @(
    (Join-Path $root "Bridge\Program.cs")
)

& $csc /target:exe /platform:x86 /optimize `
    /reference:"$fsuipcDll" `
    /out:"$outDir\FSUIPCBridge.exe" `
    $sourceFiles

if ($LASTEXITCODE -ne 0) {
    Write-Host "[!!] Build failed" -ForegroundColor Red
    exit 1
}

# 5. Copy FSUIPCClient.dll next to the exe
Copy-Item $fsuipcDll "$outDir\FSUIPCClient.dll" -Force
Write-Host "[OK] Copied FSUIPCClient.dll to output" -ForegroundColor Green

# 6. Compile GUI (single exe, FSUIPCClient.dll embedded as resource)
Write-Host ""
Write-Host "Compiling GUI (x86, .NET 4.0, single exe)..." -ForegroundColor Cyan

& $csc /target:winexe /platform:x86 /optimize `
    /reference:"$fsuipcDll" `
    /resource:"$fsuipcDll" `
    /out:"$outDir\FSXLiveWeather.exe" `
    (Join-Path $root "Gui\WeatherGui.cs")

if ($LASTEXITCODE -ne 0) {
    Write-Host "[!!] GUI build failed" -ForegroundColor Red
    exit 1
}
Write-Host "[OK] Built FSXLiveWeather.exe (FSUIPCClient.dll embedded)" -ForegroundColor Green

# 6. Done
Write-Host ""
Write-Host "Build successful!" -ForegroundColor Green
Write-Host ""
Write-Host "Output: $outDir\FSUIPCBridge.exe" -ForegroundColor Gray
Write-Host ""
Write-Host "To run:" -ForegroundColor Cyan
Write-Host "  1. Start FSX (with FSUIPC4 loaded)" -ForegroundColor Gray
Write-Host "  2. .\Bridge\bin\FSUIPCBridge.exe          (this terminal)" -ForegroundColor Gray
Write-Host "  3. python driver\weather_driver.py         (second terminal)" -ForegroundColor Gray
Write-Host ""
