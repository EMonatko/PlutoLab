# GUI step 2: spectrum analyzer markers

## What was built

- Up to 12 markers, each on the RX1 or RX2 trace, sent in the same snapshot as the trace they read.
- Diamonds on the trace with non-overlapping labels; click to place, drag to move.
- Peak, next, left and right peak; delta with a reference diamond; to center; to reference level.
- Marker table with per-marker visibility; optional cursor lines, off by default.
- A marker outside the span is reported as off screen and not drawn.
- SCPI additions: `CALCulate:MARKer#:TRACe`, `:STATe`, `:AOFF`.

## Behaviour change

Markers now read the displayed points, the same data as `TRACe:DATA?`, instead of the full FFT. Noise density
(`:NOISe?`) still uses every bin.

## Results

- `dotnet test PlutoLab.slnx -c Debug`: 67 passed, 0 failed.
- Simulation screenshot with three markers on two channels checked at 1440×900.

## Not checked

- Click, drag and arrow keys by hand.
- Markers on hardware; zero span by eye.

## Limits

- Markers belong to the client connection, so reconnecting clears them.
