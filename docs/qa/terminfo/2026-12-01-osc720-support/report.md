# OSC 720 viewport and saved-line effects

The direct-local macOS App supports the bounded rxvt-unicode effect for `extensions.osc720-scroll-up`. The [previous run](../2026-11-17-osc720-qualification.md) measured the effect as unsupported. [Legacy v8](../2026-11-28-legacy/report-v8.md) replaces that owned verdict across the same 17 requirements.

| Request | View offset above the live line | Saved rows |
| --- | --- | --- |
| Bare OSC 720 | 0 → 0 | 30 → 30 |
| OSC 720 with zero or empty count | 0 → 0 | 30 → 0 |
| OSC 720 with count 3, BEL and ST | 0 → 3 | 30 → 30 |
| OSC 720 with count 100000 | 0 → 30 | 30 → 30 |
| OSC 720 with count 2 while already scrolled | 3 → 5 | 30 → 30 |

Every case preserved the cursor and live screen. The unmarked write, routed wheel motion and ED 3 produced their expected control effects. The grader verifies the restored fixture and reuses the [versioned protocol contract](../../../../scripts/terminfo/osc720-contracts.mjs).

The pinned terminfo.dev 4.0.0 fixture uses the bare form. Its terminal path concludes inconclusive, and its Termless callback over the measured viewport concludes unsupported. The same-run stock collector also marks this case inconclusive. The owned grade covers the documented forms with a semicolon, plus the reference parser's unchanged bare form.

The App applies positive counts to the main-screen viewport in a direct-local session. The parser routes complete zero and empty counts through the saved-line erase operation. Focused tests cover decimal parsing, clipped payloads across checkpoint restore, and queued requests followed by more output. Newer user input, screen switches and history replacement invalidate stale moves. The retained measurement covers the stored viewport and screen on macOS. Remote and mux viewports, native pixels, OSC 721 and other platforms remain outside this run.

[Measurement and cleanup receipt](summary.json) · [Per-experiment report](report.json) · [Archive digest](manifest.json) · [Earlier attempts](attempts.json)

```sh
node scripts/terminfo/evidence-store.mjs fetch docs/qa/terminfo/2026-12-01-osc720-support/
node --test scripts/terminfo/osc720-support-publication.test.mjs
```
