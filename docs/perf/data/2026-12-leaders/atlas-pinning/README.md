# Atlas-pinning experiment (recorded as run)

`instrumentation.patch` and `atlas_exp.py` are the experiment exactly as it was run for Gap 1 of
`docs/perf/2026-12-leaders-comparison.md`, kept so `results.json` can be traced to its source. They are not maintained
tools and are not corrected after the fact. Two known limits, neither of which affects the recorded runs:

- With `EXP_PURGE_PROBE` set, `atlas_exp.py` reads `afterPurge` a fixed 3 s after asking for a purge, without waiting
  for the render thread's `purgeUnlocked` record, so that reading may predate the purge. No record in `results.json`
  carries an `afterPurge` reading, and no figure in the report uses one. The GPU-cache conclusions come from the
  per-frame `framesStatsTimeline` records and the forced-frame readings (`afterProbeFramesMB`).
- In `instrumentation.patch`, `NTILDE_EXP_EVICT_STALE=1` without `NTILDE_EXP_ATLAS_STATS` would keep tracked pictures
  forever, because cleanup sits behind the stats-path check. Every recorded run set `NTILDE_EXP_ATLAS_STATS` (`atlas_exp.py:42`).
