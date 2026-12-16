# VRAM line: reading the probe's records (2026-11-13)

Read-only scripts over the performance probe's CSVs in
`<测试副本>[ RT2]\BepInEx\KKS_RTBridge_perf\`. No game needed.

- `census_top.py` - the heaviest census moments over every session, and the sum by maker over the heaviest 40.
- `census_sessions.py` - one line per session: its heaviest moment, by maker bucket (card textures, normal maps,
  the game's composites, unattributed assets, cameras, the bridge). Shows whether BC7 took effect.
- `census_moment.py <textures_*.csv> [HH:MM:SS]` - one moment in full: maker x RT/Texture2D x whether anything
  uses it, and the groups that repeat (dedup candidates).
- `perf_peak.py [glob]` - each session's peak `vram_used_mb` with the texture breakdown on the same row.

Caveat the numbers carry: the census counts bytes from format x size x mips x samples. At the 17-character
moment of 2026-11-13 it came to 21.8 GB of textures while the process held 13.8 GB of video memory. Census MB
ranks and attributes; it does not measure what a change saves. For that, compare `vram_used_mb` on the same
route, before and after.
