# DECCOLM in direct-local Ntilde panes

On macOS 27.0.1 (26A434), the internal cursor clamp, painted pane and kernel PTY each switched **80 → 132 → 80** after the child enabled DEC private mode 40. With mode 40 off, both DECCOLM requests preserved the screen, margins, cursor and width. A reset from a trusted 132-column baseline also left it at 132. [Machine-readable report](report.json) · [Raw run and captures](owned-run.zip)

| Settled stage | Cursor clamp | Painted pane | Kernel PTY |
| --- | ---: | ---: | ---: |
| Prepared baseline | 80 | 80 | 80 |
| Mode 40 off, set | 80 | 80 | 80 |
| Mode 40 off, reset | 80 | 80 | 80 |
| Mode 40 on, set | 132 | 132 | 132 |
| Mode 40 on, reset | 80 | 80 | 80 |
| Mode 40 disabled again, set | 80 | 80 | 80 |
| Trusted native resize | 132 | 132 | 132 |
| Mode 40 off, reset from 132 | 132 | 132 | 132 |
| Trusted native restoration | 80 | 80 | 80 |

Every stage stayed at 41 rows. The harness separately read the clamp after `CSI 2;500 H`, the painted width from a full background-color row calibrated by two strips 72 cells apart, and the kernel size from `os.get_terminal_size(0)` in the child. `CSI 18 t` agreed with the painted and kernel widths. The captures came from the owned native window, with window identity and bounds checked around capture and readback.

## Sequence contract

The child enables switching with `CSI ? 40 h` and can disable it with `CSI ? 40 l`. This is a protocol gate that starts off. The measured App has no separate user setting for enabling this sequence. The App permits the resize in an active, resizable, single-pane direct-local window when the requested grid fits. VT waits for the App layout and native PTY acknowledgment, then resets both margin pairs and DECLRMM, clears the active page, and homes the cursor before consuming more output. Host refusals preserve the page and committed mode. [DEC VT510 manual](https://vt100.net/docs/vt510-rm/DECCOLM.html) · [xterm mode 40](https://invisible-island.net/xterm/ctlseqs/ctlseqs.html) · [xterm implementation](https://github.com/ThomasDickey/xterm-snapshots/blob/xterm-411a/charproc.c#L7559-L7580)

The trials use two distinguishable screen seeds and margins 2–6 vertically and 2–55 horizontally. On the accepted set and reset, the seeds disappeared, both margin pairs returned to the page edges, and the print witness sent in the same write appeared at row 1, column 1. The resulting CPR was row 1, column 18. Both transitions returned the mode 3 state implied by the accepted request. Unit tests also cover repeated acceptance, refusal, ordinary resize, state transfer, DECSTR and RIS. An accepted request at the current width still clears and homes. DECSTR keeps the gate and geometry. RIS closes the gate and resets the mode latch while keeping the current window width. Manual and flight recordings preserve the resize decision at the original CSI byte boundary for playback. A truncated flight recording retains each decision with its final byte and restores the CSI prefix when it starts at a decision. Playback applies the complete mode list in order.

## Pinned probes

The unchanged `terminfo.dev@4.0.0` Termless probe **remains inconclusive** because its criterion cannot establish a width transition. The unchanged terminal path **supports** the mode query after receiving `CSI ? 3;2 $ y` at the initial 80-column width. It measures recognition alone. The independently graded width-switch effect is **supported**. Legacy v7 keeps Termless as the primary pinned verdict. [Legacy v7 assessment](../2026-11-28-legacy/report-v7.md)

The earlier Ntilde negative qualification and the three-terminal comparison remain historical evidence. This run covers direct-local macOS windowed panes. The historical stock baseline and common-harness scores use their original runs. [Earlier DECCOLM qualification](../2026-11-23-deccolm-qualification.md) · [Three-terminal comparison](../2026-11-29-legacy-comparison/report.md)

## Reproduction

The archive identifies the App revision `2a38f912c045fbb435d74b2e20e6d1af14a89253`, collector revision `2a38f912c045fbb435d74b2e20e6d1af14a89253`, and run `3321767971fe8495866f1bac5ac22fcd`. It includes exact commands and replies, painted captures, trusted resize readbacks, private settings, build stamp, source bytes and hashes, and the cleanup receipt. The final 80-column pane was cleared with mode 40 off. The App and its worker exited before the shared desktop lease was released. Earlier attempts preserve four focus losses, the diagnostic round trip on a development build, and one startup capture with the scrollbar overlay, and successful runs before the session-retirement, static-analysis, attachment, formatting and replay fixes. [Manifest](manifest.json)

Run with Node 24 and Python 3 from the repository root. The first command verifies the archived bytes, re-decodes captures and rederives the report. The second executes the pinned probe code from a fresh integrity-checked install.

```sh
node scripts/terminfo/legacy-comparison/column-switch-publication.mjs --check
NTILDE_TERMINFO_REAL_BUNDLE_REQUIRED=1 node --test scripts/terminfo/dcl-grading-collector.test.mjs
node scripts/terminfo-legacy-baseline.mjs --check --v7
```

For a fresh native run, build the recorded App revision in a disposable worktree and invoke the collector from the recorded scripts revision. The collector takes the shared desktop lock before preflight or launch.

```sh
git worktree add --detach /tmp/deccolm-app 2a38f912c045fbb435d74b2e20e6d1af14a89253
(cd /tmp/deccolm-app && scripts/build.sh restore src/Ntilde.Cli &&
  scripts/run-sidecar.sh -c Release --skip-mcp-server --no-launch --sidecar-root /tmp/deccolm-sidecar)
xcrun swiftc scripts/terminfo/legacy-comparison/native.swift -o /tmp/deccolm-native
node scripts/terminfo/legacy-comparison/collect.mjs ntilde-deccolm-switching /tmp/deccolm-runs \
  /tmp/deccolm-native /tmp/deccolm-sidecar/Release/net10.0/Ntilde 0.14.0+2a38f912c045fbb435d74b2e20e6d1af14a89253
```
