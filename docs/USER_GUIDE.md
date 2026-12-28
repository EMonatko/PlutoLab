# User guide

## Start

1. Hardware: run `PlutoInstrument.Host --uri ip:192.168.2.1` (add `--allow-tx` only when you intend to transmit).
2. Run `PlutoLab.App --connect local`. Without a host, the app starts in simulation and says so.
3. Second PC: start the host with `--lan --token <8+ characters>` and choose **Remote** in the app.

## Entering values

Type a value, with or without a unit (`2.4 GHz`, `100k`), and press Enter. Esc reverts. The −/+ buttons, arrow keys
and the mouse wheel (focused box only) apply immediately, including while RF is on.

## Analyzer

| Task | How |
| --- | --- |
| Acquire | Run, Single, Hold |
| Views | Display list: spectrum, waterfall, both, zero span, IQ time, constellation |
| Markers | Markers group: Add, peak searches, delta. Click to place, drag a diamond, ←/→ to step |
| Measure | Measurements group: channel power, occupied bandwidth |
| Export | Display group (trace), waterfall toolbar (history) |

## Generator

Pick the waveform per channel; only its inputs are shown. Previews are calculated, not measured. A channel is on
only when its header reads **RF ON**. **Run sweep** turns that output on.

## Keys

F9 controls · F10 graph only · F11 full screen · F12 all RF off.

Levels are dBFS unless a matching calibration profile is loaded. Markers belong to the connection and are cleared
by reconnecting.
