# Copies the installed libiio and its companion DLLs into native/win-x64 for bundling.
# libiio is LGPL-2.1 (https://github.com/analogdevicesinc/libiio); ship its license with any redistribution.
$ErrorActionPreference = 'Stop'
$out = Join-Path (Split-Path $PSScriptRoot -Parent) 'native/win-x64'
New-Item -ItemType Directory -Force $out | Out-Null
$found = 'libiio.dll', 'libxml2.dll', 'libusb-1.0.dll', 'libserialport-0.dll' |
    ForEach-Object { Join-Path $env:SystemRoot "System32/$_" } | Where-Object { Test-Path $_ }
if (-not ($found -match 'libiio\.dll')) { throw 'libiio is not installed. Get it from the libiio releases page.' }
Copy-Item $found $out
Get-ChildItem $out | ForEach-Object Name
