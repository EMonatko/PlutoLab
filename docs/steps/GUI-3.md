# GUI step 3: display modes

- Spectrum, waterfall, spectrum + waterfall, zero span, IQ time domain and IQ constellation.
- IQ views use the first 2048 samples of the same frame as the spectrum, sent only when asked (`SNAP IQ`).
  Stitched sweeps have no single IQ record.
- Waterfall: history duration, four palettes, automatic or manual colour scale, pause, clear, RX selection,
  timestamps, CSV export. At most 1000 rows are kept and 300 drawn; a settings change starts a new history.
- Zero span restores the previous span on leaving.

Results: `dotnet test`: 69 passed. Not checked by hand or on hardware.
