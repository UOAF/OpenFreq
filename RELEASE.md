## Notes for the next release

- Fixed a bug that could corrupt the Tacview stream on reconnect.

- Reworked the noise model based on ITU-R P.372-18 and other sources.
  The newer (and hopefully more accurate) model gives radios 2-4x longer range when unobstructed.
  Fighter to AWACS comms should mostly be limited by the horizon now.

- Switch to bilinear terrain sampling to match BMS visuals
  and slightly increase accuracy.

- Reflections off water now fade at the real rate and to the full depth.
  Before, the client sampled the fades only a few times per second, so fast fades
  lost about half their depth, or became slow pulses at the wrong rate.
  The RX log line no longer includes the reflection in its SNR.
  Instead it shows the reflection strength, the depth of a null, and how fast the nulls come.
  So the SNR in RX lines from older versions can be lower over water.

- A new "RX end" log line at the end of each received transmission shows the deepest
  water reflection fade and the lowest C/N that the listener heard.
