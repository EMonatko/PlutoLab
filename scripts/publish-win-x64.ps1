# Publishes the application and the instrument host for Windows x64 into artifacts/win-x64.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'artifacts/win-x64'
foreach ($project in 'PlutoLab.App', 'PlutoInstrument.Host') {
    dotnet publish (Join-Path $root "src/$project") -c Release -r win-x64 --self-contained -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
}
$native = Join-Path $root 'native/win-x64'
if (Test-Path $native) { Copy-Item "$native/*" $out; Write-Host "Bundled libiio from $native" }
else { Write-Host 'libiio not bundled: run scripts/fetch-libiio.ps1, or install libiio on the target PC.' }
