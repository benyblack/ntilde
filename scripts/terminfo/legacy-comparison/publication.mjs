import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gunzipSync } from 'node:zlib';
import { pythonCommand, sha256, verifiedEvidenceFile } from '../common-core-evidence.mjs';
import { deccolm, osc720 } from './protocol.mjs';
import { deriveRun } from './grade.mjs';
import { deriveClamp } from './clamp-grade.mjs';
import { peerClampSubjects } from './clamp-plan.mjs';
import { derivePeerClamp } from './peer-clamp-grade.mjs';

const directory = new URL('../../../docs/qa/terminfo/2026-11-29-legacy-comparison/', import.meta.url);
const pinnedReport = new URL('../../../docs/qa/terminfo/2026-11-28-legacy/report-v6.json', import.meta.url);
const subjectNames = {
    ntilde: 'Ntilde',
    iterm2: 'iTerm2, current default profile',
    'iterm2-resize-allowed': 'iTerm2, resize permission enabled',
    ghostty: 'Ghostty',
};
const caseIds = ['modes.deccolm', 'extensions.osc720-scroll-up'];

export function withArchive(archive, callback) {
    const extracted = mkdtempSync(join(tmpdir(), 'legacy-comparison-'));
    try {
        execFileSync(pythonCommand, ['-c', `
import pathlib, re, sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as archive:
    members = archive.infolist()
    names = [member.filename for member in members]
    if len(members) > 400 or sum(member.file_size for member in members) > 32 * 1024 * 1024:
        raise ValueError("Oversized comparison archive")
    if len(names) != len(set(names)) or any(not re.fullmatch(r"[a-z0-9][a-z0-9.-]*", name) for name in names):
        raise ValueError("Unsafe or duplicated comparison member")
    for member in members:
        (pathlib.Path(sys.argv[2]) / member.filename).write_bytes(archive.read(member))
`, archive, extracted], { timeout: 15000, stdio: ['ignore', 'pipe', 'pipe'] });
        const read = (name) => {
            assert.match(name, /^[a-z0-9][a-z0-9.-]*$/);
            return readFileSync(join(extracted, name));
        };
        return callback(JSON.parse(read('run.json')), read);
    } finally {
        rmSync(extracted, { recursive: true, force: true });
    }
}

const viewport = (lines) => lines.length ? `${lines[0]}–${lines.at(-1)}` : 'unread';
const cursor = (position) => position?.join(',') ?? 'unread';
const cols = (grid) => grid?.[1] ?? '?';

function resizeCell(result) {
    const direction = `${cols(result.pty[0])}→${cols(result.pty[1])}`;
    if (result.blocker === 'already at target') return `${direction} (already at 80)`;
    return `${direction} · ${result.outcome}` + (result.blocker ? ` (${result.blocker})` : '');
}

function screenCell(result) {
    let clearing = 'clear unread';
    if (result.cleared !== null) clearing = result.cleared ? 'seed erased' : 'seed preserved';
    const position = result.cursor.map(cursor).join('→');
    return `${clearing}, CPR ${position}, output ${result.outputPainted ? 'painted' : 'unverified'}`;
}

function scrollCell(result) {
    return `${viewport(result.before)} → ${viewport(result.after)} · ${result.outcome}` +
        (result.blocker ? ` (${result.blocker})` : '');
}

function controlsRow(run) {
    const { wheel } = run.controls;
    const yes = value => value ? 'passed' : 'unverified';
    const start = run.controls.initial?.join(' × ') ?? 'unread';
    const scroll = `${viewport(wheel.before)} → ${viewport(wheel.up)} → ${viewport(wheel.restored)} (${yes(run.controls.scroll)})`;
    return `| ${subjectNames[run.subject]} | ${run.identity.version} | ${start} | ${yes(run.controls.resize)} | ${yes(run.controls.clear)} | ${scroll} | ${yes(run.controls.restored)} | [Raw archive](${run.archive}) |`;
}

function deccolmRows(runs, cells) {
    return runs.flatMap(run => Object.entries(run.deccolmPaneResize).map(([trial, results]) => {
        const mode = trial === 'allow' ? 'Sent' : 'Default';
        return `| ${subjectNames[run.subject]} | ${mode} | ${cells(results).join(' | ')} |`;
    }));
}

function geometryCells(results) {
    const wide = results.wideReset ? resizeCell(results.wideReset) : 'Sequential reset exercised 132';
    return [resizeCell(results.set), resizeCell(results.reset), wide];
}

function screenCells(results) {
    const extra = results.wideReset ? `. From 132, ${screenCell(results.wideReset)}` : '';
    return [screenCell(results.set), screenCell(results.reset) + extra];
}

function clampComparisonRow(retest) {
    const observations = new Map(retest.observations.map(step => [step.name, step]));
    const columns = (names, field = 'cursor') => names.map(name => observations.get(name)[field][1]).join('→');
    const disabled = ['baseline-clamp', 'disabled-set'];
    const cycle = ['enable', 'set', 'reset'];
    const wide = ['wide-enable', 'wide-reset'];
    const outcome = retest.blocker ? `${retest.outcome} (${retest.blocker})` : retest.outcome;
    const app = subjectNames[retest.profile ?? 'ghostty'];
    return `| ${app} | ${columns(disabled)} | ${columns(cycle)} | ${columns(cycle, 'pty')} | ${columns(wide)} | ${columns(wide, 'pty')} | ${outcome} | [Retest archive](${retest.archive}) |`;
}

function clampComparison(report) {
    return [
        '',
        '### Internal-grid cursor clamp',
        '',
        'The same cursor probe moves to row 2, column 500 with `CSI 2;500 H`, then reads the clamped column with `CSI 6 n`. An in-range move to column 73 and a trusted native 132-column pane check the observer. The Ntilde and iTerm2 follow-ups fence each mode write and wait for window operations to settle before sending CUP. For the resize-permitted iTerm2 profile, each width request starts with the disposable pane verified as the key window. iTerm2 evaluates the profile and session focus before resizing. [iTerm2 permission check](https://github.com/gnachman/iTerm2/blob/v3.7.9/sources/PTYSession/PTYSession.m#L17213-L17222).',
        '',
        'Pane and PTY columns agree at each settled observation below. The machine-readable report lists them independently alongside the CPR and mode replies. The retests match each original application binary, macOS build and settings. The original screenshots show clearing and homing.',
        '',
        '| Application and settings | Internal set with mode 40 off | Internal cycle with mode 40 on | Pane and PTY during cycle | Internal wide reset | Pane and PTY during wide reset | Internal switch | Evidence |',
        '| --- | --- | --- | --- | --- | --- | --- | --- |',
        ...[...report.peerDeccolmInternalGrid, report.ghosttyDeccolmInternalGrid].map(clampComparisonRow),
    ];
}

function clampSection(retest) {
    const sizes = ({ cursor: position, reportedPane, pty }) =>
        `| ${position.join(',')} | ${reportedPane.join(' × ')} | ${pty.join(' × ')} |`;
    return [
        '',
        '### Ghostty internal grid retest',
        '',
        'Ghostty 1.4.0 reports the layout-derived pane size for `CSI 18 t`. For the internal width, the follow-up disables origin and left/right margin modes, moves the cursor to row 2, column 500 with `CSI 2;500 H`, and reads the cursor position with `CSI 6 n`. With origin mode off, Ghostty clamps CUP against its internal column count. An in-range move to column 73 and a native 80→132→80 round trip check the observer.',
        '',
        'The internal width stayed at 80 with mode 40 disabled. With mode 40 enabled, set and reset moved the clamp **80→132→80** inside the same 80-column pane and PTY. The extra reset inside a native 132-column pane moved the clamp **132→80** while the layout and PTY stayed at 132. Disabling mode 40 restored the internal width to 132, and the native resize and final home restored the prepared baseline.',
        '',
        `This focused retest uses the same Ghostty executable, macOS build, and private settings as the full run. The window stayed fixed across each protocol request. The original screenshots supply the clear and home evidence, and the retest supplies the far-right cursor observations. [Retest archive](${retest.archive}). [Ghostty CUP clamp](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/terminal/Terminal.zig#L2607-L2637). [DECCOLM handler](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/terminal/Terminal.zig#L4076-L4099). [Pane size report](https://github.com/ghostty-org/ghostty/blob/v1.4.0/src/termio/Termio.zig#L573-L592).`,
        '',
        '| Step | Cursor (row,column) | Reported pane | Kernel PTY |',
        '| --- | --- | --- | --- |',
        ...retest.observations.map(row => `| \`${row.name}\` ${sizes(row)}`),
    ];
}

function render(report) {
    const lines = [
        '# DECCOLM and OSC 720 on macOS',
        '',
        'This comparison uses disposable direct-local panes on the same Mac. The tables report live effects under the listed settings. Legacy v6, the public 14/17 scorecard, and the three-terminal Core results retain their original measurement basis.',
        '',
        '## Applications and controls',
        '',
        '| Application | Version | Starting pane (rows × columns) | Trusted width round trip | Clear and home | Wheel up and restore | Final pane restoration | Evidence |',
        '| --- | --- | --- | --- | --- | --- | --- | --- |',
    ];
    lines.push(...report.runs.map(controlsRow));
    lines.push('',
        'macOS 27.0.1 (26A434), 2× backing scale. Ntilde uses a private Debug sidecar built from `20d41e7f27ac25772c3dee6061aa2af976271e3e` and fresh direct-local settings with persistence and shell integration off. Ghostty loads a private startup file with its default config files disabled. iTerm2 uses the current default profile, whose **Disable Window Resizing** field was true. The permission-enabled run uses a disposable dynamic profile inheriting the same settings with that field false. The profile file was removed after the run. The app permission is independent of DEC private mode 40. The [JSON](report.json) records the settings, executable and build digests. [iTerm2 permission implementation](https://github.com/gnachman/iTerm2/blob/v3.7.9/sources/PTYSession/PTYSession.m#L17213-L17222). [Dynamic profiles](https://iterm2.com/documentation-dynamic-profiles.html).',
        '',
        '## DECCOLM',
        '',
        '### Pane and PTY resizing',
        '',
        'Each trial starts at 80 confirmed columns. Set is `ESC [ ? 3 h` and reset is `ESC [ ? 3 l`. The second trial enables mode 40 with `ESC [ ? 40 h`. The reset gets a fresh screen seed before it runs. If set left the pane at 80 columns, the sequential reset starts at the requested pane width. The additional reset from a trusted 132-column baseline tests whether reset shrinks the pane and PTY. [DEC VT510 reference](https://vt100.net/docs/vt510-rm/DECCOLM.html). [xterm control sequences](https://invisible-island.net/xterm/ctlseqs/ctlseqs.html).',
        '',
        '| Application and settings | Mode 40 request | Set pane and PTY | Sequential reset | Extra reset from 132 |',
        '| --- | --- | --- | --- | --- |',
    );
    lines.push(...deccolmRows(report.runs, geometryCells));
    lines.push('',
        'With mode 40 enabled, Ghostty erased the seed and homed the cursor while its pane and kernel PTY kept their starting widths. iTerm2 resized and erased the seed with the app permission enabled, and kept its cursor at row 4, column 7. With its default profile, iTerm2 reported modes 3 and 40 set after the enabled set request while the reported pane and PTY stayed at 80 columns. Ntilde reported both modes unrecognized and preserved the seeded rows and cursor.',
        '',
        'The table grades pane and PTY resizing. The widths come from the kernel PTY and agree with the reported pane size from `CSI 18 t`. A trusted same-pane window resize verifies 80→132→80 in both readers and reveals a farther right-edge swatch in the wider native capture. Each original request has a native screenshot, a cursor position report (row,column), and a follow-up print witness. Clear is judged from two seeded rows.',
        '',
        '| Application and settings | Mode 40 request | Set screen, cursor and output | Reset screen, cursor and output |',
        '| --- | --- | --- | --- |',
    );
    lines.push(...deccolmRows(report.runs, screenCells), ...clampComparison(report),
        ...clampSection(report.ghosttyDeccolmInternalGrid));
    lines.push('',
        '## OSC 720',
        '',
        'The bare benchmark payload is `ESC ] 720 BEL`. The documented counted payload is `ESC ] 720 ; 7 ST` with the two-byte `ESC \\` terminator. Each trial starts at the bottom of 160 uniquely numbered lines. Native pixels encode the same numbers printed on screen. The after image is taken before the nonprinting cursor, geometry and DA queries. The replies establish ordered delivery. Ordinary wheel events reveal earlier lines and restore the original viewport before the next trial. [rxvt-unicode protocol manual](https://github.com/exg/rxvt-unicode/blob/master/doc/rxvt.7.man.in).',
        '',
        '| Application and settings | Bare OSC 720 | Counted OSC 720, 7 lines |',
        '| --- | --- | --- |',
    );
    for (const run of report.runs)
        lines.push(`| ${subjectNames[run.subject]} | ${scrollCell(run.osc720.bare)} | ${scrollCell(run.osc720.count)} |`);
    lines.push('',
        '## Pinned probes and scope',
        '',
        'The frozen `terminfo.dev@4.0.0` bundle has probe hash `16a690f34c0e` and SHA-256 `aa5f2bf9956fb16870b581157e6bac8c5f11242d6eeee7975be1d92b61d5e1f6`. Its terminal DECCOLM path queries DECRPM for mode 3. The Termless path sends set, queries mode 3, then resets and always returns inconclusive for width. Its terminal OSC 720 path clears the line at home, sends the bare OSC, and checks cursor responsiveness. The Termless path seeds 30 lines and compares viewport offsets if available. Legacy v6 records both primary pinned verdicts as **inconclusive**. The live mode replies and viewport effects in this comparison are supplemental measurements. [Legacy report v6](../2026-11-28-legacy/report-v6.md). [Three-terminal Core harness report](../2026-11-25-common-core-comparison/report.md).',
        '',
        "The measurements cover settled pane and PTY dimensions, internal cursor clamps, cursor readback and seeded cells in windowed panes on this macOS build. Margin resets, transient resize frames, OSC 720 zero-count erase, other terminators and other platforms are outside this measurement.",
        '',
        '## Reproduce',
        '',
        'From the repo root with Node 24 and Python 3, run the offline check. It verifies archive digests, re-decodes original PNG pixels, checks request, window and PTY bindings, grades the effects, then compares the JSON bytes and the Markdown with canonical line endings.',
        '',
        '```sh',
        'node scripts/terminfo/legacy-comparison/publication.mjs --check',
        '```',
        '',
        'For new native measurements, build a private Ntilde sidecar from the recorded App revision using the build wrappers, compile the native helper, and run each subject serially. Use the installed iTerm2 and Ghostty builds from the table for a version-matched repetition. The runner acquires the shared desktop lease before any preflight or launch.',
        '',
        '```sh',
        'git worktree add --detach /tmp/legacy-app 20d41e7f27ac25772c3dee6061aa2af976271e3e',
        '(cd /tmp/legacy-app && scripts/build.sh restore src/Ntilde.Cli &&',
        '  scripts/run-sidecar.sh --skip-mcp-server --no-launch --sidecar-root /tmp/legacy-ntilde)',
        'xcrun swiftc scripts/terminfo/legacy-comparison/native.swift -o /tmp/legacy-native',
        'node scripts/terminfo/legacy-comparison/collect.mjs ntilde /tmp/legacy-runs /tmp/legacy-native /tmp/legacy-ntilde/Debug/net10.0/Ntilde 0.14.0+20d41e7f27ac25772c3dee6061aa2af976271e3e',
        'for app in iterm2 ghostty iterm2-resize-allowed; do',
        '  node scripts/terminfo/legacy-comparison/collect.mjs "$app" /tmp/legacy-runs /tmp/legacy-native || break',
        'done',
        'node scripts/terminfo/legacy-comparison/collect.mjs ntilde-deccolm-clamp /tmp/legacy-runs /tmp/legacy-native /tmp/legacy-ntilde/Debug/net10.0/Ntilde 0.14.0+20d41e7f27ac25772c3dee6061aa2af976271e3e',
        'for app in iterm2-deccolm-clamp iterm2-resize-allowed-deccolm-clamp ghostty-deccolm-clamp; do',
        '  node scripts/terminfo/legacy-comparison/collect.mjs "$app" /tmp/legacy-runs /tmp/legacy-native || break',
        'done',
        '```',
        '',
        'The [attempts index](attempts.json) links the retained setup and observer trials, including an iTerm2 focus loss and a Ghostty launch with the cursor at row 2. The selected Ghostty run clears and homes during setup before recording its initial baseline. The permission-enabled iTerm2 measurement was repeated after adding support for a missing DynamicProfiles directory.',
        '',
    );
    return lines.join('\n');
}

function matchOriginal(retest, original) {
    assert.notEqual(retest.runId, original.runId);
    assert.deepEqual(retest.identity, original.identity);
    assert.deepEqual(retest.settings, original.settings);
    assert.equal(retest.os, original.os);
    assert.deepEqual(retest.observations[0].pty, original.controls.initial);
}

export function buildPublication() {
    const manifest = JSON.parse(readFileSync(new URL('manifest.json', directory)));
    assert.equal(manifest.schemaVersion, 3);
    const pinned = readFileSync(pinnedReport);
    assert.equal(sha256(pinned), manifest.pinnedSha256);
    const legacy = JSON.parse(pinned);
    assert.equal(legacy.schemaVersion, 6);
    const bundle = new URL('../2026-11-18-kitty-animation-compose/terminfo-dev-4.0.0.bundle.mjs.gz', pinnedReport);
    assert.equal(sha256(gunzipSync(readFileSync(bundle))), legacy.collector.bundleSha256);
    const load = (entry, derive) => {
        const proof = verifiedEvidenceFile(fileURLToPath(directory), entry);
        return withArchive(proof.path, (raw, read) => {
            assert.equal(raw.checkout, entry.harnessRevision);
            assert.deepEqual(raw.sources, manifest.measuredSources[entry.harnessRevision]);
            return { archive: entry.path, ...derive(raw, read) };
        });
    };
    const runs = Object.keys(subjectNames).map(subject => {
        const run = load(manifest.runs[subject], deriveRun);
        assert.equal(run.subject, subject);
        return run;
    });
    const ghostty = runs.find(run => run.subject === 'ghostty');
    const retest = load(manifest.ghosttyClamp, deriveClamp);
    matchOriginal(retest, ghostty);
    const peers = Object.entries(peerClampSubjects).map(([subject, profile]) => {
        const sample = load(manifest.peerClamps[subject], derivePeerClamp);
        assert.equal(sample.profile, profile);
        matchOriginal(sample, runs.find(run => run.subject === profile));
        return sample;
    });
    assert.equal(new Set([retest, ...peers].map(run => run.runId)).size, peers.length + 1);
    const attempts = JSON.parse(readFileSync(new URL('attempts.json', directory)));
    for (const attempt of attempts) verifiedEvidenceFile(fileURLToPath(directory), attempt);
    return {
        schemaVersion: 3, requests: { deccolm, osc720 },
        collector: legacy.collector,
        pinned: caseIds.map(id => {
            const { pinnedVerdict, pinnedPaths, historicalStock } = legacy.rows.find(row => row.id === id);
            return { id, pinnedVerdict, pinnedPaths, historicalStock };
        }),
        runs, ghosttyDeccolmInternalGrid: retest, peerDeccolmInternalGrid: peers,
    };
}

export function publicationFiles() {
    const report = buildPublication();
    return { 'report.json': JSON.stringify(report, null, 2) + '\n', 'report.md': render(report) };
}

export function checkPublication(readText) {
    const files = publicationFiles();
    for (const [name, expected] of Object.entries(files)) {
        const actual = readText(name);
        // Git's Windows checkout uses CRLF for Markdown. JSON and archive digests stay byte-exact.
        const canonical = name === 'report.md' ? actual.replaceAll('\r\n', '\n') : actual;
        assert.equal(canonical, expected, `${name} differs from retained evidence`);
    }
    return files;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
    const command = process.argv[2];
    assert.ok(['--check', '--write'].includes(command), 'Pass --check or --write.');
    if (command === '--write') {
        for (const [name, contents] of Object.entries(publicationFiles()))
            writeFileSync(new URL(name, directory), contents);
    } else {
        checkPublication(name => readFileSync(new URL(name, directory), 'utf8'));
    }
    console.log('Legacy comparison verified');
}
