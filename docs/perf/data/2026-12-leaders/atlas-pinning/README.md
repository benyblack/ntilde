# Atlas-pinning experiment (recorded as run)

`instrumentation.patch` and `atlas_exp.py` are the experiment exactly as it was run for Gap 1 of
`docs/perf/2026-12-leaders-comparison.md`, kept so `results.json` can be traced to its source. They are not maintained
tools and are not corrected after the fact. Two known limits, and what each means for the recorded runs:

- Run 4 was run with `EXP_PURGE_PROBE` set. Its `afterProbeFramesMB` values correspond to the script's `afterPurge`
  reading: it asks for `PurgeUnlockedResources`, forces frames with a small `cat`, and reads memory a fixed 3 s later,
  without waiting for the render thread's `purgeUnlocked` record. So that reading cannot tell a redraw from the purge,
  and the purge may not have run yet. The report's evidence that a redraw alone releases the GPU uploads is the other
  run-4 readings, `afterCatMB` and `after30sMB`. Its `framesStatsTimeline` shows a frame that came on its own after the
  burst, before any probe. The probe reading only confirms them.
- In `instrumentation.patch`, `NTILDE_EXP_EVICT_STALE=1` without `NTILDE_EXP_ATLAS_STATS` would keep tracked pictures
  forever, because cleanup sits behind the stats-path check. Every recorded run set `NTILDE_EXP_ATLAS_STATS` (`atlas_exp.py:42`).
