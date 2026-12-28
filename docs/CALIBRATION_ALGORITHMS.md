# Calibration algorithms

`L` is the measured tone level in dBFS. Corrections are values to add to a reading.

| Table | Correction | Reference state |
|---|---|---|
| Relative RX gain at G | (G - Gref) - (L(G) - L(Gref)) | 40 dB gain |
| Relative TX attenuation at A | -(A - Aref) - (L(A) - L(Aref)) | 30 dB attenuation |
| Combined flatness at f | -[(L(f) + loss(f)) - (L(f0) + loss(f0))] | centre frequency f0 |

`loss(f)` is the attenuator plus the interpolated cable profile.

**Overlapping ranges.** Where the primary setting of the other knob clips or is buried in noise, another setting is used
and linked through a point that is valid in both.

**Interpolation** is linear between calibrated points. Outside the calibrated range there is no correction.

**Temperature.** Least-squares slope of the repeated reference measurement against temperature; it is combined TX+RX
drift and is valid only inside the observed temperatures.

Services, in `src/PlutoLab.Core/SelfCalibration`: `SelfCalibrationService` (sequence and safety),
`LoopbackCalibrationService`, `RxGainCalibrationService`, `TxAttenuationCalibrationService`,
`FrequencyFlatnessCalibrationService`, `TemperatureCompensationService`, `CalibrationValidationService`,
`CalibrationProfileRepository`.
