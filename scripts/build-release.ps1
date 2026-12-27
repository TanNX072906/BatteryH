param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "==> Stopping any running BatteryH process..." -ForegroundColor Cyan
Stop-Process -Name BatteryH -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

$publishDir = Join-Path $root "publish\win-x64"
$distDir = Join-Path $root "dist"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

Write-Host "==> Publishing self-contained single-file win-x64 release..." -ForegroundColor Cyan
dotnet publish "$root\BatteryH.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

# Build Portable ZIP
$zipPath = Join-Path $distDir "BatteryH-$Version-win-x64-portable.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Write-Host "==> Creating portable archive: $zipPath" -ForegroundColor Cyan
Compress-Archive -Path "$publishDir\BatteryH.exe", "$root\README.md", "$root\LICENSE" -DestinationPath $zipPath -CompressionLevel Optimal

# Build Inno Setup Installer
$isccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$iscc = $isccCandidates | Select-Object -First 1
if (-not $iscc) {
    Write-Warning "Inno Setup (ISCC.exe) not found. Skipping installer build."
} else {
    Write-Host "==> Compiling Windows Installer via Inno Setup ($iscc)..." -ForegroundColor Cyan
    & $iscc "/DMyAppVersion=$Version" "$root\installer\BatteryH.iss"
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }
}

Write-Host "`n==> Release artifacts in $distDir :" -ForegroundColor Green
Get-ChildItem $distDir | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    $sizeMB = [math]::Round($_.Length / 1MB, 2)
    Write-Host ("  {0} ({1} MB)  SHA256: {2}" -f $_.Name, $sizeMB, $hash)
}
