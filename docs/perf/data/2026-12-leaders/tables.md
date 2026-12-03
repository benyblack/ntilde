### Throughput (MB/s, median (IQR); higher is better)

| Workload | Ntilde (AOT) | Ntilde AOT, mux off (diag.) | Ntilde (JIT build) | Ghostty 1.4.0 | iTerm2 3.7.9 |
|---|---|---|---|---|---|
| ascii_ansi_50m.txt | 32.3 (31.7–32.7) | 30.8 (30.8–30.9) | 40.6 (38.1–40.8) | 227.5 (224.6–231.1) | 14.6 (14.6–14.7) |
| unicode_cjk_20m.txt | 29.9 (28.7–30.9) | 26.5 (26.4–26.8) | 35.4 (32.7–36.8) | 185.9 (175.6–188.2) | 10.7 (10.6–10.7) |
| vt_scroll_plain.txt | 24.7 (24.0–25.1) | 23.6 (23.2–23.9) | 31.3 (28.4–31.9) | 229.2 (227.1–235.4) | 15.7 (15.6–15.7) |
| vt_dense_cells.txt | 57.1 (56.7–58.0) | 74.2 (73.8–74.6) | 57.1 (55.4–58.1) | 139.7 (137.0–147.0) | 29.8 (29.7–30.0) |
| vt_light_cells.txt | 30.2 (29.5–30.8) | 29.3 (29.1–29.7) | 39.8 (37.6–39.9) | 238.7 (236.1–243.0) | 34.4 (34.1–34.9) |
| vt_cursor_motion.txt | 42.9 (42.6–43.1) | 40.0 (39.6–40.7) | 54.0 (52.8–54.6) | 165.0 (161.7–168.8) | 4.4 (4.4–4.4) |
| vt_scroll_region.txt | 26.8 (26.2–27.1) | 25.9 (25.8–26.1) | 34.5 (32.8–34.9) | 221.9 (216.7–224.7) | 5.7 (5.7–5.8) |

### Key-to-screen latency (ms; injection → composited frame)

| App | samples | median | p25–p75 | p95 | max | missed |
|---|---|---|---|---|---|---|
| Ntilde (AOT) | 591 | 46.2 | 41.3–51.0 | 55.7 | 94.5 | 0 |
| Ntilde AOT, mux off (diag.) | 394 | 46.4 | 40.3–51.1 | 58.1 | 93.0 | 0 |
| Ntilde (JIT build) | 591 | 47.1 | 42.2–51.5 | 56.4 | 93.3 | 0 |
| Ghostty 1.4.0 | 591 | 42.4 | 37.3–46.1 | 50.3 | 82.9 | 0 |
| iTerm2 3.7.9 | 591 | 32.4 | 29.7–34.1 | 37.2 | 677.2 | 0 |

### Key-to-screen latency, latency phase (ms; origin right before the key-down is posted)

| App | samples | median | p25–p75 | p95 | max | missed | same keys, old origin: median | samples with a changed frame during the check |
|---|---|---|---|---|---|---|---|---|
| Ntilde (AOT) | 600 | 44.7 | 32.2–53.5 | 66.1 | 146.3 | 0 | 56.2 | 0 |
| Ghostty 1.4.0 | 600 | 33.7 | 27.8–45.6 | 63.8 | 159.6 | 0 | 46.1 | 0 |
| iTerm2 3.7.9 | 600 | 31.9 | 27.0–43.0 | 51.1 | 108.9 | 0 | 43.5 | 0 |

### Cold start (ms from exec to first output visible)

| App | marker seen / launches | marker on screen: median (IQR), seen launches only | min–max | shell started: median |
|---|---|---|---|---|
| Ntilde (AOT) | 10 / 10 | 375 (375–379) | 358–388 | 262 |
| Ntilde AOT, mux off (diag.) | 5 / 5 | 357 (339–359) | 315–424 | 254 |
| Ntilde (JIT build) | 10 / 10 | 992 (929–1008) | 895–1076 | 771 |
| Ghostty 1.4.0 | 10 / 10 | 318 (309–330) | 307–475 | 192 |
| iTerm2 3.7.9 | 10 / 10 | 699 (650–738) | 637–765 | 589 |

### Memory during the main session (MB, physical footprint incl. pty-host helper; median over sessions (min–max))

| App | after start | after 100k lines | end of session (+3 tabs, after the session's output) | extra tabs opened | output before the end reading (median) |
|---|---|---|---|---|
| Ntilde (AOT) | 175 (175–176) | 261 (259–269) | 764 (726–769) | [3, 3, 3] | 0.86 GB |
| Ntilde AOT, mux off (diag.) | 154 (149–159) | 206 (201–210) | 666 (662–670) | [3, 3] | 0.86 GB |
| Ntilde (JIT build) | 266 (266–268) | 370 (369–375) | 851 (831–855) | [3, 3, 3] | 0.86 GB |
| Ghostty 1.4.0 | 230 (230–230) | 231 (231–234) | 327 (326–332) | [3, 3, 3] | 0.86 GB |
| iTerm2 3.7.9 | 286 (286–287) | 285 (284–289) | 338 (331–350) | [3, 3, 3] | 0.86 GB |

### Memory, clean states (MB, physical footprint incl. pty-host helper; median (min–max) of fresh launches)

| App | idle | 4 tabs, no output | after 200 MB of output in one tab, then a scrollback clear |
|---|---|---|---|
| Ntilde (AOT) | 175 (175–175) | 226 (226–226) | 295 (290–295) |
| Ghostty 1.4.0 | 230 (226–231) | 260 (260–262) | 263 (262–263) |
| iTerm2 3.7.9 | 281 (281–283) | 304 (299–305) | 562 (295–829) |

### Frame pacing under output (screen capture of the window; the display's maximum refresh rate per row)

| App | workload | display max Hz | screen updates/s (median) | interval median / p95 (ms) | gaps ≥ 24 ms | gaps ≥ 50 ms | worst gap (ms) | longest quiet at the window's edges (ms) |
|---|---|---|---|---|---|---|---|---|
| Ntilde (AOT) | paced | 120 | 60 | 16.7 / 25.0 | 16.0% | 0.0% | 33 | 13 |
| Ntilde (AOT) | flood | 120 | 60 | 16.7 / 16.7 | 4.0% | 0.0% | 25 | 14 |
| Ntilde AOT, mux off (diag.) | paced | 120 | 60 | 16.7 / 16.7 | 2.3% | 0.0% | 25 | 14 |
| Ntilde AOT, mux off (diag.) | flood | 120 | 60 | 16.7 / 25.0 | 7.1% | 0.0% | 33 | 13 |
| Ntilde (JIT build) | paced | 120 | 60 | 16.7 / 25.0 | 7.2% | 0.0% | 25 | 16 |
| Ntilde (JIT build) | flood | 120 | 60 | 16.7 / 25.0 | 6.5% | 0.0% | 25 | 11 |
| Ghostty 1.4.0 | paced | 120 | 60 | 16.7 / 25.0 | 5.6% | 0.0% | 33 | 17 |
| Ghostty 1.4.0 | flood | 120 | payload too short for the analysis window (at most 102 ms, 5 screen updates; the first 100 ms and last 50 ms are excluded) | | | | | |
| iTerm2 3.7.9 | paced | 120 | 58 | 16.7 / 25.0 | 36.1% | 0.0% | 42 | 23 |
| iTerm2 3.7.9 | flood | 120 | 21 | 50.0 / 66.7 | 100.0% | 50.0% | 67 | 41 |

Ntilde (AOT) render metrics (FrameTimeMs, 1304 frames over the whole metrics session, startup included, from ntilde-aot-render-metrics.jsonl): median 2.54, p95 3.60, max 23.8 ms; 0.5% over 8.3 ms, 0.2% over 16.7 ms
