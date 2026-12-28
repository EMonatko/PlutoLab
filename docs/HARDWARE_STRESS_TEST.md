# Stress testing

## Command line

    dotnet run --project tests/PlutoLab.Hardware.StressTests -- --mode sim --profile smoke
    dotnet run --project tests/PlutoLab.Hardware.StressTests -- --mode rx  --profile quick
    dotnet run --project tests/PlutoLab.Hardware.StressTests -- --mode loopback --profile smoke
        --confirm-loopback --external-atten 30 --serial <serial>

Options: `--duration`, `--scale`, `--seed`, `--only`, `--out`, `--uri`, `--help`. Exit code 0 pass, 1 fail, 2 could not
start, 3 hang. Stop any instrument host first.

Profiles: smoke 5 min, quick 30 min, standard 2 h, full 8 h, endurance 24 h, custom. A workload stops at its iteration
target or its time share; a run that did not reach every target says so.

## Modes

| Mode | Transmits | Needs |
|---|---|---|
| sim | no (simulator) | nothing |
| rx | no: transmit calls are blocked in the harness | a Pluto |
| loopback | **yes** | TX1 -> attenuator (at least 18 dB) -> RX1, confirmation, matching serial |

The Diagnostics page starts the same engine on the host's device under an exclusive reservation; it runs the device
workloads only (lifecycle, concurrency, communication and SCPI need the command line). **All RF Off** aborts it.

## Output

`report.html` (with graphs), `results.json`, `samples.csv`, written after every workload. They contain the device
serial for hardware runs, so keep them out of the repository (`stress-results/` is ignored).

A run stops at once when the device can no longer be opened, and at 75 °C. A workload stops after five failures in a row.

## Not covered

Latency injection, cable pulls, Linux, TX2/RX2 on hardware, comparison with a calibration baseline, sample-drop
detection (libiio gives no timestamps), context and buffer counts (not observable).
