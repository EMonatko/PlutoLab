# Calibration validation

After calibrating, the run measures points **halfway between** the calibration points. They are not used to build the
tables.

For each category (RX gain, TX attenuation, flatness) it reports the maximum absolute, mean and standard deviation of
the corrected error, the maximum uncorrected error, the number of failed points, and pass or fail. A point fails when
it cannot be measured or corrected, or exceeds the limit: 0.5 dB for gain and attenuation, 1.0 dB for flatness.
Repeatability is the standard deviation of repeated reference measurements.

A pass means the corrections predict this loopback path at this time. It says nothing about absolute power.

## Simulation evidence

`tests/PlutoLab.Tests/SelfCalibrationTests.cs` injects RX gain and TX attenuation errors, frequency response, drift,
noise, compression and communication failure into the simulator and checks that corrections reduce the errors, that bad
data is rejected, that outputs end off and that no absolute calibration is claimed. These are simulated results, not
hardware measurements.
