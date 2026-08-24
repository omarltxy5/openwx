# build_installer.ps1 - Build the NSIS installer for FSXWeather
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$makensis = "C:\Program Files (x86)\NSIS\makensis.exe"

if (-not (Test-Path $makensis)) {
    Write-Host "[!!] makensis.exe not found at $makensis" -ForegroundColor Yellow
    exit 1
}

$exe = Join-Path $root "Gui\bin\FSXWeather.exe"
if (-not (Test-Path $exe)) {
    Write-Host "[!!] FSXWeather.exe not found. Run build_gui.ps1 first." -ForegroundColor Yellow
    exit 1
}

$instDir = Join-Path $root "installer"
Copy-Item $exe $instDir -Force
Write-Host "[OK] Copied FSXWeather.exe into installer folder" -ForegroundColor Green

$nsi = Join-Path $instDir "FSXWeather.nsi"
& $makensis $nsi
if ($LASTEXITCODE -ne 0) { Write-Host "[!!] NSIS build failed" -ForegroundColor Red; exit 1 }

$setup = Join-Path $instDir "FSXWeather_Setup.exe"
if (Test-Path $setup) {
    Write-Host "[OK] Installer built: $setup ($([math]::Round((Get-Item $setup).Length/1KB)) KB)" -ForegroundColor Green
} else {
    Write-Host "[!!] Setup exe not produced" -ForegroundColor Red
}
