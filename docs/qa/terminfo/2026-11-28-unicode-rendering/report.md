# Ntilde Unicode rendering qualification

The table reports two owned rendering observations. All eight pinned PTY and stored-cell results still rederive from the [five-case Unicode width report](../2026-11-25-unicode-width/report.md) and the [three-case Unicode boundary report](../2026-11-26-unicode-boundaries/report.md).

| Fixture | Pinned PTY verdict | Initial render | Corrected render |
| --- | --- | --- | --- |
| `text.combining` `é` | supported | unsupported | supported |
| `text.wide.emoji-zwj` `👨‍👩‍👧` | supported | inconclusive | supported |

## Faces and pixel observations

The primary face was Menlo Regular `22.0d2e1` (`Menlo-Regular`) at 26 DIP. The source collection SHA-256 is `f2d400484a6aace67980730ec0a9ef24ce9e535a2604f118e6fdc2510021b85f` and the App-resolved stream SHA-256 is `6b9ae69077d48b422ab27a4baa83ea2dde5adc8aa5e7a67fe95f0c84147c3c8e`.

The emoji fallback was Apple Color Emoji Regular `22.0d3e2` (`AppleColorEmoji`). The source collection SHA-256 is `12bc8221a908c5bcf05f0fce940d3c3f6e9d09d8d806ffe31a969b4ac9be8f9e`. The App reported this actual face at the joined run and all three control positions. Four OpenType table hashes matched each source face, including the `morx` shaping table. The fallback’s rendered colors were checked against the pinned collection’s 26 ppem bitmap reference. [Independent reference data](oracle.json)

HarfBuzz produced Menlo glyphs 72 and 171 for the plain and decomposed forms and confirmed that Menlo lacks all three emoji components. Apple Color Emoji produced glyph 1544 for the exact family and glyphs 1193, 1366 and 1187 for the unjoined components.

The initial App painted 25 pixels outside the accent cell and left the base cell closer to plain `e`. The corrected App uses the primary face’s canonically composed glyph when it covers the cluster and its cell width is unchanged. The glyph follows the normal atlas path. Its crop agreed with the accented outline and the guard pixels stayed identical to the blank control. Both writes returned child CPR `CSI 3;5R` after one logical cell.

The initial App resolved Helvetica for the emoji while Apple Color Emoji was available. The wrong resolved face makes the initial rendering verdict inconclusive. The corrected lookup prefers a resolved emoji face that contains the requested scalar. Its 26 × 26 pixel family image matched the joined reference with 0.009 color error per unit of reference ink, versus 0.487 for the closest unjoined glyph. Each unjoined control matched its own reference. The joined image stayed inside its two cells with no missing-glyph boxes or changed guard pixels. Child CPR returned `CSI 5;6R` for the joined family and `CSI 5;12R` after the three individually placed components.

## Reproduce

Each run used one disposable local pane on macOS 27.0.1 (26A434), arm64 with a 25 × 74 grid and 16 × 31 pixel cells. The App rendered offscreen at scale 1 and fixed time 0 ms with complex shaping enabled. The cursor was hidden during specimen captures. Repeated controls and targets matched exactly. The archive binds both App and collector revisions, PTY writes and CPRs, stored cells, PNGs, font-resolution metadata, restored main screen and kernel TTY mode, and lease release. The appearance verdicts cover these two fixtures in this macOS App renderer and these resolved faces at the measured size. [Owned archive](owned-run.zip) · [Machine-readable results](report.json)

Run `node scripts/terminfo/unicode-rendering-publication.mjs --check` for offline re-derivation. Run `NTILDE_TERMINFO_REAL_BUNDLE_REQUIRED=1 node --test scripts/terminfo/unicode-{width,boundary}-grading-collector.test.mjs` with Node 24+ to rerun the unchanged pinned callbacks.

Regenerate the independent reference with `python scripts/terminfo-unicode-rendering-oracle.py docs/qa/terminfo/2026-11-28-unicode-rendering/oracle.json --check` using the pinned system collections, fontTools 4.61.1, uharfbuzz 0.53.3 and Pillow 12.0.0.

Build App revisions `f7982692e1b850109227d9cdf757331c3fe1816d` and `ef36eb9060cd7ac209d102655ec5375603c3d665` into separate private directories with `scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar`. From the matching collector revision, run `node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope unicode-rendering` with Node 24+. The launcher takes and releases the shared desktop lock.
