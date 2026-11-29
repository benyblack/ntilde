# DECSSCLS scroll presentation on the direct-local macOS App

The owned effect is **unsupported**. Both smooth requests presented with the baseline and jump cadence.

DEC defines DECSSCLS as `CSI Ps SP p`, with a literal space intermediate (hex `20`). Value 0 selects Smooth 2 at 9 lines per second, 4 selects Smooth 4 at 18 lines per second, and 9 selects jump scroll at the arrival rate. The catalogue writes `CSI Ps p`, assigns normal speed to 0 and 1, and describes 2–8 as progressively faster. [DEC VT510 Programmer Information, page 5–142](https://vt100.net/mirror/mds-199909/cd3/term/vt510rmb.pdf) · [Terminfo.dev catalogue](https://www.terminfo.dev/modes/decsscls-scroll-speed).

The frozen collector has neither an App nor a Termless registration. The Legacy pinned evidence remains inconclusive and historical stock remains ungraded. DECSCLM uses `CSI ? 4 h/l` and has its own processing-time qualification. [DECSCLM evidence](../2026-11-25-decsclm-qualification.md).

Each run starts with an empty, fixed-size scrolling region and its own stationary anchor. The worker sends the same twelve numbered lines from the bottom margin, so every line scrolls the region and all twelve fit in the final viewport. The controls send the same bytes one numbered line at a time at 9 and 18 lines per second. All six trials use one ScreenCaptureKit stream of the owned window. Lossless pixel stripes carry the labels and black-and-white row codes. Each row first counts as visible when its code occupies three consecutive image scanlines. Repeated pixel-identical images share a PNG, with a separate timestamped record for each complete frame.

The worker records every PTY write start and completion and the subsequent two-nonce fence. The display times come from ScreenCaptureKit translated to the same monotonic timebase. The active pane and kernel PTY kept the measured grid, and both the stored pane state and the native fixture area returned to baseline. The frame decoder checks row order, multiplicity and final positions. A clean receipt requires App and worker cleanup plus exact kernel mode restoration.

Each paced control must resolve all eleven first-visibility intervals within 30 ms of its target interval and the aggregate rate within 12%. The writes must also track their prescribed intervals. The jump comparison requires a first frame within 100 ms of write start and at most a 30 ms first-to-last spread. The two smooth trials must also start within 30 ms of both jump references to grade unsupported.

| Trial | Visible rows | Distinct first frames | First-to-last ms | Visible lines/s | Write start to first frame ms | Write start to fence ms |
| --- | --- | --- | --- | --- | --- | --- |
| baseline | 12 | 1 | 0.00 | — | 30.51 | 1.35 |
| jump | 12 | 1 | 0.00 | — | 31.48 | 7.91 |
| smooth-2 | 12 | 1 | 0.00 | — | 22.60 | 0.73 |
| smooth-4 | 12 | 1 | 0.00 | — | 34.53 | 0.37 |
| paced-9 | 12 | 12 | 1213.78 | 9.06 | 14.67 | 1223.15 |
| paced-18 | 12 | 12 | 616.78 | 17.83 | 15.97 | 611.24 |

The rate is computed over eleven inter-row intervals when the first and last row are visible in different frames. A zero spread means the rows first appeared together at the observer’s resolution.

Measured App revision `559201f44a00f2804dec041cdb2fe04935c2ebb7` and scripts revision `c2a3fdd9ce62ad08ded0016deb544f2963d5326c`. Run `408a734401b620398a56b14cbd41dbe5` used a 41 × 140 direct-local pane, source policy `readonly-owned-source-graph-decsscls-v1`, and receipt schema 1. [Retained frames, timing and cleanup evidence](owned-run.zip).

Rejected run `cedb3ff1669f3a06de3a11cdc1fa3c35` at scripts revision `18f825187e522c54542d48c6405c2a0d7059d3eb`. The first capture used different native and PTY clock origins. Color management changed the RGB markers, so the decoder missed numbered rows. The stream reached its 400-image cap and the final census ran after the window was gone. [Archived capture](rejected-cedb3ff1669f3a06de3a11cdc1fa3c35.zip).
Rejected run `fb956cc6271c97b888fb9768632e73a6` at scripts revision `b626e83cb3b53239a10fc68e4096cef2cdf96fde`. The timestamps and row markers decoded, but the on-screen census after stopping the stream could not establish the final native window identity. [Archived capture](rejected-fb956cc6271c97b888fb9768632e73a6.zip).
Rejected run `4a7107ed677e2a00f9ab8d54da93804f` at scripts revision `91b53878f24147ddfd04de2a1603e1d2a80ea387`. The initial and final native window bounds differed by two pixels, so fixed geometry did not verify. [Archived capture](rejected-4a7107ed677e2a00f9ab8d54da93804f.zip).
Rejected run `531ed8ee4cbf28e13fb9bec16ba41926` at scripts revision `5c533dc432509dc9e82877d4639cc2b82ff7e8db`. The PTY produced unexpected input outside a fenced exchange. [Archived capture](rejected-531ed8ee4cbf28e13fb9bec16ba41926.zip).
Rejected run `6fcb592ee7d4f363b4a9cb63386733d0` at scripts revision `5c533dc432509dc9e82877d4639cc2b82ff7e8db`. The initial and final native window bounds did not match. [Archived capture](rejected-6fcb592ee7d4f363b4a9cb63386733d0.zip).
Rejected run `202d217c8ce0a130271a398e6833c477` at scripts revision `c702fe05c313cde180046b33a6743d0a918597b3`. ScreenCaptureKit reported a suspended sample during startup, which this observer revision refused. [Archived capture](rejected-202d217c8ce0a130271a398e6833c477.zip).
Rejected run `9a8b1ba3774d00111aed11e0714801a2` at scripts revision `c702fe05c313cde180046b33a6743d0a918597b3`. The native window outline had not settled when the initial bounds were recorded. [Archived capture](rejected-9a8b1ba3774d00111aed11e0714801a2.zip).
Superseded run `c615ae1fb015059238b5878105f98a6f` at scripts revision `8cb03a450a173b0174470af265c52d43ca953714`. The native observer cleanup changed, so the final scripts were measured again. [Archived capture](superseded-c615ae1fb015059238b5878105f98a6f.zip).
Superseded run `777eeff9ed914f754d95266765aa5027` at scripts revision `91b53878f24147ddfd04de2a1603e1d2a80ea387`. The decoder, native startup checks, and shared runner changed when the batch was stacked on OSC 701. [Archived capture](superseded-777eeff9ed914f754d95266765aa5027.zip).
Superseded run `537c58fe0412eba57a8da35799e1a1f2` at scripts revision `7f9840e83527de49f21431a74122037b0e23f4d9`. The native session and frame validation were split after SonarCloud reported excessive complexity. The measured inputs changed and the complete collection was repeated. [Archived capture](superseded-537c58fe0412eba57a8da35799e1a1f2.zip).
Superseded run `badfb5f76d4591e8d403fa1f64e6eeaa` at scripts revision `65002abc03a2a5aea31260ca03e2c3e1004fd048`. Callback continuity validation was separated from image decoding to address the remaining SonarCloud finding. The measured source changed and the full collection was repeated. [Archived capture](superseded-badfb5f76d4591e8d403fa1f64e6eeaa.zip).

## Reproduce

From the repository root with Node 24 and Python 3, rederive the verdict and all first-visibility times offline.

```sh
node scripts/terminfo/decsscls-publication.mjs --check
```

To collect again on an awake macOS session with Screen Recording access, build and mirror the recorded App revision, then run the recorded scripts revision. The collector acquires the shared desktop lease for setup, capture and cleanup.

```sh
node scripts/terminfo-owned.mjs --executable /absolute/sidecar/Release/net10.0/Ntilde --app-version 0.14.0+559201f44a00f2804dec041cdb2fe04935c2ebb7 --scope decsscls
```
