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

**Reproduced, 2026-12-28** (same options and seed, after the device was reconnected):

- `rx-stream` iteration 24: writing `sampling_frequency=7126782` failed with -10053 (connection aborted), then no IIO
  context. The RX buffer had already been destroyed before the write (`ConfigureRx`).
- Again no ping and no Pluto USB device on the PC, still so more than a minute later.
- Before the run the device showed 2400 MHz and 30.72 MS/s instead of the values set before the first failure, which
  suggests it had restarted in between.
- Seen twice out of two hardware stress runs, both at a sample-rate write. Root cause unknown: device hang, power
  supply or PlutoLab's sequence of calls have not been told apart.

**Rate-only check, 2026-12-28:** 31 `sampling_frequency` writes from 2.5 to 61.44 MS/s with `iio_attr` (not
PlutoLab), about 2.5 s apart, a new context per call, no RX buffer streaming, including both failing values: all
accepted, device reachable throughout. So a slow rate change alone, at those values, did not trigger it. Not yet
tried: rate changes right after streaming, fast changes, one long-lived context. Whether the USB port or supply
differed from the failed runs was not recorded.

**Reproduced without PlutoLab, 2026-12-28:** the same rate list with `iio_readdev` capturing 16384 samples before each
`iio_attr` rate write (separate processes, so the capture had ended before the write). Nine capture-and-change steps
passed; the tenth (30.72 to 4 MS/s) failed: `-32` broken pipe writing `sampling_frequency`, then no context, no ping.
The same 30.72 to 4 MS/s step had passed without a capture. PlutoLab's code is therefore not needed to trigger it,
which points at the device, its firmware (v0.39), its power or the USB link. One trial of each variant; which of
these it is remains unknown.

After this failure the PC still listed the Pluto's USB devices (mass storage, serial console, RNDIS, IIO) with the
adapter up at 192.168.2.10, yet 192.168.2.1 did not answer ping about two minutes later. In the second stress failure no
Pluto USB device had been listed. The serial console has not been read.
