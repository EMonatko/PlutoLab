# Platform evidence (task P1)

| Check | Windows 11 x64 | Ubuntu 24.04 x64 (container, Xvfb) | Linux ARM64 |
| --- | --- | --- | --- |
| Build / publish | yes | yes | yes |
| App renders analyzer | yes (screenshot) | yes (screenshot) | not run |
| Generator view | yes (screenshot, simulation) | not captured | not run |
| Local host connection | yes | yes (Unix socket) | not run |
| Remote TCP + token | automated test | yes | not run |
| Real Pluto receive | yes | yes, host only, via container network | not run |
| Keyboard entry, F12, marker keys | **not exercised by hand** | **not exercised** | not run |
| Resize / small window | **not checked** | **not checked** | not run |
| Native desktop with GPU | yes | **no** | no |
| 30 fps target | no (25) | no (18, software) | unknown |

ARM64 emulation failed to start in the Podman VM, so nothing was executed.
Frame and CPU figures: [ADR 0001](adr/0001-avalonia-ui.md). .NET 10, Avalonia 12.2.2, ScottPlot 5.1.59.
