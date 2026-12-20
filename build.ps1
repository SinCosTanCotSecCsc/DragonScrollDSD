param(
    [switch]$SkipTests,
    [switch]$NoZip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root
$version = '1.5.0'
$dist = Join-Path $root 'dist'
$publish = Join-Path $dist 'DragonScrollDSD'
$zip = Join-Path $dist "DragonScrollDSD-v$version-win-x64.zip"

Write-Host '==> Running automated tests' -ForegroundColor Cyan
if (-not $SkipTests) {
    dotnet run --project tests/ScrollDSD.Tests/ScrollDSD.Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Automated tests failed.' }
}

Write-Host '==> Publishing self-contained single-file executable (win-x64)' -ForegroundColor Cyan
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
New-Item -ItemType Directory -Force -Path $publish | Out-Null

dotnet publish src/ScrollDSD.App/ScrollDSD.App.csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Copy-Item (Join-Path $root 'README.md') (Join-Path $publish 'README.md') -Force
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $publish 'LICENSE') -Force
New-Item -ItemType Directory -Force -Path (Join-Path $publish 'docs\screenshots') | Out-Null
Copy-Item (Join-Path $root 'docs\DSD_COMPATIBILITY.md') (Join-Path $publish 'docs\DSD_COMPATIBILITY.md') -Force
Copy-Item (Join-Path $root 'docs\TESTING.md') (Join-Path $publish 'docs\TESTING.md') -Force
Copy-Item (Join-Path $root 'docs\screenshots\*.png') (Join-Path $publish 'docs\screenshots') -Force

if (-not $NoZip) {
    Write-Host '==> Creating release ZIP' -ForegroundColor Cyan
    if (Test-Path $zip) { Remove-Item -Force $zip }
    Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip -CompressionLevel Optimal
}

$exe = Join-Path $publish 'DragonScrollDSD.exe'
Write-Host ''
Write-Host 'Build complete:' -ForegroundColor Green
Write-Host "  EXE: $exe ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
if (-not $NoZip) { Write-Host "  ZIP: $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)" }
