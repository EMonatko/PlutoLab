# libiio reliability

Installed: libiio 0.26 (tag a0eca0d) on Windows; 0.25 in the Linux container used earlier. Not upgraded.
The wrapper is `src/PlutoLab.Libiio` (`Native.cs` P/Invoke, `LibiioPluto.cs`).

## Rules the driver follows

- One lock around every use of the context, including `Dispose`; a disposed device throws `ObjectDisposedException`.
- A constructor that fails destroys its context.
- Negative returns from attribute writes, refill and push become `IOException` with the code.
- I/O timeout 3 s. No automatic retries.
- The RX buffer is dropped on retune, TX start, TX off and after 250 ms without a refill, so queued samples are not
  served. The first refill of a new buffer is discarded.
- A cyclic TX buffer is destroyed before a new one and on TX off.

## Reviewed, unchanged

Handles are `IntPtr` under one owner, not `SafeHandle`. Cancellation is checked before a refill; a refill in progress
ends by the 3 s timeout (`iio_buffer_cancel` is not used). Sample layout is read through `iio_buffer_first` and `step`.
The behaviour of `-32` after a lost link was observed once (BUG008); no reconnect is attempted.

Defects found are in the [bug tracker](BUG_TRACKER.md).
