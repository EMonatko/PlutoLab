# GUI steps 5 and 6: generator controls and previews

- Inputs grouped by purpose and shown only for the selected waveform; TX1 and TX2 configured independently with
  the shared LO and sample rate at the top.
- New in the backend: pulse delay, PM deviation, roll-off, second-tone level and phase, arbitrary IQ upload
  (`PLUTolab:SOURce#:ARB:CLEar/APPend/COMMit`).
- Single-pass sweep with direction and log spacing. Starting it turns that output on.
- Preview modes: spectrum, time, envelope, I/Q samples, constellation. Pulse views are annotated. Previews are
  calculated from the settings and labelled as not measured.
- RF state per channel, red outline while on, clipping and shared-resource warnings.

Not supported and labelled so: burst count, rise/fall shaping, selectable data patterns, other AM/FM/PM
modulating shapes, continuous sweep, triggering. Not offered: noise types other than Gaussian.

Results: `dotnet test`: 74 passed. Not tried by hand; none of the new waveforms has been transmitted.
