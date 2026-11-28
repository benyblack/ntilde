# Emoji flag and presentation rendering

| Exact fixture | Initial pixel verdict | Corrected pixel verdict |
| --- | --- | --- |
| `text.wide.emoji-flags` `🇺🇸` | supported | supported |
| `text.wide.emoji-vs16` `☺️` | inconclusive | supported |

The earlier [five Unicode width cases](../2026-11-25-unicode-width/report.md) and [three boundary cases](../2026-11-26-unicode-boundaries/report.md) rederive as eight supported PTY and stored-cell results. The two [combining and ZWJ pixel verdicts](../2026-11-28-unicode-rendering/report.md) also rederive. The two pixel verdicts above add appearance evidence to already qualified benchmark IDs.

## Faces and controls

The primary face was Menlo Regular `22.0d2e1` (`Menlo-Regular`) at 26 DIP. Its collection SHA-256 was `f2d400484a6aace67980730ec0a9ef24ce9e535a2604f118e6fdc2510021b85f` and its App-resolved stream SHA-256 was `6b9ae69077d48b422ab27a4baa83ea2dde5adc8aa5e7a67fe95f0c84147c3c8e`.

The fallback was Apple Color Emoji Regular `22.0d3e2` (`AppleColorEmoji`). Its collection SHA-256 was `12bc8221a908c5bcf05f0fce940d3c3f6e9d09d8d806ffe31a969b4ac9be8f9e`. The actual face matched the pinned name, cmap, glyf and morx tables in both flag captures, both standalone regional indicators, the VS16 smiley and the party-popper control. Bare U+263A and corrected VS15 used the pinned primary. [Font identities, HarfBuzz shapes, outline masks and 26 ppem bitmap signatures](oracle.json)

| Specimen | Resolved face | Independent reference | Color or outline error per reference ink | Guard pixels changed |
| --- | --- | --- | --- | --- |
| 🇺🇸 U+1F1FA U+1F1F8 | Apple Color Emoji | US bitmap, glyph 608 | 0.003 | 0 |
| 🇨🇦 U+1F1E8 U+1F1E6 | Apple Color Emoji | Canada bitmap, glyph 413 | 0.002 | 0 |
| Standalone U+1F1FA | Apple Color Emoji | U outline, glyph 36 | 0.308 | 0 |
| Standalone U+1F1F8 | Apple Color Emoji | S outline, glyph 34 | 0.337 | 0 |
| Bare U+263A | Menlo | Smiley outline, glyph 2542 | 0.443 | 0 |
| U+263A U+FE0E (VS15) | Menlo | Smiley outline, glyph 2542 | 0.443 | 0 |
| U+263A U+FE0F (VS16) | Apple Color Emoji | Smiley bitmap, glyph 214 | 0.003 | 0 |
| 🎉 U+1F389 | Apple Color Emoji | Party-popper bitmap, glyph 783 | 0.057 | 0 |

HarfBuzz produced one US flag glyph from the exact pair. Each standalone regional indicator has its own outline and no bitmap in the pinned fallback. The outline controls are compared by ink origin because the baseline belongs to the primary grid face. The flag bitmap had 23 × 17 pixels of ink and its nearest alternative had 0.539 error per unit of reference ink.

The US flag and VS16 target captures were byte-identical across the two runs. The bare smiley was observed as text. VS16 matched the pinned color smiley with 24 × 25 pixels of ink. The initial VS15 control selected `.Lucida Grande UI` and showed a missing-glyph box. That face was outside the reference pins, so the initial VS16 batch verdict is inconclusive despite its matching specimen. The App now uses the base symbol for fallback lookup when VS15 is present and shapes that cell in its own run. The corrected VS15 capture matches the bare Menlo outline. When the primary lacks the base glyph, the renderer prefers a covering text face and caches that choice separately. App regressions compare the two orders of the smiley next to the party popper and the two cache orders for text and ordinary emoji fallback.

## Measurement and reproduction

The disposable direct-local pane ran on macOS 27.0.1 (26A434), arm64 with 25 rows and 74 columns, 16 × 31 pixel cells, scale 1 and presentation time 0 ms. Complex shaping was enabled and the specimen cursor was hidden. Each target occupied two stored cells including the continuation, and the child returned `CSI 3;6R` for both targets. Repeated captures matched, including the neighboring ASCII guard cells and the rest of the pane. The run receipts bind the PTY bytes, child CPR, stored cells, PNGs, App identities and desktop lease cleanup. A pre-capture attempt failed to start the App render timer and released its lease before the completed runs. These observations cover the measured offscreen path and the pinned macOS faces at this size. [Retained runs](owned-run.zip) · [Machine-readable results](report.json)

Run `node scripts/terminfo/emoji-presentation-publication.mjs --check` for offline rederivation. Run `python scripts/terminfo-unicode-rendering-oracle.py --emoji-presentation --check docs/qa/terminfo/2026-11-28-emoji-presentation/oracle.json` on a machine with the pinned system collections, fontTools `4.61.1`, uharfbuzz `0.53.3` and Pillow `12.0.0` to regenerate the oracle.

The measured App revisions were `15cf89c748b5b9e34524306d22a04ca3195daa3c` and `4f96233b144c4f06319c411a95abd97980c07747`. Build each into its own private directory using `scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar`. Use collector scripts from `a1ced34fcc4e1717aec6899dfd8519772c5d1bd3`. For the baseline collection, use a disposable collector checkout with `src/Ntilde.App/Shell/TerminalDrawOperation.cs` restored from the baseline App revision so the captured draw source corresponds to that build. Run `node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope emoji-presentation` with Node 24+ on an awake macOS desktop. The launcher takes and releases the shared desktop lock.
