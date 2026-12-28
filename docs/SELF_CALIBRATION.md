# Self calibration

Loopback calibration without external instruments. It produces **relative** corrections only.
Verified in simulation; it has not been run on a physical Pluto.

## Connection

    Pluto TX1 -> fixed 30 dB attenuator -> SMA cable -> RX1

Remove antennas from both ports. TX2/RX2 can be chosen on a 2R2T device.

## Using the Self Calibration page

1. Connect the hardware shown in the diagram. Enter the attenuator value and, if known, the cable loss (`MHz:dB; MHz:dB`).
2. Check the sweep ranges. The estimate shows the number of measurements.
3. Tick the confirmation. It is cleared after every change and every start.
4. Start. A host started without `--allow-tx` refuses to run.
5. Pause, resume or abort at any time. **All RF Off** (F12) also aborts.
6. Read the results and graphs, then activate or roll back profiles.

The run reserves RX and TX: analyzer, generator, SCPI changes and device reconnect are refused until it ends.
The outputs are switched off after each measurement and at the end; a previously active output is not restored.

## Safety checks before any transmission

- operator confirmation;
- channels exist on this device and settings are within its limits;
- full TX power (8 dBm assumed) through the external loss alone stays at or below -10 dBm at the receiver;
- probe at maximum TX attenuation and minimum RX gain;
- manual RX gain (the driver sets it; AGC is not used).

During the run it stops on communication loss, temperature above 75 °C, an overloaded probe,
a failed reference measurement or compression.

## Profiles

JSON files on the host, in the user's application data under `PlutoLab/calibration`. A profile holds serial, firmware,
date, channel mapping, temperature, settings, path loss, every raw measurement, correction tables, their valid ranges
and the validation result. It can only be activated on the same device and firmware.

## Limitations

- **The active profile is recorded but not yet applied** to analyzer or generator readings.
- No absolute dBm: that needs an independent reference (see the reference calibration in `Calibration.cs`).
- TX and RX frequency response and temperature drift cannot be separated in a loopback.
- Corrections are not combined across frequency, gain and temperature: gain and attenuation tables are taken at the
  centre frequency of the sweep.
- Drift is fitted only if the temperature changed by at least 3 °C during the run.
