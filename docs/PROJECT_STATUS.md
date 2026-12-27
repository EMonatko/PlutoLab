# Project status

Stages: **NS** not started · **IP** in progress · **Impl** implemented · **Sim** simulation tested ·
**HW** hardware tested · **Doc** documentation completed · **Acc** accepted.
`✓` done, `part` partly, `–` not done, `n/a` does not apply. **Accepted needs every applicable column.**

| Task | Title | State | Impl | Sim | HW | Doc | Acc | What is missing |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 00 | Reference audit | IP | – | n/a | n/a | – | – | `REFERENCE.md` |
| 01 | Portable solution | IP | ✓ | ✓ | n/a | part | – | Logging; step note |
| P1 | Desktop compatibility | IP | ✓ | ✓ | n/a | ✓ | – | Keyboard, resize, native Linux desktop, 30 fps |
| W1 | Agent roles | NS | – | n/a | n/a | – | – | All |
| 02 | Device model and simulator | IP | ✓ | ✓ | n/a | – | – | `DEVICE.md` |
| 03 | Device ownership | IP | ✓ | ✓ | part | part | – | `HOST.md`, client-loss tests |
| 04 | Spectrum engine | IP | ✓ | ✓ | part | – | – | `DSP.md` |
| 05 | Analyzer screen | IP | part | part | part | – | – | Split view, gap/stale UI, `SA.md` |
| 06 | Stitched and zero-span sweeps | IP | ✓ | ✓ | part | – | – | Interrupted-sweep test, docs |
| 07 | Traces and markers | IP | part | ✓ | – | – | – | 12-marker table, trace math, presets |
| A1 | Channel power, OBW, ACPR | IP | ✓ | ✓ | – | – | – | Results panel, doc |
| A2 | CRR, IRR, harmonics, IMD | IP | ✓ | part | – | – | – | Harmonic/IMD tests, doc |
| A3 | Dual-channel gain and phase | IP | part | ✓ | – | – | – | View, flatness, doc |
| A4 | Waterfall, IQ, playback | IP | part | part | – | – | – | All UI |
| 08 | CW and two-tone generation | IP | ✓ | ✓ | – | – | – | `SG.md` |
| 09 | Generator panel | IP | part | part | – | – | – | Keypad, presets, sweep UI, `SG.md` |
| 10 | Sweeps and lists | IP | ✓ | part | – | – | – | Doc |
| G1 | Analog and pulse | IP | ✓ | ✓ | – | – | – | Doc |
| G2 | Digital modulation | IP | ✓ | part | – | – | – | Constellation view, doc |
| G3 | Arbitrary and noise | IP | ✓ | part | – | – | – | Import UI, doc |
| U1 | Panel polish | NS | – | – | n/a | – | – | All |
| 11 | SCPI server | IP | ✓ | ✓ | part | – | – | `SCPI.md` |
| 12 | Analyzer SCPI | IP | ✓ | ✓ | part | – | – | `SCPI-SA.md`, command verification |
| 13 | Generator SCPI | IP | ✓ | ✓ | – | – | – | `SCPI-SG.md`, command verification |
| 14 | Joint operation | NS | – | – | n/a | – | – | ATE client, `MVP.md` |
| W2 | Parity gaps | NS | – | – | n/a | – | – | All |
| 15 | Discovery | IP | part | – | ✓ (1R1T) | – | – | Fixtures, `HARDWARE.md` |
| 16 | Dual RX streaming | IP | ✓ | part | part (1 RX) | – | – | Second RX on hardware |
| 17 | Dual TX and shutdown | IP | ✓ | part | **–** | – | – | Never run on hardware; safety doc |
| 18 | Calibrated power | IP | ✓ | ✓ | – | – | – | `CALIBRATION.md`, real profile |
| 19 | Calibration wizard | NS | – | – | – | – | – | All |
| C1 | IQ, phase, frequency calibration | IP | part | ✓ | – | – | – | Phase, clock, temperature |
| 20 | Benchmarks | NS | – | – | – | – | – | All |
| 21 | Packaging | IP | part | n/a | – | part | – | Clean-machine install, ARM64 run |
| T1 | RF test plan | NS | – | n/a | n/a | – | – | All |

No task is Accepted. Hardware tested so far: PlutoSDR Rev.B (AD9363A), firmware v0.39, **1R1T**, receive only.
2T2R is simulation only. No output has been enabled on hardware. No absolute power has been verified.
