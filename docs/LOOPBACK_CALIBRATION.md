# Loopback measurement

One measurement: outputs off, set RX, start a CW tone, capture several FFT frames, outputs off.

## Frequency plan

With `m` = about half the CW offset in FFT bins, the TX tone is at `+2m` from the TX LO and the RX LO is `3m` below the
wanted frequency. In the received spectrum:

| Product | Position |
|---|---|
| Wanted tone | +3m |
| TX carrier leakage | +m |
| Image | -m |
| Second harmonic | +5m |
| Receiver DC | 0 |

All are on exact bins, so none lands on the wanted tone. A flat-top window is used.

## Recorded per measurement

Tone level (linear power averaged over frames), standard deviation, SNR against the median bin, image, leakage,
harmonic, DC, noise per bin, peak sample and temperature. These impairments are **combined loopback** figures.

## Rejection

A measurement is not used when samples clipped, the peak is above -3 dBFS, or the tone is less than 30 dB above the
noise. Compression is checked separately: at the strongest level used, 6 dB more TX attenuation must give 6 ± 1 dB.
