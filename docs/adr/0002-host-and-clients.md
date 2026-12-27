# ADR 0002 — One host owns the device; clients use one request protocol

Status: accepted.

- `HardwareSession` (Core) is the only owner of a connection; the libiio factory is injected by the host.
- `IInstrumentClient`: `SimulatedInstrumentClient` (in-process, cannot open hardware), `LocalInstrumentClient`
  (current-user pipe / Unix socket), `RemoteInstrumentClient` (TCP, default port 5027).
- All three go through `RequestHandler`, so behaviour is identical.
- TCP binds to loopback. `--lan` requires a token. The token and traffic are **not encrypted**: trusted LAN only.
  SCPI ports have no authentication; `--lan` exposes them too.
- Transmission needs the host flag `--allow-tx`. No client can switch it on.
- Deviation from the design: the app no longer launches as two processes; `--view sa|sg` opens either view.

Not built yet: exclusive RX/TX control claims for two PCs. Today any client can change either side.
