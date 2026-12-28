# Bug tracker

Found in the C3 review and stress runs. "Fixed" means a regression test failed before the fix and passes after it.

| ID | Defect | Where | Root cause | Test | State |
|---|---|---|---|---|---|
| 001 | Changing a setting during an acquisition could deadlock other callers | PlutoLab | The retry recursed while holding the settings lock | `BUG001_…` | Fixed |
| 002 | Use of a closed device touched freed libiio memory; the test run did not return | PlutoLab driver | No disposed check; dispose was not locked | `BUG002_…` (hardware) | Fixed |
| 003 | Each failed open leaked the libiio context (95 MB over 3000 opens) | PlutoLab driver | Constructor did not destroy it on failure | `BUG003_…` | Fixed |
| 004 | An unauthenticated client could send an endless line that was buffered | PlutoLab host | Unbounded line reader | `BUG004_…` | Fixed |
| 005 | Old RX samples after a pause or after TX off (level unchanged after a 40 dB gain step) | PlutoLab driver on libiio buffering | Queued kernel buffers were handed out | `BUG005_…` (hardware) | Fixed |
| 006 | Two sweeps could start at once | PlutoLab | Check and start were not atomic | `BUG006_…` | Fixed |
| 007 | `*RST` on the analyzer switched off and reset the generator, and the reverse | PlutoLab SCPI | One reset for both | `BUG007_…` | Fixed |
| 008 | The Pluto became unreachable during a receive-only stress run | **Unknown** | Not established | none | **Open** |

Also changed without its own test: unauthenticated network clients are now dropped after 10 s.

## BUG008

- Run: receive-only, profile smoke at scale 0.02, seed 1, 2026-12-28.
- About 40 iterations into `rx-stream`: writing `sampling_frequency=9120144` returned -32 (broken pipe), then no IIO
  context could be opened. Afterwards the device did not answer ping and no Pluto USB device or network adapter was
  visible on the PC.
- Not distinguished: cable or power removed, device reboot or hang, USB or network change on the PC, or a fault
  provoked by PlutoLab (rapid context open/close and rate changes came before it).
- The RX settings could not be restored. Nothing was transmitted.
- Next: check cable and power, note whether the Pluto had rebooted (`uptime` over SSH), then rerun with the same seed.
