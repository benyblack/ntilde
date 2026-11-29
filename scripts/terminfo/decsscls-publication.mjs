import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { gunzipSync } from 'node:zlib';
import { extractOwnedArchive } from '../terminfo-core-results.mjs';
import { caseIds, contractsVersion, suiteId } from './decsscls-contract.mjs';
import { verifyReceipt } from './decsscls-owned.mjs';
import { assertRetainedSourceClosure, capturedScrollSpeedSourceFiles, capturedScrollSpeedSourcePolicy } from './owned-sources.mjs';
import { digest, focusedMeasurement, pinnedBundle, readJson, readManifest, withOwnedArchive, writePublicationFiles } from './unicode-publication-inputs.mjs';

const root = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));
export const publication = join(root, '2026-11-29-decsscls');
const manifestSha = '94149c6ac5ca0118f07f13acb9e267efb9bfe609706d0f400ccc5b4cd79c5ee3';
const upstream = '2026-11-16-static-images/terminfo-dev-4.0.0.bundle.mjs.gz';
const stockPath = '2026-11-09-stock-baseline.json';
const caseId = caseIds[0];

export function verifyPinnedAbsence() {
    const bundle = gunzipSync(readFileSync(join(root, upstream)), { maxOutputLength: 1_000_000 });
    assert.equal(digest(bundle), pinnedBundle);
    assert.doesNotMatch(bundle.toString('utf8'), /decsscls/i, 'DECSSCLS occurs in the pinned collector');
    const stock = readJson(root, stockPath);
    assert.equal(stock.source.pinnedBundleSha256, pinnedBundle);
    assert.ok(!Object.hasOwn(stock.outcomes, caseId) && !Object.hasOwn(stock.ungradedDiagnostics ?? {}, caseId),
        'historical stock contains a DECSSCLS entry');
    return { historical: null, fresh: null, runId: stock.source.stockCollectorRunId };
}

function verifySources(directory, context) {
    const snapshot = readJson(directory, 'source-snapshot.json'), sources = join(directory, 'sources');
    assert.equal(context.sourceSnapshotPolicy, capturedScrollSpeedSourcePolicy);
    assert.equal(snapshot.policy, capturedScrollSpeedSourcePolicy);
    assert.deepEqual(readJson(sources, 'owned-source-inventory.json'), capturedScrollSpeedSourceFiles);
    assert.deepEqual(new Set(readdirSync(sources)), new Set(Object.values(capturedScrollSpeedSourceFiles)));
    const hashes = Object.fromEntries(Object.entries(capturedScrollSpeedSourceFiles).map(([field, file]) => {
        const sha = digest(readFileSync(join(sources, file)));
        assert.equal(context[field], sha, 'retained source differs: ' + file);
        return [field, sha];
    }));
    assert.deepEqual(hashes, snapshot.hashes);
    assertRetainedSourceClosure(sources, capturedScrollSpeedSourceFiles);
}

function verifyOtherAttempts(manifest) {
    const used = new Set([manifest.measurement.runId]);
    return [...manifest.rejected, ...manifest.superseded].map(attempt => {
        const { runId, archive, failure, scriptsRevision } = attempt;
        const kind = failure ? 'rejected' : 'superseded';
        assert.ok(/^[a-f\d]{32}$/.test(runId) && !used.has(runId) && archive === kind + '-' + runId + '.zip'
            && /^[a-f\d]{40}$/.test(scriptsRevision), 'invalid archived attempt identity');
        used.add(runId);
        const scratch = mkdtempSync(join(tmpdir(), 'ntilde-decsscls-rejected-'));
        try {
            extractOwnedArchive(publication, { archives: { 'owned-run.zip': manifest.archives[archive] } }, scratch, join(publication, archive));
            assert.equal(readJson(scratch, 'context.json').runId, runId);
            if (failure) assert.equal(readJson(scratch, 'failure.json').error, failure);
            else assert.equal(readJson(scratch, 'presentation-receipt.json').runId, runId);
            return { kind, ...attempt };
        } finally {
            rmSync(scratch, { recursive: true, force: true });
        }
    });
}

export function buildPublication() {
    const manifest = readManifest(publication, manifestSha, assert.ok);
    const { capture, context, effect, receipt, measurement } = withOwnedArchive(publication, manifest, (directory, input) => {
        const run = verifyReceipt(directory);
        verifySources(directory, run.context);
        const measurement = focusedMeasurement(directory, input, run.context, run.receipt, run.screen);
        const proof = readJson(directory, 'ownership-proof.json');
        assert.ok(Date.parse(measurement.releasedAt) >= Date.parse(proof.sourceSnapshot.removedAt));
        return { ...run, measurement };
    });
    const attempts = verifyOtherAttempts(manifest);
    const stock = verifyPinnedAbsence();
    const pinned = { termless: null, terminal: null, notTested: { reason: 'no-registration' },
        note: 'The pinned 4.0.0 collector has no DECSSCLS registration.' };
    const summary = {
        ownedRunId: measurement.runId, measuredAt: measurement.startedAt, appRevision: measurement.appRevision,
        scriptsRevision: measurement.scriptsRevision, receipt, stockCollectorRunId: stock.runId,
        context: { adapter: suiteId, appVersion: measurement.version, appVersionSource: context.appVersionSource,
            executableSha256: measurement.executableSha256, initialSettingsSha256: context.initialSettingsSha256,
            sourceSnapshotPolicy: measurement.sourcePolicy, sourceSnapshotManifestSha256: measurement.sourceSnapshotManifestSha256 },
        stockCollector: { rerun: false, note: 'Stock absence carried forward from the frozen baseline.' },
    };
    const report = {
        suiteId, contractsVersion, runId: measurement.runId, pinnedBundleSha256: pinnedBundle, measurement,
        scope: 'Direct-local macOS pane and ScreenCaptureKit window presentation.',
        capture, attempts,
        cases: [{ caseId, pinned, contractResult: effect, stock,
            conclusion: { outcome: effect.outcome, grading: 'owned-contract', evidence: 'native-window-presentation-and-pty-geometry' },
            ...(effect.outcome === 'inconclusive' ? {} : { divergence: { kind: 'unregistered-pinned-case',
                pinnedOutcome: 'inconclusive', contractOutcome: effect.outcome } }) }],
    };
    return { summary, report };
}

function render(report) {
    const [item] = report.cases, { contractResult: effect } = item;
    const fixed = value => value === null ? '—' : value.toFixed(2);
    const m = report.measurement;
    return [
        '# DECSSCLS scroll presentation on the direct-local macOS App', '',
        'The owned effect is **' + effect.outcome + '**. ' + effect.reason[0].toUpperCase() + effect.reason.slice(1) + '.', '',
        'DEC defines DECSSCLS as `CSI Ps SP p`, with a literal space intermediate (hex `20`). Value 0 selects Smooth 2 at 9 lines per second, 4 selects Smooth 4 at 18 lines per second, and 9 selects jump scroll at the arrival rate. The catalogue writes `CSI Ps p`, assigns normal speed to 0 and 1, and describes 2–8 as progressively faster. [DEC VT510 Programmer Information, page 5–142](https://vt100.net/mirror/mds-199909/cd3/term/vt510rmb.pdf) · [Terminfo.dev catalogue](https://www.terminfo.dev/modes/decsscls-scroll-speed).', '',
        'The frozen collector has neither an App nor a Termless registration. The Legacy pinned evidence remains inconclusive and historical stock remains ungraded. DECSCLM uses `CSI ? 4 h/l` and has its own processing-time qualification. [DECSCLM evidence](../2026-11-25-decsclm-qualification.md).', '',
        'Each run starts with an empty, fixed-size scrolling region and its own stationary anchor. The worker sends the same twelve numbered lines from the bottom margin, so every line scrolls the region and all twelve fit in the final viewport. The controls send the same bytes one numbered line at a time at 9 and 18 lines per second. All six trials use one ScreenCaptureKit stream of the owned window. Lossless pixel stripes carry the labels and black-and-white row codes. Each row first counts as visible when its code occupies three consecutive image scanlines. Repeated pixel-identical images share a PNG, with a separate timestamped record for each complete frame.', '',
        'The worker records every PTY write start and completion and the subsequent two-nonce fence. The display times come from ScreenCaptureKit translated to the same monotonic timebase. The active pane and kernel PTY kept the measured grid, and both the stored pane state and the native fixture area returned to baseline. The frame decoder checks row order, multiplicity and final positions. A clean receipt requires App and worker cleanup plus exact kernel mode restoration.', '',
        'Each paced control must resolve all eleven first-visibility intervals within 30 ms of its target interval and the aggregate rate within 12%. The writes must also track their prescribed intervals. The jump comparison requires a first frame within 100 ms of write start and at most a 30 ms first-to-last spread. The two smooth trials must also start within 30 ms of both jump references to grade unsupported.', '',
        '| Trial | Visible rows | Distinct first frames | First-to-last ms | Visible lines/s | Write start to first frame ms | Write start to fence ms |',
        '| --- | --- | --- | --- | --- | --- | --- |',
        ...effect.observations.map(row => '| ' + [row.id, row.firstMs.filter(value => value !== null).length, row.distinctFrames,
            fixed(row.spreadMs), fixed(row.resolvedLinesPerSecond), fixed(row.writeToFirstMs), fixed(row.fenceMs - row.writeStartMs)].join(' | ') + ' |'),
        '', 'The rate is computed over eleven inter-row intervals when the first and last row are visible in different frames. A zero spread means the rows first appeared together at the observer’s resolution.', '',
        'Measured App revision `' + m.appRevision + '` and scripts revision `' + m.scriptsRevision + '`. Run `' + m.runId
            + '` used a ' + m.geometry.rows + ' × ' + m.geometry.cols + ' direct-local pane, source policy `' + m.sourcePolicy
            + '`, and receipt schema ' + m.receiptSchema + '. [Retained frames, timing and cleanup evidence](owned-run.zip).', '',
        ...report.attempts.map(attempt => (attempt.kind === 'rejected' ? 'Rejected' : 'Superseded') + ' run `'
            + attempt.runId + '` at scripts revision `' + attempt.scriptsRevision + '`. '
            + attempt.reasons.join(' ') + ' [Archived capture](' + attempt.archive + ').'),
        '', '## Reproduce', '',
        'From the repository root with Node 24 and Python 3, rederive the verdict and all first-visibility times offline.', '',
        '```sh', 'node scripts/terminfo/decsscls-publication.mjs --check', '```', '',
        'To collect again on an awake macOS session with Screen Recording access, build and mirror the recorded App revision, then run the recorded scripts revision. The collector acquires the shared desktop lease for setup, capture and cleanup.', '',
        '```sh',
        'node scripts/terminfo-owned.mjs --executable /absolute/sidecar/Release/net10.0/Ntilde --app-version ' + m.version + ' --scope decsscls',
        '```', '',
    ].join('\n');
}

export function publish(check) {
    const { summary, report } = buildPublication();
    const json = value => JSON.stringify(value, null, 2) + '\n';
    writePublicationFiles(publication, { 'summary.json': json(summary), 'report.json': json(report), 'report.md': render(report) }, check, assert.ok);
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    assert.ok(process.argv.length === 3 && ['--write', '--check'].includes(process.argv[2]));
    publish(process.argv[2] === '--check');
}
