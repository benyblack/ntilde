# Unicode wide-wrap and ambiguous-width rendering

| Exact specimen | Baseline pixels | Corrected pixels |
| --- | --- | --- |
| `unicode.wrap-boundary` 中 U+4E2D | supported | supported |
| `unicode.east-asian-ambiguous` ● U+25CF | unsupported | supported |

The [five width results](../2026-11-25-unicode-width/report.md), [three boundary results](../2026-11-26-unicode-boundaries/report.md), [combining and ZWJ pixels](../2026-11-28-unicode-rendering/report.md) and [flag and variation selector pixels](../2026-11-28-emoji-presentation/report.md) rederive from their original runs. The two new pixel observations cover already qualified IDs and leave the stock and Core counts unchanged.

## Paired observations

The parser setup seeded 74 ASCII As and used CUP to clear pending wrap at the final column. The separate PTY setup seeded 73 As and reached the final column without CUP. In both captures the write of `中` left the seed row intact, stored a wide cell and continuation at the start of row 2, and returned `CSI 2;3R`. Both pairs had 0 changed pixels in the previous row’s final two cells and 0 changed pixels anywhere outside the two destination cells. Their 22 × 25 pixels of ink matched the interior positive control exactly and the independent PingFang outline had 0.26 error per unit of reference ink.

In the guarded `L●X` scene, the child CPR advanced from `CSI 6;5R` to `CSI 6;6R`. The App stored `●` in one physical cell with no continuation, with L and X independently present on either side. This profile uses 1 column for this symbol. The pinned PTY callback accepts one or two. The corrected ink matched Menlo with 0.074 error per unit of reference ink. Both ASCII neighbor cells were pixel-identical before and after the write.

The baseline painted 2 antialiased pixels of the circle in the cell to its left. The App now clips direct geometric-symbol draws to their assigned cells. The focused App regression compares every pixel against the guard-only frame and checks visible ink inside the cell. The corrected capture preserves the circle’s in-cell pixels and removes the spill.

## Fonts and reproduction

The render collector verified `Menlo-Regular` `22.0d2e1` for the circle and ASCII controls and `PingFang SC` for all three CJK draws. The resolved primary stream hash was `6b9ae69077d48b422ab27a4baa83ea2dde5adc8aa5e7a67fe95f0c84147c3c8e`. The App reported the same name, cmap and GSUB digests as the pinned PingFang SC collection face in all three draws. The independent outlines use the `PingFangSC-Regular` instance of that face at weight 400. [Collection hashes, table digests, glyph IDs and sampled outlines](oracle.json)

Both disposable direct-local panes used 25 rows × 74 columns on macOS 27.0.1 (26A434), arm64, Menlo at 26 DIP, 16 × 31 pixel cells, scale 1, presentation time 0 ms and a hidden specimen cursor. The archive retains the PTY writes and replies, physical cells, all paired PNGs, source and binary fingerprints, resolved font evidence and verified cleanup. [Owned runs](owned-run.zip) · [Machine-readable results](report.json)

Run `node scripts/terminfo/unicode-width-rendering-publication.mjs --check` for offline rederivation. To regenerate the reference on the pinned macOS system, run `swift scripts/terminfo-unicode-width-rendering-oracle.swift --check docs/qa/terminfo/2026-11-28-unicode-width-rendering/oracle.json`.

The baseline used App `2653de739c5d3eb63a1935b5f2ce741901babaac` and collector `4d4803031faf1f886599094f6cc21d62973b5d42`. The corrected measurement used App `6e92bc2b1ef998d3128f35b4b0a06df46aba7749` and collector `6e92bc2b1ef998d3128f35b4b0a06df46aba7749`. Both retained the same collector inputs apart from the App draw source. To collect again, build the recorded App revision into an independent directory with `scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar`. From the corresponding collector revision with prepared terminfo.dev dependencies, run `node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope unicode-width-rendering` with Node 24+ on an awake macOS desktop. The runner takes and releases the shared desktop lock.
