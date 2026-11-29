# OSC 440 audio on the direct-local macOS App

| Verdict | Result |
| --- | --- |
| Pinned terminfo.dev 4.0.0 terminal probe | inconclusive |
| Owned playback effect | Unsupported under the tested policy |
| Historical stock | inconclusive |

Ntilde consumes OSC 440 silently. The [policy audit](https://github.com/benyblack/ntilde/pull/1078) covers parser routing. This run used the existing App with its ordinary audible and visual BEL settings enabled.

The pinned probe writes the home-and-erase sequence, then the exact hex request `1b5d3434303b62656c6c2e77617607`, followed by the cursor query. The worker retained the reply `1b5b313b3152` and both ordered nonce replies. The cursor reply establishes stream consumption. The pinned callback grades playback inconclusive and has no Termless path.

The 700 ms synthetic PCM file has two separate bursts. The App and the pane worker started in the same disposable directory. The pathname `bell.wav` and the Mintty-style resource name `sounds/bell.wav` resolved to the same WAV, with hashes verified before and after. [Mintty OSC 440 documentation](https://github.com/mintty/mintty/wiki/CtrlSeqs#user-content-audio-support).

The observer tapped the single stream of the default macOS output device and checked that the system output used that same device. The tap was unmuted and excluded zero processes. The controls played the same WAV through `afplay` during the same continuous capture. The observer retains buffer times and peak amplitudes without recording raw PCM.

| Audio phase | Observation |
| --- | --- |
| No-request baseline | 0 peak |
| Positive playback before the request | detected |
| OSC 440 trial | 0 peak · 10026.4 ms after the fence |
| Positive playback after the request | detected |

The bounded result covers playback routed through the observed local output stream during the trial. No attributable playback under the tested policy.

The [retained run](owned-run.zip) includes the WAV, pane proof, exact exchange, audio buffer summaries, and receipt. The receipt was issued after the worker and App exited and the fixture was removed.

Measured App revision `7a33837d22b7b44e9d56ea9c2dbb46ee0262fe60` and captured scripts revision `81c5b4c385786ea68907adee379d89d4eb045eb3`. Run `8505c79962bd87954b640f157fadce54` used `readonly-owned-source-graph-osc440-v1`, receipt schema 1, and a 41 × 140 pane.

## Reproduce from retained evidence

```sh
node scripts/terminfo/osc-audio-publication.mjs --check
```

Run at the repository root with Node 24 and Python 3. This command verifies the archive and receipt, regrades the capture, and replays the frozen pinned callback offline.
