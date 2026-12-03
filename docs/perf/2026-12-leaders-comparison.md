# Ntilde vs Ghostty vs iTerm2: performance on macOS (December 2026)

Measured 2026-12-02 on one Apple Silicon Mac. The question was whether performance is where Ntilde's remaining
gap to the market leaders lies, now that compatibility is roughly at parity (Core comparison: Ntilde 64, Ghostty 64,
iTerm2 49 supported rows).

**Short answer: partly.** Two gaps are large and users will notice them. One is moderate. Startup and baseline
memory are not gaps.

| Rank | Gap | Ntilde (AOT) | Ghostty 1.4.0 | iTerm2 3.7.9 | Will a user notice? |
|---|---|---|---|---|---|
| 1 | **Memory blow-up after colour-dense or CJK output** | 20 MB of attribute-dense output → **5.6 GB** footprint, still 5.6 GB after 30 s idle; end of a session with about 0.9 GB of output **764 MB** | end of session 327 MB | end of session 338 MB | Yes: GBs from a TUI-style workload, swap pressure |
| 2 | **Bulk output throughput** | 25–57 MB/s | 140–239 MB/s (**2.4–9.3× faster**) | 4–34 MB/s | Yes: a 50 MB build log takes 1.6 s vs 0.23 s |
| 3 | **Key-to-screen latency** (re-measured, see §2) | 44.7 ms median, 66.1 ms p95 | 33.7 / 63.8 ms | **31.9 / 51.1 ms** | Sensitive typists: +13 ms vs iTerm2, +11 ms vs Ghostty, but sessions vary widely |
| 4 | Cold start (exec → first output on screen) | 375 ms | 318 ms | 699 ms | Barely: +57 ms vs Ghostty, faster than iTerm2 |
| 5 | Frame pacing under output | ~60 updates/s, 4–16% skipped 60 Hz updates, no stall ≥ 50 ms | same band | worst (36% skipped, 21 updates/s under a flood) | No measurable gap at the resolution available |
| — | Baseline memory | **175 MB idle, 226 MB with 4 tabs** | 230 / 260 MB | 281 / 304 MB | No gap: Ntilde is lowest |

Gap 1 now has a confirmed cause and a fix: benyblack/ntilde#1159 was folded into #1158, which merged into `main` as
`9b11d0a3` after these measurements. With it, the dense and CJK cats settle at 0.24 and 0.35 GB instead of 2.2–5.3 GB;
see Gap 1, "Fixes".

The latency row is the re-measurement with the corrected harness (`f23d620f1`, 2026-12-03). The first harness's latency
figures carried a measured 11.8 ms offset, the same for every app; both sets are in section 2.

Ntilde means the NativeAOT publish of `main` at `0e635309` throughout: that is what releases ship
(`PublishAot` in `src/Ntilde.App/Ntilde.App.csproj:11`). The plain `scripts/build.sh build -c Release` output is a JIT
build. It is reported too, because its startup is very different.

---

## 1. Setup and method

### Machine and apps

| | |
|---|---|
| Hardware | Apple M5 Max (18 cores), 36 GB RAM; built-in Liquid Retina XDR (120 Hz) plus two LG UltraFine 5K (60 Hz) |
| OS | macOS 27.0.1 (26A434) |
| Ntilde | `main` @ `0e635309`. **AOT**: `scripts/build.sh publish src/Ntilde.App/Ntilde.App.csproj -c Release -r osx-arm64 --self-contained true -p:PublishAot=true -p:SkipCliShim=true -o <dir>` (CI's recipe). **JIT**: `scripts/build.sh build -c Release src/Ntilde.App` |
| Ghostty | 1.4.0 (`/Applications/Ghostty.app`) |
| iTerm2 | 3.7.9 (`/Applications/iTerm.app`) |

### Configuration: defaults, with the same grid and font size

- **Ghostty**: `--config-default-files=false --window-width=120 --window-height=40 --font-size=12`. The user config is
  ignored, and the bundled JetBrains Mono is used.
- **iTerm2**: the default profile as installed on this machine (NotoMonoForPowerline 12, 1,000 lines of scrollback).
  The font differs from iTerm2's factory Monaco; nothing in iTerm2 was changed.
- **Ntilde**: a private `NTILDE_APPDATA_ROOT` whose `settings.json` holds only `FontSize: 12` and
  `AutomaticUpdateChecks: false`. Everything else is default: JetBrains Mono NL, `MaxHistory` 10,000
  (`src/Ntilde.App/Shell/TerminalSettings.cs:15`), and `SessionPersistence = KeepOnClose`
  (`TerminalSettings.cs:125`), so shells run in the `ntilde mux serve` daemon. Each launch starts with no daemon running
  (the first-launch path), and the daemon is stopped after each launch.
- In every fitted session (throughput, latency, memory, pacing and render metrics), the window was moved to the built-in
  120 Hz display and sized through Accessibility to an exact **120×40** pty grid (checked with `TIOCGWINSZ`) before
  anything was timed. Cold starts are the exception: no window is moved or resized (only Ghostty's command line asks
  for 120×40), and the marker is detected on whichever display the window opens (`scripts/perf/termperf.swift`,
  `coldstart`).
- Every app ran the login `zsh` with a private `ZDOTDIR`. Its `.zshrc` hands the session to `scripts/perf/term_job.py`,
  so the shell, prompt and environment were identical in all three apps and no app's configuration had to be changed.
- Default scrollback differs by app and was left at the defaults: Ghostty 50 MB (`scrollback-limit-bytes = 50000000` in `ghostty +show-config --default`), iTerm2 1,000 lines, Ntilde 10,000 lines.

### What each axis measures

1. **Throughput.** `cat` of each payload, timed from just before `cat` until the terminal answers a DA1 query
   (`ESC [ c`) sent right after it. A terminal answers only after it has parsed everything before the query, so the time
   covers consumption of the whole payload, not just the kernel accepting it into the pty buffer. **For Ntilde with the
   mux on (the default), the DA1 reply comes from the daemon's parser** (`src/Ntilde.Mux/HeadlessTerminalSession.cs:190-196`),
   so that time is the daemon's ingestion of the payload, not the window's; the window parses the same bytes from the
   daemon's broadcast and may still be catching up. The "mux off (diag.)" column has the window's own parser answer, so
   it is the GUI-consumption figure. 5 repetitions × 3
   sessions = 15 samples per workload per app. Payloads come from `scripts/perf/gen_workloads.py` (fixed seeds;
   SHA-256 in `data/2026-12-leaders/workloads-manifest.json`):
   - `ascii_ansi_50m`: 50 MiB of log-like text with 16-, 256- and truecolour SGR, bold and underline.
   - `unicode_cjk_20m`: 20 MiB of CJK, kana, Hangul, emoji (with VS16 and ZWJ), combining marks and box drawing.
   - Five *vtebench-style* payloads of 10–20 MiB each: `vt_scroll_plain`, `vt_dense_cells` (every cell a different
     256-colour fg/bg plus an attribute), `vt_light_cells`, `vt_cursor_motion` and `vt_scroll_region` (a bottom
     DECSTBM region).

   These are original re-implementations of the kinds of load vtebench uses. vtebench itself was not installed, to
   avoid building and running third-party code.
2. **Key-to-screen latency** (typometer method). `scripts/perf/termperf.swift` posts an `x` key event through the HID
   event tap, then streams the window region with ScreenCaptureKit and reports `displayTime` of the first composited
   frame whose pixels differ, minus `mach_absolute_time()` taken before the post. The terminal runs canonical-mode
   `read` with kernel echo, so no shell or line editor is in the path. The cursor is a steady block (DECSCUSR 2), so a
   blinking cursor can't produce a false change. Each sample waits for 100 ms of screen quiet plus a 40–140 ms random gap.
   200 samples × 3 sessions per app. The figure stops at the WindowServer's composited frame, not at the panel. Panel
   scan-out adds the same time for every app, so the comparison between apps holds, but absolute numbers are not "glass"
   latency. Safety: every key event is posted only after an immediate check that the target app is the active app. If
   it isn't, injection waits and then aborts.

   **Two harness versions measured latency.** The first (the main sessions of 2026-12-02) took the time origin before
   that focus check, which spins the run loop for about 10 ms before the key-down is posted, so its figures include
   harness time that is not key-to-frame time. Its line resets every 60 keys also used up a sample slot (197 keys per
   session, 591 per app). The corrected harness (`f23d620f1`) takes the origin inside the post, after the check and
   immediately before the key-down (`scripts/perf/termperf.swift`, `post`), counts only measured keys, and records
   for every keystroke what the old origin would have read. It re-measured latency alone on 2026-12-03 (the
   "latency" phase: a fresh launch per session, the same 120×40 grid, font size 12 and private shell, 3 sessions ×
   200 keys per app, under the desktop lease). Section 2 gives both sets.
3. **Cold start**: from `exec` of the app binary to the first composited frame showing a magenta block printed by
   `.zshrc` (ScreenCaptureKit on every display). The shell's own start time is recorded too (`$EPOCHREALTIME` against
   the launch wall clock). There is one unmeasured warm-up launch per app, then 10 launches interleaved in a random
   order so drift affects every app alike. Ntilde's own phase checkpoints come from `NTILDE_STARTUP_METRICS`.
4. **Memory**: `footprint` (physical footprint, which is Activity Monitor's "Memory" column and includes GPU memory
   charged to the process), median of 3 readings 1 s apart after a 6 s settle. The figure includes the process that
   hosts the ptys: Ntilde's `mux serve` daemon, or iTerm2's `iTermServer`. Ghostty hosts its ptys in-process. Two
   protocols:
   - **Clean states** on a fresh launch (3 launches per app): idle; then 4 tabs with no output; then after 200 MB of
     `ascii_ansi` output in the first tab. That last reading is **after a clear**: the throughput step sends
     `ESC[0m ESC[r ESC[H ESC[2J ESC[3J` before and after each payload (`scripts/perf/term_job.py`, `clear`), so the
     scrollback was empty when it was taken. It measures what each app keeps after its history is cleared, not a full
     scrollback.
   - **During the main session**: after start, after 100k lines (`lines_100k.txt`), and at the end of the session.
     The end-of-session reading comes after the throughput, pacing and latency steps (about 0.9 GB of mixed output: 0.86 GB of throughput and flood payloads, plus the
     100k lines and the paced stream)
     with 3 extra tabs.
5. **Frame pacing**: the same window capture during (a) a paced build-log stream scheduled at 2,000 coloured lines/s
   for 6 s, and
   (b) a full-speed `cat` of 20 MiB. The paced rate is the writer's schedule, not a measured delivery rate: when a
   write blocks, the writer skips the later sleeps to catch up, so the terminal can receive bursts. For Ntilde, `NTILDE_RENDER_METRICS` per-frame `FrameTimeMs` was also recorded, in
   separate sessions so the logging couldn't affect the other numbers.

Everything ran under the shared desktop lease (`scripts/perf/with-desktop-lock.mjs` →
`scripts/terminfo/desktop-lock.mjs`), so no terminfo GUI collection overlapped. The lease was released only after a
check that no launched app survived. The Mac was otherwise in normal use: other apps were open but idle.

### Limits

- **Capture tops out at ~60 composited updates/s**, for all three apps, even on the 120 Hz panel. Latency samples are
  therefore effectively quantised to about one 60 Hz frame. Medians over 591 samples per app are stable (see IQRs).
  Differences under about 5 ms should be read as "roughly equal".
- Whether an app can draw faster than 60 Hz on a 120 Hz panel was **not measurable** here.
- Ghostty finishes the 20 MiB flood in about 90 ms, too short to say anything about pacing during a flood.
- Fonts differ (JetBrains Mono, JetBrains Mono NL, NotoMonoForPowerline), all at 12 pt.

---

## 2. Results

Median, with the inter-quartile range in brackets. Raw numbers are in `docs/perf/data/2026-12-leaders/`.

### Throughput (MB/s, higher is better)

| Workload | Ntilde (AOT) | Ntilde (JIT build) | Ntilde AOT, mux off (diag.) | Ghostty 1.4.0 | iTerm2 3.7.9 |
|---|---|---|---|---|---|
| ascii_ansi_50m | 32.3 (31.7–32.7) | 40.6 (38.1–40.8) | 30.8 (30.8–30.9) | **227.5** (224.6–231.1) | 14.6 (14.6–14.7) |
| unicode_cjk_20m | 29.9 (28.7–30.9) | 35.4 (32.7–36.8) | 26.5 (26.4–26.8) | **185.9** (175.6–188.2) | 10.7 (10.6–10.7) |
| vt_scroll_plain | 24.7 (24.0–25.1) | 31.3 (28.4–31.9) | 23.6 (23.2–23.9) | **229.2** (227.1–235.4) | 15.7 (15.6–15.7) |
| vt_dense_cells | 57.1 (56.7–58.0) | 57.1 (55.4–58.1) | 74.2 (73.8–74.6) | **139.7** (137.0–147.0) | 29.8 (29.7–30.0) |
| vt_light_cells | 30.2 (29.5–30.8) | 39.8 (37.6–39.9) | 29.3 (29.1–29.7) | **238.7** (236.1–243.0) | 34.4 (34.1–34.9) |
| vt_cursor_motion | 42.9 (42.6–43.1) | 54.0 (52.8–54.6) | 40.0 (39.6–40.7) | **165.0** (161.7–168.8) | 4.4 (4.4–4.4) |
| vt_scroll_region | 26.8 (26.2–27.1) | 34.5 (32.8–34.9) | 25.9 (25.8–26.1) | **221.9** (216.7–224.7) | 5.7 (5.7–5.8) |

Ghostty is 2.4–9.3× faster than Ntilde AOT. Ntilde beats iTerm2 on 6 of 7 workloads (by 1.6–9.7×; iTerm2 is ahead
on `vt_light_cells`). The JIT build is 18–32% faster than AOT on text-heavy payloads (why was not investigated).

### Key-to-screen latency (ms, injection → composited frame)

**Re-measurement, corrected harness `f23d620f1`** (2026-12-03; Ntilde = NativeAOT publish of `main` at `45473722`;
data in `data/2026-12-leaders/results-latency-f23d620f1.json`). This is a newer `main` than the first harness measured
(`0e635309`): 13 files under `src/` differ, including the glyph-atlas fix (benyblack/ntilde#1158) and the atlas draw
path in `src/Ntilde.App/Shell/TerminalDrawOperation.cs`. So the two runs differ in both harness and renderer. The
old-origin versus new-origin comparison below uses the same keystrokes and holds; a comparison between the runs does
not isolate the harness:

| App | samples | median | p25–p75 | p95 | max | per-session medians | same keys, first harness's origin: median |
|---|---|---|---|---|---|---|---|
| Ntilde (AOT) | 600 | 44.7 | 32.2–53.5 | 66.1 | 146.3 | 44.7, 31.7, 52.3 | 56.2 |
| Ghostty 1.4.0 | 600 | 33.7 | 27.8–45.6 | 63.8 | 159.6 | 29.4, 31.6, 45.0 | 46.1 |
| iTerm2 3.7.9 | 600 | **31.9** | 27.0–43.0 | 51.1 | 108.9 | 41.2, 26.9, 30.3 | 43.5 |

- No key was missed and none was discarded for a covered window. Every session was captured on the built-in display,
  whose maximum refresh rate is 120 Hz. It is an adaptive (ProMotion) panel, and its actual rate during the
  capture was not measured.
- **The first harness's offset, measured:** the focus check took a median 11.8 ms, the same for all three apps. For
  every one of the 1,800 keystrokes, the old-origin reading equals the new one plus that check time exactly.
- **No pre-key frame was ever matched:** no keystroke had a changed frame during the check (`framesInCheck` is 0
  for all 1,800). The old figures were inflated uniformly, not polluted by early frames. For the same reason these
  readings are unaffected by two later harness fixes: comparing the echo against the last frame before the key-down,
  and requiring the echo to arrive after it. Every echo arrived at least 11.9 ms after the key-down.
- **Gaps:** Ntilde's median is 12.8 ms above iTerm2's and 11.0 ms above Ghostty's. Ntilde had the slowest median in
  each of the three sessions, but sessions vary more than the gaps do. Per session, Ntilde was 3.5 to 22.0 ms behind
  iTerm2 and 0.1 to 15.3 ms behind Ghostty. Against the first run, which measured an older Ntilde, the iTerm2 gap is
  similar (+13.8 then, +12.8 now) and the Ghostty gap is not (+3.8 then, +11.0 now).

**First harness** (2026-12-02, main sessions; origin before the focus check, so each figure includes about 11.8 ms of
harness time):

| App | samples | median | p25–p75 | p95 | max |
|---|---|---|---|---|---|
| Ntilde (AOT) | 591 | 46.2 | 41.3–51.0 | 55.7 | 94.5 |
| Ntilde (JIT build) | 591 | 47.1 | 42.2–51.5 | 56.4 | 93.3 |
| Ntilde AOT, mux off (diag.) | 394 | 46.4 | 40.3–51.1 | 58.1 | 93.0 |
| Ghostty 1.4.0 | 591 | 42.4 | 37.3–46.1 | 50.3 | 82.9 |
| iTerm2 3.7.9 | 591 | **32.4** | 29.7–34.1 | 37.2 | 677.2 (one outlier) |

No sample was missed in any app.

### Cold start (ms from exec)

| App | runs | first output on screen: median (IQR) | min–max | shell started (median) |
|---|---|---|---|---|
| Ntilde (AOT) | 10 | 375 (375–379) | 358–388 | 262 |
| Ntilde AOT, mux off (diag.) | 5 | 357 (339–359) | 315–424 | 254 |
| Ntilde (JIT build) | 10 | 992 (929–1008) | 895–1076 | 771 |
| Ghostty 1.4.0 | 10 | **318** (309–330) | 307–475 | 192 |
| iTerm2 3.7.9 | 10 | 699 (650–738) | 637–765 | 589 |

Ntilde AOT's own checkpoints (median of 10 runs, ms from process start; data in `ntilde-aot-startup-metrics.json`):

| `MainWindow.AfterInitializeComponent` | `MainWindowConstructed` | `WindowOpened` | `FirstTerminalReady` |
|---|---|---|---|
| 153 | 214 | 240 | 269 |

### Memory (MB, physical footprint incl. pty-host process)

Clean states, fresh launches, median (min–max):

| App | idle | 4 tabs, no output | after 200 MB of output in one tab, then a scrollback clear |
|---|---|---|---|
| Ntilde (AOT) | **175** (175–175) | **226** (226–226) | 295 (290–295) |
| Ghostty 1.4.0 | 230 (226–231) | 260 (260–262) | **263** (262–263) |
| iTerm2 3.7.9 | 281 (281–283) | 304 (299–305) | 562 (295–829) |

During the main session:

| App | after start | after 100k lines | end of session (+3 tabs, about 0.9 GB of mixed output) |
|---|---|---|---|
| Ntilde (AOT) | 175 | 261 | **764** (726–769) |
| Ntilde AOT, mux off (diag.) | 154 | 206 | 666 (662–670) |
| Ntilde (JIT build) | 266 | 370 | 851 (831–855) |
| Ghostty 1.4.0 | 230 | 231 | 327 (326–332) |
| iTerm2 3.7.9 | 286 | 285 | 338 (331–350) |

Where Ntilde's memory sits:

- With the mux on, the daemon holds a second copy of the history: AOT daemon 22 MB idle → 51 MB after 100k lines.
- **Per-workload trace** (AOT, fresh launch, one `cat` of each workload in turn, footprint 3 s after each): 436 MB after
  `ascii_ansi` → **2,691 MB after `unicode_cjk`** → 712 → **4,422 MB after `vt_dense_cells`** → 777 MB after the
  remaining three.
- In a separate fresh launch, one 20 MB `vt_dense_cells` alone took the footprint from 192 MB to **6.0 GB (peak 5.9–6.0
  GB), still 5.6–5.8 GB after 10–30 s idle**.
- After the whole set, the settled footprint was dominated by `Malloc Large` (452 MB, native allocations), not the GC
  heap.

### Frame pacing (window capture; gaps between screen updates during the payload)

| App | workload | updates/s | gap median / p95 (ms) | gaps ≥ 24 ms (skipped 60 Hz update) | gaps ≥ 50 ms | worst (ms) |
|---|---|---|---|---|---|---|
| Ntilde (AOT) | paced 2,000 lines/s | 60 | 16.7 / 25.0 | 16.0% | 0% | 33 |
| Ntilde (AOT) | flood | 60 | 16.7 / 16.7 | 4.0% | 0% | 25 |
| Ntilde (JIT build) | paced | 60 | 16.7 / 25.0 | 7.2% | 0% | 25 |
| Ntilde (JIT build) | flood | 60 | 16.7 / 25.0 | 6.5% | 0% | 25 |
| Ghostty 1.4.0 | paced | 60 | 16.7 / 25.0 | 5.6% | 0% | 33 |
| Ghostty 1.4.0 | flood | — | finished in ~90 ms | — | — | — |
| iTerm2 3.7.9 | paced | 58 | 16.7 / 25.0 | 36.1% | 0% | 42 |
| iTerm2 3.7.9 | flood | 21 | 50.0 / 66.7 | 100% | 50% | 67 |

Ntilde's own render metrics (AOT, 1,304 frames over the whole metrics session: startup and the window fit as well as
the flood and paced workloads; the first record, for instance, is the 47-row startup frame): `FrameTimeMs` median 2.54, p95
3.60, max 23.8; 0.5% of frames over 8.3 ms and 0.2% over 16.7 ms. Rendering a frame fits comfortably in a 120 Hz budget.

---

## 3. The gaps, ranked by how much a user would notice, with the likely code paths

### Gap 1: native memory balloons after colour-dense or CJK output and is not given back

**Evidence.**
- One 20 MB `vt_dense_cells` cat (a full-screen redraw where every cell has its own 256-colour fg/bg and an attribute)
  took Ntilde AOT from 192 MB to 6.0 GB, and it stayed at 5.6 GB for at least 30 s. The follow-up experiment
  below reproduced that only when no frame was drawn after the burst; a later frame gave about two thirds back.
- `unicode_cjk` took it to 2.7 GB (5.2–6.9 GB on a fresh launch in the follow-up experiment).
- Ghostty and iTerm2 stay at about 330 MB after the same sessions.
- Real TUIs (btop, htop, vim/neovim with truecolour themes, `lazygit`) produce this kind of attribute churn. They run
  on the alternate screen, though, where row pictures are off. By the mechanism below they should get multi-GB
  spikes that their next redraw releases, not the part that stays; a full-screen app has not been measured yet.
  The part that stays comes from main-screen output (`cat`, logs, coloured build output).

**Attribution.** `malloc_history -callTree -invert` on the AOT build after the dense-cells cat (raw excerpt in
`data/2026-12-leaders/malloc-dense-cells.txt`). Of 3.8 GB of live allocations with stacks, two branches hold almost
all of it. Both are inside the per-row "record an `SKPicture`, then replay it" block
(`src/Ntilde.App/Shell/TerminalDrawOperation.cs:774-800`):

- **1.83 GB**: `SKCanvas.DrawText` under `GlyphCache.GetOrAdd` (`src/Ntilde.Rendering/GlyphCache.cs:158`) →
  `RasterizeAndPack` (`GlyphCache.cs:376`) → `GlyphAtlas.DrawGlyph` (`src/Ntilde.Rendering/GlyphAtlas.cs:92`) → the
  `DrawText` into the atlas surface (`GlyphCache.cs:384`). It is reached from `DrawRowTextFromSnapshot`
  (`TerminalDrawOperation.cs:1906`) while a row picture is being recorded (`TerminalDrawOperation.cs:781`).
- **1.82 GB**: `SKCanvas.DrawPicture` replaying the freshly recorded row picture (`TerminalDrawOperation.cs:798`).

**Mechanism (confirmed by experiment; data in `data/2026-12-leaders/atlas-pinning/`).** It has three parts. The
experiment was env-gated instrumentation (`instrumentation.patch`) on a NativeAOT build of this branch, with one fresh
launch per run and one `cat` per launch (`atlas_exp.py`).

1. **Each batch flush after a new glyph creates a new 4 MiB atlas generation.**
   - The glyph atlas is two 1024² RGBA raster surfaces of 4 MiB each (`GlyphAtlas.cs:33-34`).
   - A cache miss draws the glyph into the alpha surface (`GlyphCache.cs:384`, via `GlyphAtlas.cs:92`) and marks the
     atlas dirty (`GlyphCache.cs:192`).
   - The next `FlushBatches` (`TerminalDrawOperation.cs:1212`) calls `GetAtlasImages`, which takes new `Snapshot()`s
     (`GlyphCache.cs:548-549`). The previous snapshot is still referenced, so Skia's copy-on-write gives the surface a
     new 4 MiB buffer on the next glyph draw.
   - `DrawRowTextFromSnapshot` flushes many times per row: before every italic run (`TerminalDrawOperation.cs:1692`),
     every shaped run (`:1704`), every direct-text run (`:1734`), and at the end of the row (`:2012`). In
     `vt_dense_cells`, every fifth cell is italic.
   - One 20 MB cat therefore created 430–469 generations, and `unicode_cjk` created 724–1,030, all within about
     one second of frames.
   - Each generation is also uploaded to the GPU as its own 4 MiB texture.
   - This part alone sets the peak: 4.4–4.8 GB even with row pictures turned off.
2. **Row pictures pin the CPU copies.**
   - A row picture records `DrawAtlas` against whichever generation is current at each flush (`:1236`, `:1265`). One
     picture held up to 25 generations (CJK: 13).
   - The row cache holds `rows × 3` pictures (`TerminalView.Resize.cs:99`, so 120 at 40 rows). The 80–120 cached
     pictures kept 445 of 447 generations alive (CJK: 732 of 736).
   - In `footprint` that is `Malloc Large` 1,881 MB in 471 regions, which is the 1.83 GB `DrawText` branch above.
     With the row cache turned off it was 61 MB.
   - These buffers last until the rows are re-recorded or evicted, so this part is not given back while the terminal
     is idle.
3. **The GPU uploads are freed only by a later frame.**
   - Drawing or replaying a picture (`:798`) uploads each generation into Skia's GPU resource cache. This is the 1.82 GB
     `DrawPicture` branch.
   - During the burst that cache reached 1.7–2.0 GB (1,200–1,500 resources), against its 29.5 MB budget (Avalonia's
     default, read with `GetResourceCacheLimit`). Setting the budget to 64 MB changed nothing.
   - `footprint` counts it about twice: `IOAccelerator (graphics)` 2.0 GB plus `Owned physical footprint (unmapped)
     (graphics)` 2.0 GB (`footprint-dense-*-no-later-frame.txt`).
   - Skia purges these textures only at a later flush.
     - When no frame came after the burst, they stayed for the whole 30 s. That is the normal case for a `cat` that
       ends in a terminal left alone, and it is why the reading above did not come down.
     - When a later frame was drawn, the cache fell to 24 MB (no row pictures) or 112 MB (baseline) in that frame.

| Variant (app footprint, MB) | dense, after cat | dense, +30 s | CJK, after cat | CJK, +30 s | dense peak |
| --- | --- | --- | --- | --- | --- |
| Baseline, no frame after the burst | 6,074–6,091 | 6,065–6,082 | 5,240 | 5,234 | 6,340–6,357 |
| Baseline, a frame drawn after the burst | 5,879 | **2,207** | | | 6,145 |
| Row pictures off, no frame after the burst | 4,115–4,123 | 3,878–4,114 | 1,003 | 990 | 4,399–4,410 |
| Row pictures off, a frame drawn after the burst | **474** | **465** | | | 4,751 |
| Evict pictures that pin an older generation | 4,166 | 3,935 | 1,199 | 1,173 | 4,432 |
| GPU cache budget 64 MB | 5,879 | 5,870 | 6,910 | 6,904 | 6,145 |

- Idle was 153–186 MB before every cat.
- The "frame drawn after the burst" runs were not triggered by the harness. The per-frame log in `results.json`
  (`framesStatsTimeline`) shows one, and the probe's later forced frames confirmed the low GPU cache.
- So the "stays at 5.6 GB" reading is two things:
  - About 3.7–4 GB is GPU uploads that the next redraw, for example a keystroke, gives back.
  - About 1.8 GB (dense) or 2.9 GB (CJK) is CPU atlas copies, which the row pictures keep.
- Full-screen TUIs run on the alternate screen, where the row cache is off (`TerminalDrawOperation.cs:545`). They get
  parts 1 and 3 only: multi-GB peaks that their own continuous redraws then purge.
- Main-screen output (`cat`, logs, coloured compiler output, CJK file names) gets all three parts.

**Recommended fix, in order of payoff.**
1. **At most one atlas generation per frame.**
   - Rasterize every glyph the frame's dirty rows need before any `DrawAtlas` is recorded: a pre-pass that calls
     `GetOrAdd`. Then snapshot once.
   - A new generation mid-frame is then needed only for a glyph the pre-pass could not predict, or for an atlas rebuild.
   - This removes the hundreds of 4 MiB copies and uploads per burst, which make the peak (and cost throughput). It also
     makes nearly all row pictures share one generation, which shrinks part 2 to a few buffers.
2. **Do not let a row picture outlive its atlas generation.**
   - Store the generation in each `RowImageCache` entry, and drop older entries at the frame-start drain
     (`TerminalDrawOperation.cs:436`).
   - The prototype of this (the "evict" row) took `Malloc Large` back to tens of MB and CJK from 5.2 to 1.2 GB. The
     1.2 GB left was the unpurged GPU cache.
   - With fix 1 in place, generations rarely change after warm-up, so this eviction costs little.
3. **Purge the GPU cache after a burst.**
   - When a frame created atlas generations, schedule one more render shortly after output stops. Or call
     `GRContext.PurgeUnlockedResources` through the lease (`TerminalDrawOperation.cs:384-385`) on the next idle tick.
   - One later frame gave back about 3.7 GB in the runs above.

**Fixes (merged into `main` as `9b11d0a3`, after the `main` measured here).** Two stacked PRs take a different route to fix 1. A
pre-pass would run the row-drawing path twice per frame, and that path is already Gap 2, so they shrink each
generation instead:
- [benyblack/ntilde#1158](https://github.com/benyblack/ntilde/pull/1158) splits the atlas into 256² pages. Only the
  open page is drawn into, so a new glyph copies and uploads 256 KiB instead of 4 MiB, and full pages keep one shared
  image.
- [benyblack/ntilde#1159](https://github.com/benyblack/ntilde/pull/1159), stacked on #1158, makes three more changes:
  - It publishes one image per changed page at frame start, and draws glyphs added mid-frame from small delta images.
  - It stops `SKShaper` from copying the whole font into HarfBuzz every frame (183 MB for PingFang). It does this with a
    lazy-table shaper that is cached per view.
  - It sizes `DrawAtlas` arrays exactly, so calls no longer draw a tail of empty sprites.

They were measured with this harness: NativeAOT, a fresh launch per run, and two reps per cell. "Settled" is 30 s after
the cat, and "peak" is the app's lifetime peak. Settled includes the pty-host helper (Ntilde's mux daemon, iTerm2's
`iTermServer`), while peak is the app process alone, as in the published memory article. So a peak below the settled
figure, as for iTerm2 on `vt_dense_cells`, is expected: the difference is at least the helper's share.

| Workload (MB) | `main` settled / peak | #1158 settled / peak | #1159 settled / peak | Ghostty 1.4.0 settled / peak | iTerm2 3.7.9 settled / peak |
| --- | --- | --- | --- | --- | --- |
| `vt_dense_cells` | 2,212–2,216 / 6,142–6,143 | 393–395 / 818–820 | **237–238 / 472–474** | 77–229 / 247–255 | 743–748 / 572–885 |
| `unicode_cjk_20m` | 5,157–5,272 / 6,737–7,200 | 902–932 / 1,236–1,279 | **351–352 / 562–571** | 98–119 / 286–302 | 109–148 / 352–393 |

- Full-screen frame time during these bursts fell from a median of 214 ms (dense) and 379 ms (CJK) on `main` to 11 and
  18 ms with #1159.
- What #1159 leaves, as attributed in its description:
  - About 285 MB of the peak is the GPU driver's per-process working pool. It appears after any frame that follows an
    idle period, even after a 1 KB cat, and is released about 1–1.5 s after the GPU goes idle. Ghostty (149 MB) and
    iTerm2 (150 MB) carry the same category. Ntilde's excess there is about 135 MB, not the whole pool.
  - The mux daemon's copy of the terminal, which is the secondary contributor below.
  - 72–146 MB of settled growth: Skia and Avalonia flush memory, malloc fragmentation, and, for CJK, the managed
    scrollback.
- Fix 2 (evict row pictures that pin an older generation) is not in either PR. It matters less now that each
  generation is a 256 KiB page.

**Secondary contributor.** With the default `KeepOnClose`, the daemon keeps its own full parser and buffer per session
(`src/Ntilde.Mux/HeadlessTerminalSession.cs:38-39`, built at `:157-165`). History is therefore held twice: the
daemon's part grew from 22 to 51 MB with 100k lines. This is small next to the above.

### Gap 2: bulk output throughput, 2.4–9.3× behind Ghostty

**Evidence.**
- 25–57 MB/s against Ghostty's 140–239 MB/s, on every workload. With the mux on, Ntilde's figure is the daemon's
  ingestion time (section 1); the mux-off figures below, where the window itself parses and answers, show the gap
  either way. The ratio is largest for plain scrolling text (9.3×)
  and smallest for attribute-dense redraws (2.4×).
- Turning the mux daemon off (`SessionPersistence: "Off"`) changes throughput by −11% to −3% on six of the seven
  workloads. On those, the second parse in the daemon and the IPC are not what sets the ceiling.
- `vt_dense_cells` is the exception: 74.2 MB/s with the mux off against 57.1 MB/s with it on, about 30% faster, and the
  IQRs (73.8–74.6 and 56.7–58.0) do not overlap. On attribute-dense output, the daemon path does cost throughput; why
  was not investigated.
- A 5 s `sample` of the AOT daemon during an `ascii_ansi` flood (`data/2026-12-leaders/profile-flood-sample.txt`):
  - the single `MuxParse` thread spends about 92% of its samples in `ProcessChunk`;
  - most of that is `AnsiParser.ProcessOutput → FlushText → TerminalBuffer.WriteContent → WriteContentCore`, then
    `WriteGraphemeInternal`, `TerminalRow.SetHyperlink` and `SetUnderline`, `UnicodeWidth.IsZeroWidthGraphemeComponent`,
    `Rune.GetUnicodeCategory` and `NextTextElementLength`;
  - the `PtyRead` thread spends its time blocked, spin-waiting on the full parse queue.

So on the text-heavy workloads the ceiling is the per-character cost of the VT write path, on one thread.

**Code path.**
- Printable bytes are widened to UTF-16 and accumulated in a `StringBuilder`, then materialised as a new `string` per
  text run (`src/Ntilde.VT/AnsiParser.cs:371`, `_buffer.WriteContent(_textBuffer.ToString())`).
- `WriteContentCore` then walks that string one grapheme at a time (`src/Ntilde.VT/TerminalBuffer.WritePath.cs:206-210`).
- Every grapheme, ASCII included, goes through the full `WriteGraphemeInternal` (`TerminalBuffer.WritePath.cs:237`).
  That means rune decode, the zero-width, regional-indicator and attachment checks, and per-cell attribute setters such
  as `TerminalRow.SetHyperlink` and `SetUnderline` (`src/Ntilde.VT/TerminalRow.cs:135`, `:160`).
- There is an ASCII fast path for *segmentation* (`TerminalBuffer.WritePath.cs:224-233`), but no bulk "run of ASCII
  with the current attributes into consecutive cells" store. A bulk ASCII store is the usual source of the order-of-
  magnitude gap between terminals.

**Pipeline costs that don't set the ceiling but do burn CPU.**
- Default mode parses every byte twice: in the daemon (`HeadlessTerminalSession.cs:998`, then broadcast at `:1010`),
  and again in the app (`src/Ntilde.App/Controls/TerminalPane.Session.cs:802`, wired for mux sessions at `:859-860`).
- The pty is read 4 KiB at a time (`src/Ntilde.Pty/RustPtySession.cs:1084`).
- The parse queue is bounded at 256 chunks (`HeadlessTerminalSession.cs:34`, `:41`). Its `BlockingCollection.Add`
  (`:852-858`) spins before blocking, which is the `SpinWait` time in the profile.

### Gap 3: key-to-screen latency, +13 ms vs iTerm2, +4 to +11 ms vs Ghostty (median)

**Evidence.**
- Re-measured with the corrected harness: median 44.7 ms (p95 66.1) against iTerm2's 31.9 (51.1) and Ghostty's 33.7
  (63.8). The first harness measured 46.2, 32.4 and 42.4, each including about 11.8 ms of harness time, on an older
  `main` (section 2). The iTerm2 gap is similar in both runs (+13.8, +12.8 ms); the Ghostty gap is not (+3.8, +11.0 ms),
  and per-session medians spread widely.
- With the mux off, Ntilde measured 46.4 ms in the first harness's runs (against 46.2 mux on), so the extra IPC hop
  through the daemon is not the cause. The re-measurement did not repeat the mux-off variant.
- Ntilde's own render time is about 2.5 ms per frame, so drawing isn't the cause either.

**Code path.**
- Output never triggers a draw directly. `TerminalView.InvalidateBuffer` only sets `_isDirty`
  (`src/Ntilde.App/Shell/TerminalView.cs:390-401`); the comment there says it relies on the render timer as the throttle.
- That timer is a fixed 16 ms `DispatcherTimer`, not tied to the display (`TerminalView.cs:88`). Its tick calls
  `InvalidateVisual` (`src/Ntilde.App/Shell/TerminalView.Timers.cs:12-81`, the call at `:81`), and Avalonia then draws on
  its own next compositor frame.
- An echoed key therefore waits for two clocks that aren't synchronised with each other: 0–16 ms for the timer
  (about 8 ms on average, plus timer jitter), then up to one more frame for the compositor. That matches the size of the
  gap to iTerm2.
- The same timer caps Ntilde at about 60 frames/s on a 120 Hz display by construction. This capture couldn't show more
  than 60 updates/s for any app, so that part isn't verified.

### Gap 4 (minor): cold start, +57 ms vs Ghostty

- AOT Ntilde shows first output at 375 ms against Ghostty's 318 ms. It is well ahead of iTerm2 (699 ms).
- The difference sits before the shell starts (262 vs 192 ms):
  - 153 ms to `MainWindow.AfterInitializeComponent` (runtime, Avalonia platform, XAML), then 61 ms more to finish the
    `MainWindow` constructor;
  - on a first launch, spawning the daemon and polling for it every 50 ms
    (`src/Ntilde.Mux/Daemon/MuxDaemonLauncher.cs:197-235`, called from
    `src/Ntilde.App/Shell/Mux/MuxConnectionHost.cs:115`). The mux-off variant is about 18 ms faster.
- **Not a user gap, but worth knowing:** the JIT build from `scripts/build.sh build` takes 992 ms. Anyone judging
  startup from a dev build sees roughly 2.6× the shipped number.

### Not a gap: baseline memory and frame pacing

- Idle and 4-tab memory are the lowest of the three. After 200 MB of plain coloured output and a scrollback clear,
  Ntilde (295 MB) sits between Ghostty (263 MB) and iTerm2 (295–829 MB). This is memory kept after the history was
  cleared, not the cost of a full scrollback.
- Under paced output Ntilde holds about 60 updates/s with no stall of 50 ms or more, the same band as Ghostty.
  iTerm2 is the outlier, at 21 updates/s under a flood.

---

## 4. Reproducing

```bash
scripts/build.sh publish src/Ntilde.App/Ntilde.App.csproj -c Release -r osx-arm64 --self-contained true -p:PublishAot=true -p:SkipCliShim=true -o /tmp/ntilde-aot
```

```bash
python3 -I scripts/perf/gen_workloads.py /tmp/perf-work
```

```bash
swiftc -O scripts/perf/termperf.swift -o /tmp/termperf
```

The run below includes the JIT build (app name `ntilde`), which the harness looks for at
`src/Ntilde.App/bin/Release/net10.0/Ntilde` (or pass `--ntilde`). Build it first, or drop `ntilde` from `--apps`:

```bash
scripts/build.sh build -c Release src/Ntilde.App
```

```bash
node scripts/perf/with-desktop-lock.mjs -- python3 -I scripts/perf/run_leaders.py --out /tmp/perf-out --termperf /tmp/termperf --work /tmp/perf-work --ntilde-aot /tmp/ntilde-aot/Ntilde --apps ntilde-aot,ntilde,ghostty,iterm2 --sessions 3 --reps 5 --latency-samples 200 --coldstarts 10 --phases coldstart,sessions,memory,metrics
```

```bash
python3 -I scripts/perf/analyze.py /tmp/perf-out/summary.json /tmp/perf-out/results.json
```

New runs record the installed Ghostty and iTerm2 versions in `results.json`, and the tables are labelled with them. The
committed results predate that field, so their tables were generated with the versions this report states (run from
`docs/perf/data/2026-12-leaders/`):

```bash
python3 -I ../../../../scripts/perf/analyze.py --versions ghostty=1.4.0,iterm2=3.7.9 summary.json results-jit-ghostty-iterm2.json results-ntilde-aot.json results-ntilde-aot-mux-off.json results-memory-clean.json results-latency-f23d620f1.json > tables.md
```

- The calling process needs Accessibility (window placement and key events) and Screen Recording (ScreenCaptureKit).
- The harness refuses to start while Ntilde (the same executable), iTerm2 or Ghostty is already running, and it quits
  only the processes it launched. It stops its own Ntilde daemon with `mux kill-server` on its private app-data root.
- Desktop-free self-checks: `python3 -I scripts/perf/test_perf_helpers.py` and `node --test scripts/perf/lease-release.test.mjs`.

### Known limitations of the harness

- **The new-tab shortcut (Cmd+T) checks the app, not the fitted window.** Every window of the app is the harness's own,
  since it refuses to start beside a running instance, and the memory reading covers the whole process. Binding the key
  to one window would also need checking on Ghostty, whose native tabs are separate windows, and that needs a desktop run.
- Expect about 60 minutes of desktop time for the full set. The harness types into the terminals it launches, so
  leave the Mac alone while it runs.
- `run_leaders.py` places windows at `PLACE` (CG global points of the built-in display in this machine's layout).
  Adjust it for another layout.
- The mux-off diagnostic is `--apps ntilde-aot-direct`.
- The memory attribution used `MallocStackLogging=1` in the app's environment and
  `malloc_history <pid> -callTree -invert -ignoreThreads -collapseRecursion -chargeSystemLibraries`. The CPU profile
  used `sample <pid> 5` against the AOT build, whose `Ntilde.dSYM` makes managed frames readable.

Raw data in `docs/perf/data/2026-12-leaders/`:

- `results-*.json`: per-sample throughput, latency, cold start, memory readings and frame timestamps.
- `summary.json` and `tables.md`: the tables above.
- `ntilde-aot-startup-metrics.json` and `ntilde-aot-render-metrics.jsonl`.
- `profile-flood-sample.txt` and `malloc-dense-cells.txt`.
- `workloads-manifest.json`.
