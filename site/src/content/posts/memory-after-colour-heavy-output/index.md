---
title: "From 5.2 GB to 320 MB: fixing Ntilde's memory after colour-heavy output"
description: "We measured Ntilde against Ghostty and iTerm2, found that 20 MB of colourful output could take it to 6 GB, and traced it to the glyph atlas being copied, 4 MB at a time, hundreds of times per burst. What each fix found, what it saved, and the part we chose to keep."
date: 2026-12-03
author: Behnam
---

By the end of November Ntilde, a cross-platform terminal emulator, supported 74 of the 80 rows of the shared compatibility tests, and Ghostty and iTerm2 supported 69 each. That made it a good time to look at something else. So we measured speed and memory against Ghostty 1.4.0 and iTerm2 3.7.9 on one Mac, and found that a single 20 MB burst of colour-heavy output took Ntilde from about 190 MB to 6 GB, and it kept gigabytes of it.

Two pull requests later, the same burst peaks at about 470 MB instead of 6 GB and settles at about 230 MB instead of 2.2 GB, and CJK text settles at about 320 MB instead of 5.2 GB. Frames draw faster too. None of it came from guessing. Each step came from a memory trace, an experiment that switched one suspect off, and a re-measurement on a NativeAOT release build, the kind we ship. Both changes shipped in Ntilde 0.15.1.

## Memory after each change

![A bar chart of settled memory after 20 MB of output. Every cell its own colours: 2,200 MB before (after one more frame was drawn; without one it stayed near 6 GB), 228–233 MB now, against 77–229 MB for Ghostty and about 745 MB for iTerm2. CJK text and emoji: 5,200 MB before, 320–322 MB now, against 98–119 MB for Ghostty and 109–148 MB for iTerm2.](./chart.svg)

| 20 MB of output | main before | after [#1158](https://github.com/benyblack/ntilde/pull/1158) | after [#1159](https://github.com/benyblack/ntilde/pull/1159) and review | Ghostty 1.4.0 | iTerm2 3.7.9 |
| --- | --- | --- | --- | --- | --- |
| Every cell its own colours | 2.2 GB (near 6 GB until the next frame) | 394 MB | **228–233 MB** | 77–229 MB | about 745 MB |
| CJK text and emoji | 5.2 GB | about 915 MB | **320–322 MB** | 98–119 MB | 109–148 MB |
| The same colours, in a full-screen app | 462 MB (4.4 GB at the peak) | 340 MB | **215–216 MB** | 76–229 MB | 739–928 MB |

*Physical footprint 30 seconds after the output, counting each terminal's helper process (Ntilde's session daemon, iTerm2's server). NativeAOT release builds of Ntilde, one fresh launch per run. The last Ntilde column is `main` with both changes merged, two runs per workload, and the leaders' figures span their runs. The `main before` readings are of the app alone, and the dense 2.2 GB is a single run that drew one more frame; at that scale the daemon's tens of megabytes don't change them. Apple M5 Max, macOS 27.0.1, a 120×40 window with a font-size setting of 12 in each app. Ntilde and Ghostty otherwise used their default settings, apart from turning Ntilde's update checks off (its default font size is 14); iTerm2 used the profile installed on that Mac (Noto Mono instead of Monaco). Scrollback was each terminal's own: 10,000 lines in Ntilde, 50 MB in Ghostty, 1,000 lines in iTerm2.*

## Step 0: measure the build we ship, against the leaders ([#1157](https://github.com/benyblack/ntilde/pull/1157))

The benchmark compared five things: bulk output throughput, key-to-screen latency, cold start, memory, and frame pacing. Three details made the numbers worth trusting:

- **The release build, not the developer build.** Ntilde ships as a NativeAOT binary. The ordinary `build -c Release` output is a JIT build, with a very different startup and memory profile. Every Ntilde number here is the AOT publish.
- **The same session in all three terminals.** Each app ran the login `zsh` with a private `ZDOTDIR` whose `.zshrc` handed control to one measurement script. Same shell, same prompt, same environment. Each app kept its own settings apart from a font-size setting of 12 and, for Ntilde, update checks turned off. For the throughput, latency and memory runs each window was sized to exactly 120×40 cells, checked with `TIOCGWINSZ`; cold start opened Ntilde and iTerm2 at their configured sizes.
- **Memory includes the helpers.** Ntilde runs shells in a session daemon by default, and iTerm2 runs them in `iTermServer`. Activity Monitor's "Memory" column for the app alone would flatter both.

Two gaps stood out. Bulk output ran at 25–57 MB/s against Ghostty's 140–239 MB/s. And memory after colour-dense output went from about 190 MB to 6.0 GB, and was still 5.6 GB after 30 seconds of idle, because no frame was drawn in that time. The next frame brings it down to the 2.2 GB in the table above. The test was synthetic: 20 MB in which every cell has its own colours. Full-screen programs redraw with a lot of colour churn too, but they use the alternate screen, where Ntilde doesn't cache row pictures; there the same output spiked to 4.4 GB and dropped back once the next frame was drawn. A few gigabytes from colourful output was still the gap users were most likely to notice, so memory went first.

## Step 1: find out who holds the memory

`malloc_history -callTree -invert` on the AOT build, right after the dense burst, attributed 3.8 GB of live allocations. Two branches held almost all of it, and both sat inside the code that draws one row of text:

- **1.83 GB** under drawing a new glyph into the glyph atlas: two fixed 1024×1024 images, one for plain glyphs and one for colour glyphs, that cache the glyph shapes Ntilde has drawn.
- **1.82 GB** under replaying a cached row picture.

That suggested a mechanism. To draw text, each batch of glyphs draws from a snapshot of the atlas, and the first batch after the atlas changes takes a new one. Skia images are copy-on-write: if a snapshot is still referenced when the next glyph is drawn into the atlas, Skia copies the whole 4 MB surface first. And Ntilde caches recorded row pictures, which hold on to the snapshots they drew from. Colour-dense output adds new glyph variants on almost every row, so almost every row pinned another 4 MB copy.

A hypothesis that fits the stacks is still a hypothesis, so we tested it by switching pieces off:

- **Row-picture caching off:** large allocations, the category that held the atlas copies, fell from 1.9 GB to 61 MB in total. Half of the theory, confirmed.
- **Skia's GPU cache:** during the spike it held 1.89 GB in 1,240 cached GPU resources, against a 29.5 MB budget. The spike was the same with a 64 MB budget, and the cache released them only at a later frame flush, which is why drawing one more frame freed gigabytes. The budget wasn't what kept them, so tuning it couldn't help.

The two halves were the same copies, seen twice. In the baseline runs the dense burst went through 447 atlas generations, each a fresh set of atlas snapshots, and the CJK burst through 736. At the end, 445 and 732 of those generations were still held: the atlas's current one, and nearly all the rest by cached row pictures. While a generation was held, the next glyph drawn into the atlas copied the surface, and the copies were uploaded to the GPU as textures of their own. The textures went at the next frame flush; the copies in memory stayed as long as the row pictures did.

## Step 2: page the atlas ([#1158](https://github.com/benyblack/ntilde/pull/1158))

**Dense output: 2.2 GB → 394 MB settled, 6.1 GB → 818 MB peak. CJK: 5.2 GB → about 915 MB settled.** The fix attacks the copy, not the caches around it. The atlas is now a list of 256×256 pages per glyph type, filled in order, with the same total pixel budget as before. Only the open page is ever drawn into, so changing the atlas copies 256 KB instead of 4 MB, and a full page keeps one image that every row picture shares.

It also made frames much faster. On `main`, frames during the burst spent most of their time copying and uploading atlas copies:

| Workload | median frame on main | after #1158 |
| --- | --- | --- |
| Dense colours | 213.6 ms | 13.0 ms |
| CJK | 378.9 ms | 28.2 ms |

The same burst is now rendered in four to six times as many frames, for less than half the total render time.

### The bug that fell out

When the atlas fills up, Ntilde rebuilds it with the glyphs in use. Before this change, glyphs batched earlier in a row were drawn against the rebuilt atlas, where their old positions now held other glyphs. A rebuild in the middle of a row could therefore draw a few wrong characters for one frame. The paged atlas keeps the old layout's pages until the next frame starts, so batched glyphs always draw from the pages they were packed into.

## Step 3: set the target by measuring the leaders the same way

"Within about 1.25× of the better leader on each workload" sounds like a clear target until you measure the leaders with the same protocol. Two surprises:

- **iTerm2 is not one number.** After dense colours it grows to about 745 MB and stays there, more than Ntilde after #1158. After CJK it settles at 109–148 MB.
- **Ghostty gives memory back.** After the burst it settles near 229 MB in some runs and drops to 77 MB in others. That lower figure is below Ntilde's own idle footprint of about 155 MB, so for that workload a ratio target was out of reach and we tracked growth above idle as well.

CJK was the largest remaining gap: about 915 MB, against 98–148 MB for the leaders.

## Step 4: publish once per frame, and stop loading the whole font ([#1159](https://github.com/benyblack/ntilde/pull/1159))

**Dense 394 → 238 MB, CJK about 915 → 351 MB; peaks roughly halved.** A breakdown of what was left on #1158 found three owners, fixed in order of size:

1. **One page copy per batch.** Every batch of glyphs after a new glyph still snapshotted the open 256 KB page, and CJK produced hundreds of batches per burst: 196 MB pinned by row pictures, plus a GPU upload each. The glyph cache now publishes one image per changed page at the start of each frame. Glyphs added during the frame draw from small images that copy only the region drawn since.
2. **The whole font, every frame.** SkiaSharp's HarfBuzz shaper hands HarfBuzz the entire font file. For the CJK fallback font, PingFang, that is a single 183 MB allocation, and Ntilde built and threw away its shapers on every frame. A new shaper loads font tables on demand, matches SkiaSharp's output glyph for glyph and pixel for pixel, and is kept per view across frames.
3. **Empty sprites in every atlas draw.** Skia's `DrawAtlas` has no count parameter. Ntilde passed scratch arrays that only grew, sized for the largest batch so far, so every smaller batch also drew, and every row picture recorded, the empty entries at the end of the arrays: 55 MB of picture data in the dense run. Batches now use arrays of the exact length.

Frames got faster again: the median frame went from 14.1 to 11.0 ms for dense colours and from 30.0 to 18.1 ms for CJK, and the slowest frame dropped by two to three times.

## Step 5: the peak we decided to keep

After #1159 every burst still peaked at about 250 MB above where it settled, even plain text. The footprint category was "Owned physical footprint (unmapped) (graphics)", which is memory the GPU driver charges to the process. A Metal System Trace showed it wasn't Ntilde's: its own Metal objects never passed 66 MB, and the window's drawable is a single 9.7 MB texture, reused. Any frame after a quiet period triggers the pool, even echoing 1 KB, and it doesn't grow with the window size, the number of frames or the content. It is released about a second after drawing stops.

The leaders pay it too. In our trace iTerm2 held about 150 MB of it for as long as we watched. Ghostty holds about 149 MB while output arrives and drops to 5 MB a second later, which is exactly why its settled readings were either 77 or 229 MB.

The only way to avoid it is to stop using the GPU:

| Settled / peak MB | Metal (default) | OpenGL | Software |
| --- | --- | --- | --- |
| Dense colours | 245 / 479 | 226 / 444 | 223 / 245 |
| CJK | 381 / 592 | 304 / 527 | 270 / 251 |
| Plain scrolling | 213 / 419 | 187 / 416 | 250 / 226 |

*Settled includes the session daemon; peak is the app alone, so a few settled figures are higher than the peak.*

Software rendering removes the pool, but in the same runs the median dense frame went from 13.3 to 21.0 ms and idle memory rises by about 50 MB. OpenGL keeps the pool and is deprecated on macOS. So Ntilde stays on Metal: the cost is short-lived, both leaders pay it, and the alternatives trade smoothness or idle memory for it.

## What review caught

#1159 was merged into #1158's branch, and the combined change was reviewed by Codex after every revision until one finding was left, which we chose to accept. The tests passed in almost every round. What review found were interleavings and layouts the tests didn't cover:

- **Paint order.** The first version drew each atlas page's glyphs in one call. When a row used pages 0, 1 and 0, the third glyph was drawn before the second. Glyphs are placed by their ink and not clipped to their cell, so neighbours can overlap, and where they overlap the order decides which colour shows. Each draw call still uses one image, but a glyph joins an earlier call for its image only when that doesn't move it ahead of anything it overlaps. In the 0, 1, 0 row the two page-0 glyphs share a call only if the third glyph doesn't overlap the second. The overlap search is capped, so a pathological row costs a fixed amount of work per glyph.
- **An image disposed while still in use.** When the glyphs added in one frame covered a whole page, the "glyphs added this frame" image and the page's new image could be the same object. Publishing queued one for disposal and kept the other, so the next frame drew from a disposed image. Codex reproduced it with 12 px glyphs.
- **Screenshots racing the live view.** A PNG export draws the terminal on another thread. It shared the live view's atlas and text shapers, so it could dispose an image or a HarfBuzz font the live frame was still using. Captures now get a private atlas and their own shapers.
- **Capacity.** A paged atlas must not hold fewer glyphs than the single 1024×1024 surface it replaced, or some text would trigger more rebuilds than before. Five rounds found layouts that lost capacity: a long, narrow glyph that got a whole page to itself, and mixes of sizes that wasted page edges. Large glyphs now share strips, and each glyph type may hold 1.5 times the old surface's glyph pixels, spread over at most 2.5 times its area in pages. A test sweeps glyph sizes and mixes of sizes against the old packer. Review still found mixes of colour glyph sizes that fit fewer. Colour glyphs 84 pixels tall alternating two widths fit 5% fewer, because the transparent border around each colour glyph leaves room for two rows per page instead of three. A 125-pixel-wide colour glyph alternating with a 1-pixel-wide one fits 9% fewer. Each needs an unusual mix of sizes, so we accepted them.
- **Making the fix itself slow.** Some first versions added work to the hot path: a rescan of the whole row for every draw call, a fresh buffer allocation for every row wider than 256 cells, and full-page images republished mid-frame. Each was bounded or removed before merge.

In our workloads the review fixes didn't cost memory, though large glyphs now trade some atlas memory for fewer draw calls. We measured the merged build again with the same protocol: dense colours settle at 228–233 MB, against 238 MB before review, and CJK at 320–322 MB, against 351 MB. The median CJK frame fell from 18.1 to 13.0 ms, so the same output was rendered in about twice as many frames. The slowest frame is always the first one, when the glyph cache is still empty and 1,900 to 2,500 glyphs are drawn at once: 58 ms for dense colours and up to 231 ms for CJK. After that, nine frames in ten take under 19 ms for dense colours and under 28 ms for CJK.

## Where Ntilde stands now

| 20 MB of output, settled / peak MB | Ntilde | Ghostty 1.4.0 | iTerm2 3.7.9 |
| --- | --- | --- | --- |
| Dense colours | 228–233 / 469 | 77–229 / 247–255 | about 745 / 572–885 |
| CJK text and emoji | 320–322 / 527–531 | 98–119 / 286–302 | 109–148 / 352–393 |
| Dense colours, full-screen app | 215–216 / 452 | 76–229 / 245–252 | 739–928 / 729–767 |

*Settled figures include each terminal's helper process; peaks count only the app process. About 250 MB of each Ntilde peak is the GPU driver pool described above.*

Ntilde now uses far less memory than iTerm2 after colour-heavy output and is within a few hundred megabytes of Ghostty everywhere. It is still more than twice iTerm2's settled figure after CJK, and Ghostty, which returns memory a second after a burst, is ahead after CJK and either level or ahead after dense colours, depending on the run. What's left is small and spread out: the session daemon, which keeps its own copy of the terminal and grew by 12–53 MB, Skia and Avalonia frame buffers, and malloc fragmentation that macOS would not release on request.

## What we'd tell other teams

1. **Measure the build users run.** A JIT build and a NativeAOT build of the same commit have different startup and memory profiles.
2. **Count every process that holds the session.** Ntilde's daemon and iTerm2's server are part of what the user pays for.
3. **Test a hypothesis by switching one thing off.** Turning off row-picture caching confirmed half of our theory in one run, and seeing Skia's GPU cache run far past its budget whatever the setting ruled out cache tuning just as fast.
4. **Measure the leaders with your own protocol before setting a target.** iTerm2's 338 MB at the end of our first session hid 745 MB after dense colours, and Ghostty's settled figure turned out to be either 77 or 229 MB.
5. **Look for copies behind caches, and for work redone every frame.** The atlas balloon was cached row pictures keeping 4 MB images alive that were copied on every change. The font was the opposite: a 183 MB copy built again on every frame because nothing kept the shaper. The first needed smaller copies, the second a cache.
6. **Know when the remaining cost is the platform's.** The last 250 MB of the peak belongs to the GPU driver, and the leaders pay it too.

Memory was the biggest gap the benchmark found, but not the only one. In the benchmark before these changes, bulk output was 2.4–9.3 times slower than Ghostty. Key-to-screen latency we have since measured again on the merged build, after fixing a timing error in the benchmark: Ntilde is about 11 ms behind Ghostty and 13 ms behind iTerm2 ([the corrected figures](/blog/ntilde-vs-ghostty-windows-terminal-iterm2/#performance-on-macos)). Throughput hasn't been measured on the merged build yet. Both are next, with the same loop: measure, attribute, switch one thing off, fix, and measure again.
