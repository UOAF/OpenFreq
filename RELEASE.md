## Notes for the next release

- Fixed a bug that could corrupt the Tacview stream on reconnect.

- Reworked the noise model based on ITU-R P.372-18 and other sources.
  The newer (and hopefully more accurate) model gives radios 2-4x longer range when unobstructed.
  Fighter to AWACS comms should mostly be limited by the horizon now.

- Switch to bilinear terrain sampling to match BMS visuals
  and slightly increase accuracy.
