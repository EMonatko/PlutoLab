# PlutoLab

Spectrum analyzer (PlutoSA) and signal generator (PlutoSG) for the ADALM-Pluto / Pluto+ SDR, built on .NET 10 and Avalonia (Windows, Linux).
One host process owns the device; panels and ATE scripts share it over a local pipe and SCPI.

**Status:** early. See [docs/PROJECT_STATUS.md](docs/PROJECT_STATUS.md) for what is verified and what is not.
Levels are dBFS unless a matching calibration profile is loaded.

## Run

```
dotnet test PlutoLab.slnx
dotnet run --project src/PlutoLab.App                                         # UI, built-in simulation
dotnet run --project src/PlutoInstrument.Host -- --uri ip:192.168.2.1         # hardware, receive only
dotnet run --project src/PlutoLab.App -- --connect local                      # UI on that host
```

A second PC: start the host with `--lan --token <8+ characters>`, then choose **Remote** in the app.
The link is not encrypted, so use it on a trusted network only.

Hardware needs [libiio](https://github.com/analogdevicesinc/libiio/releases) 0.x.
SCPI listens on loopback: analyzer 5025, generator 5026. Publishing: [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md).

## Transmitting

Live TX is refused unless the host was started with `--allow-tx`. Before enabling it, make sure you are allowed to transmit on that
frequency, and never cable TX to RX without enough attenuation: it can damage the receiver.
