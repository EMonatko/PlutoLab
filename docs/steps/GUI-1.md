# GUI step 1: engineering numeric input

## What was built

- `PlutoLab.Core/Engineering.cs`: units, parsing, formatting and limits, independent of the UI.
- `EngineeringNumericInput` with `EngineeringInputViewModel`, replacing the plain text fields in both instruments.
- Limits follow the connected device, TX sample rate, waveform kind, digital offset and last RX sample rate.
- Auto / Off / Zero span selectors replace typed zeros for RBW, VBW and span.
- An unapplied or rejected entry stays visible with its reason; RBW also shows the actual value.
- The libiio adapter now tunes before setting RX gain and re-reads the gain range, which depends on the LO band.
  A retune to a band that cannot do the current gain now fails with the allowed range.

## Results

- `dotnet test PlutoLab.slnx -c Debug`: 62 passed, 0 failed.
- Simulation screenshots of both views checked at 1440×900.

## Not checked

- Hand use of keyboard, wheel and unit selector.
- The gain/retune change on hardware.
- Window sizes below 1440×900; Linux.

## Limits

- No calibration or settings screens exist yet, so the control is used in the analyzer and generator only.
- The host reports actual values only for RBW, sample rate and LO; other fields show the accepted setting.
- Fields for modulation and pulse parameters arrive with step 5.
