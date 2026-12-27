# Project status

| Area | Tasks | State |
| --- | --- | --- |
| Core: device model, simulator, DSP, sweep, traces, markers, measurements | 02, 04, 06, 07, A1–A3 | Unit-tested in simulation |
| Generator: CW, two-tone, AM/FM/PM/pulse, digital, noise, arbitrary, sweeps | 08, 10, G1–G3 | Unit-tested in simulation; no RF output measured |
| Host, local IPC, SCPI | 03, 11–13 | Tested in simulation; analyzer SCPI exercised on hardware |
| libiio discovery and RX | 15, 16 | Exercised on a PlutoSDR Rev.B (1R1T, firmware v0.39) over USB network |
| libiio TX | 17 | Written, never run on hardware |
| Calibration, IQ correction | 18, C1 | Unit-tested with synthetic data; no real calibration; no wizard UI |
| MAUI panels | 05, 09, U1, P1 | Not started |
| Linux | P1, 21 | Not built or run |
| 2R2T hardware paths | A3, 16, 17 | Simulator only |

Levels on hardware are dBFS. No absolute power has been verified.
