# PlutoLab | Desktop design

**Design specification · Windows and Linux · 2 RX / 2 TX**  
Two independent instrument windows share a local device owner. The default workspace opens in simulation with both outputs disarmed. This document describes the target behavior. Hardware results are pending.

## 1 · Platform boundary

> Superseded in part: the UI framework is now Avalonia in one application ([ADR 0001](adr/0001-avalonia-ui.md)).
> Layout, colors and behaviour below still apply.

| Layer | Implementation |
| --- | --- |
| PlutoSA and PlutoSG | Shared .NET MAUI XAML views per instrument, reusable controls and MVVM view models. Each instrument launches independently. |
| Windows | MAUI WinUI 3 entry points for both instruments. |
| Linux | Separate thin GTK4 entry points using the experimental Microsoft.Maui.Platforms.Linux.Gtk4 backend. Start with Ubuntu x64 and GTK 4.12+. Pin tested versions. |
| Local client | Shared typed commands, immutable state snapshots and bounded binary trace frames. Local named pipes on Windows and a user-only Unix domain socket on Linux. |
| Instrument host | Portable .NET 10 process owns libiio, simulation, arbitration, acquisition, generation, DSP, calibration and SCPI. No desktop dependencies. |
| Remote control | Local TCP defaults to SA 5025 and SG 5026. Explicit opt-in for trusted LAN use. Use the same command validation as the panels. |

Microsoft lists [Windows as a supported target](https://learn.microsoft.com/en-us/dotnet/maui/supported-platforms?view=net-maui-10.0). The [Linux GTK4 backend](https://learn.microsoft.com/en-us/dotnet/maui/developer-tools/platform-backends/linux-gtk4?view=net-maui-10.0) is experimental and outside official support. Verify SDK, template and package compatibility on both systems before committing to a renderer. Keep Linux packages isolated from Windows and the host.

## 2 · Shared desktop layout

Design at 1440 × 900 logical pixels. At 1024 × 700 collapse the right settings rail into a drawer and secondary results into tabs. Keep the active units, connection mode and RF controls visible at all sizes. Below the minimum, allow scrolling within panels. Never shrink the entire window to fit.

| Region | Sizing | Behavior |
| --- | --- | --- |
| Header | 48 high | Instrument name, serial or SIM, status, calibration and connection. |
| Instrument strip | 72 high | Requested and applied values with units. Pending values carry a clock label until host acknowledgement. |
| Work area | Flexible | Plot or generator controls. A 260-wide right rail holds instrument menus. |
| Results | 144 initial height | Resizable marker or measurement table. Collapse to a labeled tab. |
| Footer | 28 high | Data age, rate, warnings and last error. Details open on demand. |

Use background #0B111B, raised panels #152235, plot #050B10, text #E5EFF9, secondary text #A5B6CA and grid #294154. Use RX1 yellow #FFE05A and RX2 cyan #43C8FF with distinct line styles and channel labels. Use amber #FFD180 for warnings, red #FF7887 for overload or faults. Show states in text as well as color. Use system fonts, tabular digits, 14 px control labels, 28–36 px readouts, an 8 px spacing grid and visible keyboard focus.

Every numeric parameter is an `EngineeringNumericInput`: value box, unit selector, step buttons and visible limits. Typed values apply only on Enter; Escape reverts. Step buttons, arrow keys and the wheel (focused box only) apply at once. A zero with a special meaning is a named selector (Auto, Off, Zero span), never a typed 0. Keep invalid entries editable and explain the constraint. Honor locale in the GUI and invariant numeric formats in SCPI. A keyboard shortcut must never arm RF.

## 3 · PlutoSA front panel

The spectrum plot occupies the largest uninterrupted area. Show center, span, reference, RBW and VBW above it. Right-side groups are Frequency, Span, Amplitude, Bandwidth, Sweep, Trace, Marker and Measure. Keep Run, Single and Hold accessible without switching groups.

- Display RX1, RX2, overlay or split. Use ten vertical amplitude divisions, labeled frequency ticks, a compact trace legend and a visible full-scale or calibration unit. Plot measured frequencies, including nonuniform stitched segment boundaries.
- Clicking the plot places the selected marker. Dragging moves it. Left and right keys step bins when the plot has focus. Peak Search moves to a valid peak. The table contains ID, channel, frequency, level, delta and validity.
- Preserve gaps. Mark overload, stale frames and swept captures explicitly. Hold freezes the trace and its metadata. Changing a configuration invalidates incompatible traces and marker readings.
- Use dBFS or dBFS/Hz unless calibration covers the actual path and settings. Show the correction profile and reference plane for calibrated values. Keep waterfall, IQ, PSD and measurements in separate work-area tabs.

**Acceptance scene.** With two synthetic tones and a known gain difference, switch from overlay to split, place a marker, change span and hold. Verify axes, units, delta sign, stale-state handling and CSV metadata on both platforms.

## 4 · PlutoSG front panel

Keep **All RF Off** at the right of the fixed header, reachable in every view. Show the shared TX LO above two equal channel panels. Stack panels at narrow widths while retaining both output states in the header. The right rail selects CW, two-tone, modulation, list, sweep or arbitrary playback.

- Each channel displays effective frequency, digital offset, relative initial phase, requested and applied level, attenuation, waveform, calibration and RF state. Put each enable action inside its own labeled panel.
- A lower preview shows normalized amplitude versus time or spectrum, estimated bandwidth and clipping. Label generated previews as calculated. Distinguish live readback from a requested setting.
- Validate both channels before changing the LO. Show which other channel would change. Reject infeasible combinations. A static phase relationship applies only to equal-frequency tones.
- Use explicit OFF, ARMING, ON, STOPPING and UNKNOWN states. Require deliberate enabling per channel. A disconnect during output leaves the physical state UNKNOWN until confirmed. Never indicate confirmed OFF solely because a command was sent. Presets and reconnects do not rearm.
- Uncalibrated operation displays digital amplitude and hardware attenuation independently. Leave absolute power unavailable outside the validated profile.

**Acceptance scene.** In simulation set two offsets and unequal levels, start both, then interrupt the host. Verify UNKNOWN, disarmed reconnect and no silent cross-channel changes. Verify global off during a sweep and an open settings editor.

## 5 · Platform validation before full implementation

Task P1 must demonstrate two independently launchable windows on each target with a synthetic 4096-point dual trace, a marker, unit-aware entry, resizing, keyboard navigation and accessible global off. Target 30 display updates per second for 60 seconds. Measure actual frame rate, input delay, allocations and dropped display frames separately from acquired samples. Record OS, GTK, SDK, packages and graphics backend. This is a target, not a benchmark result.

Use a renderer abstraction. Test MAUI GraphicsView or another measured drawing surface on both platforms. Retain peak extrema during display decimation. Never use decimated data for measurements. If a control fails, isolate a platform-specific handler and repeat the test. Keep unsupported features visible in the platform matrix. Do not claim Linux readiness from a Windows build.

At release, repeat the tests with both clients open against one host. Check native library packaging, user permissions, presets, local IPC, SCPI, recovery and offline startup separately on each OS. Physical validation is a separate operator-run step.
