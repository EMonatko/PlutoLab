# Publishing

| Target | Command | libiio |
| --- | --- | --- |
| Windows x64 | `pwsh scripts/fetch-libiio.ps1; pwsh scripts/publish-win-x64.ps1` | bundled DLLs |
| Linux x64 | `sh scripts/fetch-libiio.sh linux-x64 && sh scripts/publish-linux.sh linux-x64` | `libiio.so.0` bundled |
| Linux ARM64 | same with `linux-arm64` | `libiio.so.0` bundled |

Output goes to `artifacts/<runtime>/` (self-contained). `native/` and `artifacts/` are not committed.
libiio is LGPL-2.1; keep its notice with any redistribution. On Linux its own dependencies
(libusb, libxml2, avahi) still come from the system, so `apt install libiio0` is the simplest route.

Verified: Linux x64 app, host and bundled libiio in an Ubuntu 24.04 container. ARM64 compiles and has not been run.
No clean-machine install has been tested on any platform.
