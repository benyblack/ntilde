# DECSSCLS scroll presentation on the direct-local macOS App

The owned effect is **unsupported**. Both smooth requests presented with the baseline and jump cadence.

DEC defines DECSSCLS as `CSI Ps SP p`, with a literal space intermediate (hex `20`). Value 0 selects Smooth 2 at 9 lines per second, 4 selects Smooth 4 at 18 lines per second, and 9 selects jump scroll at the arrival rate. The catalogue writes `CSI Ps p`, assigns normal speed to 0 and 1, and describes 2–8 as progressively faster. [DEC VT510 Programmer Information, page 5–142](https://vt100.net/mirror/mds-199909/cd3/term/vt510rmb.pdf) · [Terminfo.dev catalogue](https://www.terminfo.dev/modes/decsscls-scroll-speed).

The frozen collector has neither an App nor a Termless registration. The Legacy pinned evidence remains inconclusive and historical stock remains ungraded. DECSCLM uses `CSI ? 4 h/l` and has its own processing-time qualification. [DECSCLM evidence](../2026-11-25-decsclm-qualification.md).

Each run starts with an empty, fixed-size scrolling region and its own stationary anchor. The worker sends the same twelve numbered lines from the bottom margin, so every line scrolls the region and all twelve fit in the final viewport. The controls send the same bytes one numbered line at a time at 9 and 18 lines per second. All six trials use one ScreenCaptureKit stream of the owned window. Lossless pixel stripes carry the labels and black-and-white row codes. Each row first counts as visible when its code occupies three consecutive image scanlines. Repeated pixel-identical images share a PNG, with a separate timestamped record for each complete frame.

The worker records every PTY write start and completion and the subsequent two-nonce fence. The display times come from ScreenCaptureKit translated to the same monotonic timebase. The active pane and kernel PTY kept the measured grid, and both the stored pane state and the native fixture area returned to baseline. The frame decoder checks row order, multiplicity and final positions. A clean receipt requires App and worker cleanup plus exact kernel mode restoration.

| Trial | Visible rows | Distinct first frames | First-to-last ms | Visible lines/s | Write start to first frame ms | Write start to fence ms |
| --- | --- | --- | --- | --- | --- | --- |
| baseline | 12 | 1 | 0.00 | — | 35.21 | 1.54 |
| jump | 12 | 1 | 0.00 | — | 33.44 | 8.04 |
| smooth-2 | 12 | 1 | 0.00 | — | 17.74 | 0.77 |
| smooth-4 | 12 | 1 | 0.00 | — | 16.29 | 0.52 |
| paced-9 | 12 | 12 | 1212.20 | 9.07 | 22.40 | 1223.02 |
| paced-18 | 12 | 12 | 608.95 | 18.06 | 18.91 | 611.61 |

The rate is computed over eleven inter-row intervals when the first and last row are visible in different frames. A zero spread means the rows first appeared together at the observer’s resolution.

Measured App revision `559201f44a00f2804dec041cdb2fe04935c2ebb7` and scripts revision `91b53878f24147ddfd04de2a1603e1d2a80ea387`. Run `777eeff9ed914f754d95266765aa5027` used a 41 × 140 direct-local pane, source policy `readonly-owned-source-graph-decsscls-v1`, and receipt schema 1. [Retained frames, timing and cleanup evidence](owned-run.zip).

Rejected run `cedb3ff1669f3a06de3a11cdc1fa3c35` at scripts revision `18f825187e522c54542d48c6405c2a0d7059d3eb`. The first capture used different native and PTY clock origins. Color management changed the RGB markers, so the decoder missed numbered rows. The stream reached its 400-image cap and the final census ran after the window was gone. [Archived capture](rejected-cedb3ff1669f3a06de3a11cdc1fa3c35.zip).
Rejected run `fb956cc6271c97b888fb9768632e73a6` at scripts revision `b626e83cb3b53239a10fc68e4096cef2cdf96fde`. The timestamps and row markers decoded, but the on-screen census after stopping the stream could not establish the final native window identity. [Archived capture](rejected-fb956cc6271c97b888fb9768632e73a6.zip).
Rejected run `4a7107ed677e2a00f9ab8d54da93804f` at scripts revision `91b53878f24147ddfd04de2a1603e1d2a80ea387`. The initial and final native window bounds differed by two pixels, so fixed geometry did not verify. [Archived capture](rejected-4a7107ed677e2a00f9ab8d54da93804f.zip).
Superseded run `c615ae1fb015059238b5878105f98a6f` at scripts revision `8cb03a450a173b0174470af265c52d43ca953714`. The native observer cleanup changed, so the final scripts were measured again. [Archived capture](superseded-c615ae1fb015059238b5878105f98a6f.zip).

## Reproduce

From the repository root with Node 24 and Python 3, rederive the verdict and all first-visibility times offline.

```sh
node scripts/terminfo/decsscls-publication.mjs --check
```

To collect again on an awake macOS session with Screen Recording access, build and mirror the recorded App revision, then run the recorded scripts revision. The collector acquires the shared desktop lease for setup, capture and cleanup.

```sh
node scripts/terminfo-owned.mjs --executable /absolute/sidecar/Release/net10.0/Ntilde --app-version 0.14.0+559201f44a00f2804dec041cdb2fe04935c2ebb7 --scope decsscls
```
