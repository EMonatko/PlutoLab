# Architecture

UI source of truth: [PlutoLab-Design.md](PlutoLab-Design.md) (framework superseded by [ADR 0001](adr/0001-avalonia-ui.md)).

```mermaid
flowchart LR
    App1[PlutoLab.App, PC 1] -- pipe or TCP --> H
    App2[PlutoLab.App, PC 2] -- TCP + token --> H
    ATE[ATE script] -- SCPI 5025 / 5026 --> H
    H[PlutoInstrument.Host] --> S[HardwareSession] --> I[Instrument]
    I --> D{IPlutoDevice}
    D --> Sim[SimulatedPluto]
    D --> L[LibiioPluto] -- USB or LAN --> P[(Pluto)]
```

| Project | Holds | References |
| --- | --- | --- |
| `PlutoLab.Core` | DSP, sweeps, measurements, waveforms, calibration, `Instrument`, session, SCPI, clients | none |
| `PlutoLab.Libiio` | libiio adapter | Core |
| `PlutoInstrument.Host` | Process, listeners, safety flags | Core, Libiio |
| `PlutoLab.App` | Avalonia views, view models, DI | Core only |

Rules: RF and DSP logic stays in Core. The app never references libiio. Outputs start off and are never
restored by reconnect, reset or preset.

RX and TX share the AD936x sample clock: an active output fixes the analyzer's rate, so the two PCs are not
fully independent.
