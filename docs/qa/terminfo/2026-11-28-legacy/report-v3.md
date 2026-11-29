# Legacy baseline evidence in Ntilde (v3)

This assessment adds OSC 710 to the same 17 frozen requirements and carries forward the OSC 702 qualification. [Prior assessment](report-v2.md) · [Version 3 manifest](requirements-v3.json)

Both tables on the [Legacy baseline page](https://terminfo.dev/baseline/legacy) listed the same 17 rows on 2026-11-28. The [captured membership](upstream-membership.json) preserves both lists. The [frozen manifest](requirements-v1.json) crosswalks the live links to the archived catalogue and `terminfo.dev@4.0.0` (probe hash `16a690f34c0e`). DECSSCLS appears in the catalogue and both tables. The pinned collector has no registration for it.
The [qualification inventory](https://github.com/benyblack/ntilde/blob/2653de739c5d3eb63a1935b5f2ce741901babaac/docs/qa/terminfo/2026-11-09-qualification-inventory.json) at `2653de739c5d3eb63a1935b5f2ce741901babaac` supplies the selected suite digests. The [machine-readable report](report-v3.json) records the retained run IDs, App and scripts revisions, receipt versions, and settings digests.

## Results

Every line below has a denominator of 17. The owned column grades the named bounded effects on the retained direct-local macOS App runs. “Default” refers to the feature gate. The runs use their own receipt-bound settings. The OSC 710 and OSC 702 qualifications each add one owned claim for an existing benchmark ID.

- **Owned effects with default feature gates** — 9 supported / 5 unsupported / 3 inconclusive.
- **Owned effects with checksum opt-in** — 10 supported / 4 unsupported / 3 inconclusive. Only DECRQCRA changes. This combines evidence across runs.
- **Primary pinned verdicts with default feature gates** — 4 supported / 0 unsupported / 13 inconclusive. The supplemental OSC 720 Termless-shaped replay appears in the row notes.
- **Historical stock** — 0 supported / 0 unsupported / 16 inconclusive / 1 ungraded (DECSSCLS).

From v2, OSC 710 moves from inconclusive to unsupported in both owned-effect columns. Each gains one unsupported and loses one inconclusive. Pinned and historical stock totals retain their prior values.

| Public row | Exact ID | Historical stock | Primary pinned (default gate) | Owned effect (default gate) | Evidence and limits |
| --- | --- | --- | --- | --- | --- |
| [DECFRA](https://terminfo.dev/editing/decfra-fill-rectangle) | `editing.decfra` | inconclusive | supported | supported | Stored cells show the fill and preserve the right flank. The terminal pixel path has no retained grade. [Qualification](../2026-11-09-rectangle-editing-qualification.md). |
| [DECERA](https://terminfo.dev/editing/decera-erase-rectangle) | `editing.decera` | inconclusive | supported | supported | Stored cells show the erase and preserve the right flank. The terminal pixel path has no retained grade. [Qualification](../2026-11-09-rectangle-editing-qualification.md). |
| [DECSERA](https://terminfo.dev/editing/decsera-selective-erase-rectangle) | `editing.decsera` | inconclusive | supported | supported | Protected cells and the right flank survive while unprotected target cells are erased. The terminal pixel path has no retained grade. [Qualification](../2026-11-09-selective-erase-qualification.md). |
| [DECCRA](https://terminfo.dev/editing/deccra-copy-rectangle) | `editing.deccra` | inconclusive | supported | supported | The destination receives the 2×5 source and leaves the source intact. The terminal pixel path has no retained grade. [Qualification](../2026-11-09-rectangle-editing-qualification.md). |
| [DECCARA](https://terminfo.dev/editing/deccara-change-attrs-rectangle) | `editing.deccara` | inconclusive | inconclusive | supported | Default stream extent changes the flank, which makes the pinned check inconclusive. Selecting rectangle extent with CSI 2 * x confines the change to the rectangle. [Qualification](../2026-11-09-attr-rect-qualification.md). |
| [DECRARA](https://terminfo.dev/editing/decrara-reverse-attrs-rectangle) | `editing.decrara` | inconclusive | inconclusive | supported | Default stream extent changes the flank, which makes the pinned check inconclusive. Selecting rectangle extent with CSI 2 * x confines the reversal to the rectangle. [Qualification](../2026-11-09-attr-rect-qualification.md). |
| [DECSACE](https://terminfo.dev/editing/decsace-select-attribute-change-extent) | `editing.decsace` | inconclusive | inconclusive | supported | Stored-cell witnesses distinguish default stream extent and explicit rectangle extent. The pinned probe does not observe the extent. [Qualification](../2026-11-09-attr-rect-qualification.md). |
| [DECRQCRA](https://terminfo.dev/editing/decrqcra-checksum-rectangle) | `editing.decrqcra` | inconclusive | inconclusive | unsupported | The reply is disabled by default. With AllowRectangleChecksumReport enabled in a direct-local pane, the pinned probe checks framing and request ID. The owned contract also verifies arithmetic over the retained cells. [Qualification](../2026-11-10-rectangle-checksum-qualification.md). |
| [DECCOLM](https://terminfo.dev/modes/deccolm-80-132-column) | `modes.deccolm` | inconclusive | inconclusive | unsupported | Modes 3 and 40 stayed unrecognized. The App and kernel PTY remained at 40×140 while the same-pane resize control moved both. [Qualification](../2026-11-23-deccolm-qualification.md). |
| [OSC 440](https://terminfo.dev/extensions/osc-440-audio) | `extensions.osc440-audio` | inconclusive | inconclusive | inconclusive | The pinned callback sends bell.wav and checks cursor responsiveness. The retained policy covers parser routing. An audio playback observation with a working audio control is missing. |
| [OSC 701](https://terminfo.dev/extensions/osc-701-locale) | `extensions.osc701-locale` | inconclusive | inconclusive | inconclusive | The exact locale query was silent inside complete fences. The retained policy covers parser routing. Locale set and readback evidence for the full effect is missing. [Exact query witness](../2026-11-05-query-observations.md). |
| [OSC 702](https://terminfo.dev/extensions/osc-702-version) | `extensions.osc702-version` | inconclusive | inconclusive | supported | The bare BEL request completed with zero reply bytes. The explicit ;? request returned one Ntilde version frame with matching BEL or ST. [Qualification](../2026-11-29-osc702-version/report.md). |
| [OSC 710](https://terminfo.dev/extensions/osc-710-font-normal) | `extensions.osc710-font-normal` | inconclusive | inconclusive | unsupported | The BEL and ST queries completed with zero reply bytes. The named setter left the configured and resolved face unchanged. Settings selected Monaco in the same pane, then restored Menlo. [Qualification](../2026-11-29-osc710-font-normal/report.md). |
| [OSC 720](https://terminfo.dev/extensions/osc-720-scroll-up) | `extensions.osc720-scroll-up` | inconclusive | inconclusive | unsupported | Bare OSC 720 left the viewport unchanged in the Termless-shaped replay. The terminal path checks cursor responsiveness. The owned viewport/history contract had working wheel and ED 3 controls and found no effect for the tested count and erase forms. [Qualification](../2026-11-17-osc720-qualification.md). |
| [OSC 776](https://terminfo.dev/extensions/osc-776-cell-size) | `extensions.osc776-cell-size` | inconclusive | inconclusive | supported | The bare pinned request was silent. The documented OSC 776 ; ? request returned 17;37;29 (physical pixel width, height and ascent) with both tested terminators. [Qualification](../2026-11-17-osc-cell-size-integrated-qualification.md). |
| [DECSSCLS](https://terminfo.dev/modes/decsscls-scroll-speed) | `modes.decsscls` | ungraded | inconclusive | inconclusive | The public row has no pinned collector registration or historical stock grade. A timed observation of presentation at an explicit scroll speed with a jump-scroll control is missing. |
| [DECSCLM](https://terminfo.dev/modes/decsclm-smooth-scroll) | `modes.decsclm` | inconclusive | inconclusive | unsupported | Mode 4 stayed unrecognized. Fenced scroll bursts completed within the jump-scrolling bound with and without mode 4, and the timing control detected a deliberate delay. Presentation frames were outside this receipt. [Qualification](../2026-11-25-decsclm-qualification.md). |

## Checksum settings and scope

The [App default](https://github.com/benyblack/ntilde/blob/2653de739c5d3eb63a1935b5f2ce741901babaac/src/Ntilde.App/Shell/TerminalSettings.cs#L96) and [parser gate](https://github.com/benyblack/ntilde/blob/2653de739c5d3eb63a1935b5f2ce741901babaac/src/Ntilde.VT/AnsiParser.RectangleChecksum.cs#L24) disable replies by default. The [earlier exact query](../2026-11-05-query-observations.md) retained ordered silence for the same request on its own measured App revision. The opt-in run measured framed replies and arithmetic with the setting enabled. Its separate stock run also scored DECRQCRA supported. The opt-in measurement covers the direct-local path. The [App session wiring](https://github.com/benyblack/ntilde/blob/2653de739c5d3eb63a1935b5f2ce741901babaac/src/Ntilde.App/Controls/TerminalPane.Session.cs#L251) leaves the gate disabled for mux-backed panes.
The bounded results carry the original observer limits. Stored cells establish rectangle editing and extent effects. DECSCLM covers processing time and stored state. OSC 776 covers the documented parameterized reply. Platform and observer details are in the linked qualifications. Frozen stock and common-harness scores retain their original basis.

## Reproduce

Run from the repository root with Node 24 and Python 3. The command verifies the frozen inputs and selected evidence digests and re-creates both views for comparison. Add `--rederive` to also run the original publication validators over the retained observations. Both modes work offline.

```sh
node scripts/terminfo-legacy-baseline.mjs --check --v3
```
