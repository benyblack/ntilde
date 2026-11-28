import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { assertRetainedSourceClosure, capturedUnicodeRenderingSourceFiles, capturedUnicodeRenderingSourcePolicy } from './owned-sources.mjs';
import { digest, focusedMeasurement, readJson, readManifest, withOwnedArchive, writeUnicodeReport } from './unicode-publication-inputs.mjs';
import { combining, emoji } from './unicode-rendering-contracts.mjs';
import { deriveRun, receiptFile, reportFile } from './unicode-rendering-owned.mjs';
import { gradePixels } from './unicode-rendering-pixels.mjs';
import { buildPublication as rederiveWidths } from './unicode-width-publication.mjs';
import { buildPublication as rederiveBoundaries } from './unicode-boundary-publication.mjs';

export const publication = fileURLToPath(new URL('../../docs/qa/terminfo/2026-11-28-unicode-rendering/', import.meta.url));
const manifestHash = '81c005abfe24bdc8537fb49036274e1a9a87f1a62a85b4a715c180545a5bb3b0';
const kinds = ['baseline', 'fixed'];

function predecessors() {
    const suites = [rederiveWidths(), rederiveBoundaries()];
    assert.deepEqual(suites.map(suite => suite.rows.length), [5, 3]);
    for (const suite of suites) {
        assert.ok(suite.rows.every(row => row.terminal === 'supported' && row.effect === 'supported'));
    }
    return Object.fromEntries(suites.flatMap(suite => suite.rows.map(row => [row.id, {
        pinnedPty: row.terminal, storedCellEffect: row.effect,
    }])));
}

export function verifySources(directory, context, files = capturedUnicodeRenderingSourceFiles, policy = capturedUnicodeRenderingSourcePolicy) {
    const sources = join(directory, 'sources'), manifest = readJson(directory, 'source-snapshot.json');
    assert.equal(context.sourceSnapshotPolicy, policy);
    assert.equal(manifest.schemaVersion, 1);
    assert.equal(manifest.policy, context.sourceSnapshotPolicy);
    assert.deepEqual(Object.keys(manifest.hashes), Object.keys(files));
    assert.equal(readdirSync(sources).length, Object.keys(files).length);
    assert.deepEqual(readJson(sources, 'owned-source-inventory.json'), files);
    for (const [field, file] of Object.entries(files)) {
        assert.equal(manifest.hashes[field], context[field], file + ' manifest binding');
        assert.equal(digest(readFileSync(join(sources, file))), context[field], file + ' retained bytes');
    }
    assertRetainedSourceClosure(sources, files);
    return Object.fromEntries(Object.entries(manifest.hashes).filter(([field]) => field !== 'sgrRgbInput2SourceSha256'));
}

export function withRenderingArchive(callback) {
    const manifest = readManifest(publication, manifestHash, assert.ok);
    assert.deepEqual(Object.keys(manifest.runs), kinds);
    return withOwnedArchive(publication, manifest, callback);
}

function loadRun(directory, manifest, kind, oracle) {
    const root = join(directory, kind), run = deriveRun(root);
    assert.deepEqual(run.report, readJson(root, reportFile));
    assert.deepEqual(run.receipt, readJson(root, receiptFile));
    const collectorInputs = verifySources(root, run.context);
    const measurement = focusedMeasurement(root, { ...manifest, measurement: manifest.runs[kind] },
        run.context, run.receipt, run.frames[0].screen, { mode: 'render', scale: 1, presentationTimeMs: 0 });
    const { grid, font } = run.views.targets.details;
    return { measurement, grid, outcomes: gradePixels(run.views, oracle), primary: {
        family: font.primaryFamily, streamSha256: font.primarySha256, collectionIndex: font.collectionIndex, tables: font.primaryTables,
    }, fallback: { joined: font.fallbackRuns, unjoined: run.views.controls.details.font.fallbackRuns },
    cursors: run.report.cursors, captures: run.report.captures.map(({ stage, file, sha256 }) => ({ stage, file, sha256 })),
    collectorInputs,
    };
}

export function buildPublication() {
    const pinned = predecessors();
    return withRenderingArchive((directory, manifest) => {
        const oracleBytes = readFileSync(join(publication, 'oracle.json'));
        assert.equal(digest(oracleBytes), manifest.oracleSha256);
        const oracle = JSON.parse(oracleBytes);
        assert.equal(oracle.schemaVersion, 1);
        const runs = Object.fromEntries(kinds.map(kind => [kind, loadRun(directory, manifest, kind, oracle)]));
        const { baseline, fixed } = runs;
        assert.notEqual(baseline.measurement.appRevision, fixed.measurement.appRevision);
        assert.ok(Date.parse(baseline.measurement.releasedAt) < Date.parse(fixed.measurement.startedAt));
        assert.deepEqual(baseline.grid, fixed.grid);
        assert.deepEqual(baseline.primary, fixed.primary);
        assert.deepEqual(baseline.cursors, fixed.cursors);
        // The retained draw source changes with the renderer fix. Executed collector inputs stay fixed.
        assert.deepEqual(baseline.collectorInputs, fixed.collectorInputs);
        delete baseline.collectorInputs;
        delete fixed.collectorInputs;
        return { schemaVersion: 1, pinnedBundleSha256: manifest.pinnedBundleSha256,
            oracleSha256: manifest.oracleSha256, fonts: { primary: oracle.primary, fallback: oracle.fallback },
            predecessorVerdicts: pinned, runs };
    });
}

const code = value => '\x60' + value + '\x60';

export function renderReport(report) {
    const { baseline, fixed } = report.runs;
    const { primary, fallback } = report.fonts;
    const accent = fixed.outcomes[combining.id], family = fixed.outcomes[emoji.id];
    const plain = baseline.outcomes[combining.id];
    return [
        '# Ntilde Unicode rendering qualification', '',
        'The table reports two owned rendering observations. All eight pinned PTY and stored-cell results still rederive from the [five-case Unicode width report](../2026-11-25-unicode-width/report.md) and the [three-case Unicode boundary report](../2026-11-26-unicode-boundaries/report.md).', '',
        '| Fixture | Pinned PTY verdict | Initial render | Corrected render |', '| --- | --- | --- | --- |',
        ...[combining, emoji].map(({ id, sample }) => '| ' + code(id) + ' ' + code(sample) + ' | '
            + report.predecessorVerdicts[id].pinnedPty + ' | ' + baseline.outcomes[id].outcome + ' | ' + fixed.outcomes[id].outcome + ' |'),
        '',
        '## Faces and pixel observations', '',
        'The primary face was ' + primary.family + ' ' + primary.style + ' ' + code(primary.version) + ' (' + code(primary.postscript) + ') at 26 DIP. '
            + 'The source collection SHA-256 is ' + code(primary.collectionSha256) + ' and the App-resolved stream SHA-256 is ' + code(fixed.primary.streamSha256) + '.',
        '',
        'The emoji fallback was ' + fallback.family + ' ' + fallback.style + ' ' + code(fallback.version) + ' (' + code(fallback.postscript) + '). '
            + 'The source collection SHA-256 is ' + code(fallback.collectionSha256) + '. The App reported this actual face at the joined run and all three control positions. '
            + 'Four OpenType table hashes matched each source face, including the ' + code('morx') + ' shaping table. The fallback’s rendered colors were checked against the pinned collection’s 26 ppem bitmap reference. [Independent reference data](oracle.json)',
        '',
        'HarfBuzz produced Menlo glyphs 72 and 171 for the plain and decomposed forms and confirmed that Menlo lacks all three emoji components. '
            + 'Apple Color Emoji produced glyph 1544 for the exact family and glyphs 1193, 1366 and 1187 for the unjoined components.',
        '',
        'The initial App painted ' + plain.changedPixelsOutsideCell + ' pixels outside the accent cell and left the base cell closer to plain ' + code('e') + '. '
            + 'The corrected App uses the primary face’s canonically composed glyph when it covers the cluster and its cell width is unchanged. The glyph follows the normal atlas path. Its crop agreed with the accented outline and the guard pixels stayed identical to the blank control. '
            + 'Both writes returned child CPR ' + code('CSI 3;5R') + ' after one logical cell.',
        '',
        'The initial App resolved ' + baseline.fallback.joined[0].family + ' for the emoji while Apple Color Emoji was available. The wrong resolved face makes the initial rendering verdict inconclusive. '
            + 'The corrected lookup prefers a resolved emoji face that contains the requested scalar. Its 26 × 26 pixel family image matched the joined reference with '
            + family.targetMatch.errorOverInk + ' color error per unit of reference ink, versus ' + family.targetMatch.alternativeOverInk + ' for the closest unjoined glyph. '
            + 'Each unjoined control matched its own reference. The joined image stayed inside its two cells with no missing-glyph boxes or changed guard pixels. '
            + 'Child CPR returned ' + code('CSI 5;6R') + ' for the joined family and ' + code('CSI 5;12R') + ' after the three individually placed components.',
        '',
        '## Reproduce', '',
        'Each run used one disposable local pane on ' + fixed.measurement.platform + ' with a ' + fixed.measurement.geometry.rows + ' × '
            + fixed.measurement.geometry.cols + ' grid and ' + accent.cell.width + ' × ' + accent.cell.height + ' pixel cells. '
            + 'The App rendered offscreen at scale 1 and fixed time 0 ms with complex shaping enabled. The cursor was hidden during specimen captures. Repeated controls and targets matched exactly. '
            + 'The archive binds both App and collector revisions, PTY writes and CPRs, stored cells, PNGs, font-resolution metadata, restored main screen and kernel TTY mode, and lease release. '
            + 'The appearance verdicts cover these two fixtures in this macOS App renderer and these resolved faces at the measured size. [Owned archive](owned-run.zip) · [Machine-readable results](report.json)',
        '',
        'Run ' + code('node scripts/terminfo/unicode-rendering-publication.mjs --check') + ' for offline re-derivation. '
            + 'Run ' + code('NTILDE_TERMINFO_REAL_BUNDLE_REQUIRED=1 node --test scripts/terminfo/unicode-{width,boundary}-grading-collector.test.mjs')
            + ' with Node 24+ to rerun the unchanged pinned callbacks.',
        '',
        'Regenerate the independent reference with ' + code('python scripts/terminfo-unicode-rendering-oracle.py docs/qa/terminfo/2026-11-28-unicode-rendering/oracle.json --check')
            + ' using the pinned system collections, fontTools 4.61.1, uharfbuzz 0.53.3 and Pillow 12.0.0.',
        '',
        'Build App revisions ' + code(baseline.measurement.appRevision) + ' and ' + code(fixed.measurement.appRevision) + ' into separate private directories with '
            + code('scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar') + '. '
            + 'From the matching collector revision, run ' + code('node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope unicode-rendering')
            + ' with Node 24+. The launcher takes and releases the shared desktop lock.', '',
    ].join('\n');
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    const report = buildPublication();
    writeUnicodeReport(publication, report, renderReport(report), process.argv.includes('--check'), assert.ok);
}
