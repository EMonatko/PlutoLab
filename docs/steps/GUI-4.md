# GUI step 4: analyzer control organization

- Collapsible sidebar with Frequency, Amplitude, Bandwidth, Sweep, Trace, Detector, Markers, Measurements,
  Display, Trigger and Calibration groups.
- Status strip: overload/clipping, failed segments, stale data, sample rate, actual RBW, acquisitions/s, CAL/UNCAL.
- New: start and stop, FFT window (`PLUTolab:WINDow`), min hold, channel power and occupied bandwidth results.
- F9 controls, F10 graph only, splitter between spectrum and waterfall.
- Input attenuation and triggering do not exist in this backend and are labelled as such.

Results: `dotnet test`: 69 passed. Simulation screenshots at 1440×900. Keys and splitter not tried by hand.
