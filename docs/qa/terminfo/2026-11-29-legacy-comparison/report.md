# DECCOLM and OSC 720 on macOS

This comparison uses disposable direct-local panes on the same Mac. The tables report live effects under the listed settings. Legacy v6, the public 14/17 scorecard, and the three-terminal Core results retain their original measurement basis.

## Applications and controls

| Application | Version | Starting pane (rows × columns) | Trusted width round trip | Clear and home | Wheel up and restore | Final pane restoration | Evidence |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Ntilde | 0.14.0+20d41e7f27ac25772c3dee6061aa2af976271e3e | 41 × 80 | passed | passed | 120–160 → 113–153 → 120–160 (passed) | passed | [Raw archive](ntilde.zip) |
| iTerm2, current default profile | 3.7.9 | 25 × 80 | passed | passed | 136–160 → 124–148 → 136–160 (passed) | passed | [Raw archive](iterm2.zip) |
| iTerm2, resize permission enabled | 3.7.9 | 25 × 80 | passed | passed | 136–160 → 124–148 → 136–160 (passed) | passed | [Raw archive](iterm2-resize-allowed.zip) |
| Ghostty | 1.4.0 | 24 × 80 | passed | passed | 137–160 → 101–124 → 137–160 (passed) | passed | [Raw archive](ghostty.zip) |

macOS 27.0.1 (26A434), 2× backing scale. Ntilde uses a private Debug sidecar built from `20d41e7f27ac25772c3dee6061aa2af976271e3e` and fresh direct-local settings with persistence and shell integration off. Ghostty loads a private startup file with its default config files disabled. iTerm2 uses the current default profile, whose **Disable Window Resizing** field was true. The permission-enabled run uses a disposable dynamic profile inheriting the same settings with that field false. The profile file was removed after the run. The app permission is independent of DEC private mode 40. The [JSON](report.json) records the settings, executable and build digests. [iTerm2 permission implementation](https://github.com/gnachman/iTerm2/blob/v3.7.9/sources/PTYSession/PTYSession.m#L17213-L17222). [Dynamic profiles](https://iterm2.com/documentation-dynamic-profiles.html).

## DECCOLM

### Pane and PTY resizing

Each trial starts at 80 confirmed columns. Set is `ESC [ ? 3 h` and reset is `ESC [ ? 3 l`. The second trial enables mode 40 with `ESC [ ? 40 h`. The reset gets a fresh screen seed before it runs. If set left the pane at 80 columns, the sequential reset starts at the requested pane width. The additional reset from a trusted 132-column baseline tests whether reset shrinks the pane and PTY. [DEC VT510 reference](https://vt100.net/docs/vt510-rm/DECCOLM.html). [xterm control sequences](https://invisible-island.net/xterm/ctlseqs/ctlseqs.html).

| Application and settings | Mode 40 request | Set pane and PTY | Sequential reset | Extra reset from 132 |
| --- | --- | --- | --- | --- |
| Ntilde | Default | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| Ntilde | Sent | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| iTerm2, current default profile | Default | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| iTerm2, current default profile | Sent | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| iTerm2, resize permission enabled | Default | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| iTerm2, resize permission enabled | Sent | 80→132 · supported | 132→80 · supported | Sequential reset exercised 132 |
| Ghostty | Default | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |
| Ghostty | Sent | 80→80 · unsupported | 80→80 (already at 80) | 132→132 · unsupported |

With mode 40 enabled, Ghostty erased the seed and homed the cursor while its pane and kernel PTY kept their starting widths. iTerm2 resized and erased the seed with the app permission enabled, and kept its cursor at row 4, column 7. With its default profile, iTerm2 reported modes 3 and 40 set after the enabled set request while the reported pane and PTY stayed at 80 columns. Ntilde reported both modes unrecognized and preserved the seeded rows and cursor.

The table grades pane and PTY resizing. The widths come from the kernel PTY and agree with the reported pane size from `CSI 18 t`. A trusted same-pane window resize verifies 80→132→80 in both readers and reveals a farther right-edge swatch in the wider native capture. Each original request has a native screenshot, a cursor position report (row,column), and a follow-up print witness. Clear is judged from two seeded rows.

| Application and settings | Mode 40 request | Set screen, cursor and output | Reset screen, cursor and output |
| --- | --- | --- | --- |
| Ntilde | Default | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| Ntilde | Sent | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| iTerm2, current default profile | Default | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| iTerm2, current default profile | Sent | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| iTerm2, resize permission enabled | Default | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| iTerm2, resize permission enabled | Sent | seed erased, CPR 4,7→4,7, output painted | seed erased, CPR 4,7→4,7, output painted |
| Ghostty | Default | seed preserved, CPR 4,7→4,7, output painted | seed preserved, CPR 4,7→4,7, output painted. From 132, seed preserved, CPR 4,7→4,7, output painted |
| Ghostty | Sent | seed erased, CPR 4,7→1,1, output painted | seed erased, CPR 4,7→1,1, output painted. From 132, seed erased, CPR 4,7→1,1, output painted |

### Internal-grid cursor clamp

The same cursor probe moves to row 2, column 500 with `CSI 2;500 H`, then reads the clamped column with `CSI 6 n`. An in-range move to column 73 and a trusted native 132-column pane check the observer. The Ntilde and iTerm2 follow-ups fence each mode write and wait for window operations to settle before sending CUP. For the resize-permitted iTerm2 profile, each width request starts with the disposable pane verified as the key window. iTerm2 evaluates the profile and session focus before resizing. [iTerm2 permission check](https://github.com/gnachman/iTerm2/blob/v3.7.9/sources/PTYSession/PTYSession.m#L17213-L17222).

Pane and PTY columns agree at each settled observation below. The machine-readable report lists them independently alongside the CPR and mode replies. The retests match each original application binary, macOS build and settings. The original screenshots show clearing and homing.

| Application and settings | Internal set with mode 40 off | Internal cycle with mode 40 on | Pane and PTY during cycle | Internal wide reset | Pane and PTY during wide reset | Internal switch | Evidence |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Ntilde | 80→80 | 80→80→80 | 80→80→80 | 132→132 | 132→132 | unsupported | [Retest archive](ntilde-deccolm-clamp.zip) |
| iTerm2, current default profile | 80→80 | 80→80→80 | 80→80→80 | 132→132 | 132→132 | unsupported | [Retest archive](iterm2-deccolm-clamp.zip) |
| iTerm2, resize permission enabled | 80→80 | 80→132→80 | 80→132→80 | 132→80 | 132→80 | supported | [Retest archive](iterm2-resize-allowed-deccolm-clamp.zip) |
| Ghostty | 80→80 | 80→132→80 | 80→80→80 | 132→80 | 132→132 | supported | [Retest archive](ghostty-deccolm-clamp.zip) |

### Ghostty internal grid retest

Ghostty 1.4.0 reports the layout-derived pane size for `CSI 18 t`. For the internal width, the follow-up disables origin and left/right margin modes, moves the cursor to row 2, column 500 with `CSI 2;500 H`, and reads the cursor position with `CSI 6 n`. With origin mode off, Ghostty clamps CUP against its internal column count. An in-range move to column 73 and a native 80→132→80 round trip check the observer.

The internal width stayed at 80 with mode 40 disabled. With mode 40 enabled, set and reset moved the clamp **80→132→80** inside the same 80-column pane and PTY. The extra reset inside a native 132-column pane moved the clamp **132→80** while the layout and PTY stayed at 132. Disabling mode 40 restored the internal width to 132, and the native resize and final home restored the prepared baseline.

This focused retest uses the same Ghostty executable, macOS build, and private settings as the full run. The window stayed fixed across each protocol request. The original screenshots supply the clear and home evidence, and the retest supplies the far-right cursor observations. [Retest archive](ghostty-deccolm-clamp.zip). [Ghostty CUP clamp](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/terminal/Terminal.zig#L2607-L2637). [DECCOLM handler](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/terminal/Terminal.zig#L4076-L4099). [Pane size report](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/termio/Termio.zig#L573-L592).

| Step | Cursor (row,column) | Reported pane | Kernel PTY |
| --- | --- | --- | --- |
| `prepared` | 1,1 | 24 × 80 | 24 × 80 |
| `in-range` | 2,73 | 24 × 80 | 24 × 80 |
| `baseline-clamp` | 2,80 | 24 × 80 | 24 × 80 |
| `disabled-set` | 2,80 | 24 × 80 | 24 × 80 |
| `enable` | 2,80 | 24 × 80 | 24 × 80 |
| `set` | 2,132 | 24 × 80 | 24 × 80 |
| `reset` | 2,80 | 24 × 80 | 24 × 80 |
| `disallow` | 2,80 | 24 × 80 | 24 × 80 |
| `native-wide` | 2,132 | 24 × 132 | 24 × 132 |
| `wide-enable` | 2,132 | 24 × 132 | 24 × 132 |
| `wide-reset` | 2,80 | 24 × 132 | 24 × 132 |
| `wide-disallow` | 2,132 | 24 × 132 | 24 × 132 |
| `native-restored` | 2,80 | 24 × 80 | 24 × 80 |
| `final` | 1,1 | 24 × 80 | 24 × 80 |

## OSC 720

The bare benchmark payload is `ESC ] 720 BEL`. The documented counted payload is `ESC ] 720 ; 7 ST` with the two-byte `ESC \` terminator. Each trial starts at the bottom of 160 uniquely numbered lines. Native pixels encode the same numbers printed on screen. The after image is taken before the nonprinting cursor, geometry and DA queries. The replies establish ordered delivery. Ordinary wheel events reveal earlier lines and restore the original viewport before the next trial. [rxvt-unicode protocol manual](https://github.com/exg/rxvt-unicode/blob/master/doc/rxvt.7.man.in).

| Application and settings | Bare OSC 720 | Counted OSC 720, 7 lines |
| --- | --- | --- |
| Ntilde | 120–160 → 120–160 · unsupported | 120–160 → 120–160 · unsupported |
| iTerm2, current default profile | 136–160 → 136–160 · unsupported | 136–160 → 136–160 · unsupported |
| iTerm2, resize permission enabled | 136–160 → 136–160 · unsupported | 136–160 → 136–160 · unsupported |
| Ghostty | 137–160 → 137–160 · unsupported | 137–160 → 137–160 · unsupported |

## Pinned probes and scope

The frozen `terminfo.dev@4.0.0` bundle has probe hash `16a690f34c0e` and SHA-256 `aa5f2bf9956fb16870b581157e6bac8c5f11242d6eeee7975be1d92b61d5e1f6`. Its terminal DECCOLM path queries DECRPM for mode 3. The Termless path sends set, queries mode 3, then resets and always returns inconclusive for width. Its terminal OSC 720 path clears the line at home, sends the bare OSC, and checks cursor responsiveness. The Termless path seeds 30 lines and compares viewport offsets if available. Legacy v6 records both primary pinned verdicts as **inconclusive**. The live mode replies and viewport effects in this comparison are supplemental measurements. [Legacy report v6](../2026-11-28-legacy/report-v6.md). [Three-terminal Core harness report](../2026-11-25-common-core-comparison/report.md).

The measurements cover settled pane and PTY dimensions, internal cursor clamps, cursor readback and seeded cells in windowed panes on this macOS build. Margin resets, transient resize frames, OSC 720 zero-count erase, other terminators and other platforms are outside this measurement.

## Reproduce

From the repo root with Node 24 and Python 3, run the offline check. It verifies archive digests, re-decodes original PNG pixels, checks request, window and PTY bindings, grades the effects, then compares the JSON bytes and the Markdown with canonical line endings.

```sh
node scripts/terminfo/legacy-comparison/publication.mjs --check
```

For new native measurements, build a private Ntilde sidecar from the recorded App revision using the build wrappers, compile the native helper, and run each subject serially. Use the installed iTerm2 and Ghostty builds from the table for a version-matched repetition. The runner acquires the shared desktop lease before any preflight or launch.

```sh
git worktree add --detach /tmp/legacy-app 20d41e7f27ac25772c3dee6061aa2af976271e3e
(cd /tmp/legacy-app && scripts/build.sh restore src/Ntilde.Cli &&
  scripts/run-sidecar.sh --skip-mcp-server --no-launch --sidecar-root /tmp/legacy-ntilde)
xcrun swiftc scripts/terminfo/legacy-comparison/native.swift -o /tmp/legacy-native
node scripts/terminfo/legacy-comparison/collect.mjs ntilde /tmp/legacy-runs /tmp/legacy-native /tmp/legacy-ntilde/Debug/net10.0/Ntilde 0.14.0+20d41e7f27ac25772c3dee6061aa2af976271e3e
for app in iterm2 ghostty iterm2-resize-allowed; do
  node scripts/terminfo/legacy-comparison/collect.mjs "$app" /tmp/legacy-runs /tmp/legacy-native || break
done
node scripts/terminfo/legacy-comparison/collect.mjs ntilde-deccolm-clamp /tmp/legacy-runs /tmp/legacy-native /tmp/legacy-ntilde/Debug/net10.0/Ntilde 0.14.0+20d41e7f27ac25772c3dee6061aa2af976271e3e
for app in iterm2-deccolm-clamp iterm2-resize-allowed-deccolm-clamp ghostty-deccolm-clamp; do
  node scripts/terminfo/legacy-comparison/collect.mjs "$app" /tmp/legacy-runs /tmp/legacy-native || break
done
```

The [attempts index](attempts.json) links the retained setup and observer trials, including an iTerm2 focus loss and a Ghostty launch with the cursor at row 2. The selected Ghostty run clears and homes during setup before recording its initial baseline. The permission-enabled iTerm2 measurement was repeated after adding support for a missing DynamicProfiles directory.
