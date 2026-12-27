# ADR 0001 — Avalonia instead of .NET MAUI

Status: accepted (approved by the project owner, 2026-12-28).

## Context
The design asked for MAUI with the experimental GTK4 backend on Linux. Task P1 compared it with Avalonia.

## Evidence
| Criterion | MAUI | Avalonia 12.2.2 |
| --- | --- | --- |
| Windows build | Failed twice: with `UseMaui` the SDK asked for the `maui-tizen` workload; without it the XAML generator collided with WinUI | Built first try |
| Linux | `Microsoft.Maui.Platforms.Linux.Gtk4` 0.1.0-preview, outside official support. Not run | x64 ran in Ubuntu 24.04; ARM64 builds |
| ScottPlot | `ScottPlot.Maui` lists no GTK4 target. Not tested | `ScottPlot.Avalonia` 5.1.59 works |
| Projects needed | 4 app projects plus shared sources | 1 |

No MAUI frame-rate figures exist: it never ran. The comparison is about build and deployment, not MAUI rendering speed.

## Avalonia measurements (synthetic, 2 × 4096-point FFT and plot per frame, 1440×900)
| | Windows 11 | Ubuntu 24.04 container |
| --- | --- | --- |
| Requested / drawn fps | 25.6 / 25.2 | 29.0 / 17.9 (60 s Windows, 30 s Linux) |
| Mean draw | 4.9 ms | 20–22 ms, software rendering on Xvfb |
| CPU, percent of one core | 40 | 141–147 |
| Working set | 221 MB | 236 MB |
| UI queue latency median / max | 0.7 / 7.8 ms | 1.5 / 49 ms |

The 30 fps target is **not met** on either run. Windows is limited by timer granularity; the Linux figure has no GPU
and says nothing about a real desktop or a Raspberry Pi.

## Decision
One Avalonia application, `PlutoLab.App`. `PlutoLab.Ui` was merged into it. The MAUI projects were never committed
and were removed after the new app built and passed tests.
