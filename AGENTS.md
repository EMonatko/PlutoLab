# Agent instructions

- Read [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/PROJECT_STATUS.md](docs/PROJECT_STATUS.md) first.
- One task at a time: `plutolab-prompts/NEXT.txt` names it (local pack, not committed).
- Keep measured, simulated and unverified results distinct. Never invent dBm or hardware support.
- No firmware or boot-setting changes, and no live transmission, without the owner's explicit approval.
- No new RF features until GUI, remote connectivity and hardware integration work.
- A task is Accepted only with a step note in `docs/steps/`, its documents and recorded test results.
- Verify: `dotnet build PlutoLab.slnx` and `dotnet test PlutoLab.slnx`.
