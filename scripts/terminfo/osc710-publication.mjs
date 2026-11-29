import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runInNewContext } from 'node:vm';
import { gunzipSync } from 'node:zlib';
import { extractOwnedArchive } from '../terminfo-core-results.mjs';
import { verifySources } from './device-identity-publication.mjs';
import { caseId, effectId, scope } from './osc710-contracts.mjs';
import { deriveRun } from './osc710-owned.mjs';
import { capturedOsc710SourceFiles, capturedOsc710SourcePolicy } from './owned-sources.mjs';
import { journal } from './static-images-receipt.mjs';
import { digest, focusedMeasurement, leaseReleasedAt, pinnedBundle, readJson, readManifest, withOwnedArchive, writePublicationFiles } from './unicode-publication-inputs.mjs';

const qa = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));
export const publication = join(qa, '2026-11-29-osc710-font-normal');
export const suiteId = scope.id;
export const contractsVersion = 1;
export const caseIds = [caseId];
const manifestHash = 'b167990f01c037c49d498e52f92edafb6be8dc7ee9b1f91689acc461bc689fd1';

function span(source, start, end) {
    const from = source.indexOf(start), to = source.indexOf(end, from + start.length);
    assert.ok(from >= 0 && to > from && !source.includes(start, from + start.length), 'pinned code span differs');
    return source.slice(from, to);
}

export async function replayPinned() {
    const path = join(qa, '2026-11-16-static-images/terminfo-dev-4.0.0.bundle.mjs.gz');
    const bytes = gunzipSync(readFileSync(path), { maxOutputLength: 1_000_000 });
    assert.equal(digest(bytes), pinnedBundle);
    const source = bytes.toString('utf8');
    const factory = span(source, 'function probe(id, termless, term, termObservationEvidence) {', '\nfunction readHyperlinkMetadata(');
    const helper = span(source, 'function unmeasuredStateEffect(', '\nfunction sixelDa1Result(');
    const registration = span(source, '    probe("' + caseId + '",', ',\n');
    const probe = runInNewContext(factory + helper + '\n' + registration, Object.create(null), { timeout: 1000 }); // NOSONAR: digest-pinned upstream code.
    assert.equal(probe.id, caseId);
    assert.equal(probe.termless, null);
    const refuse = () => assert.fail('Pinned OSC 710 must perform no terminal operation');
    const terminal = structuredClone(await probe.term(new Proxy({}, { get: refuse, has: refuse, set: refuse })));
    assert.equal(terminal.pass, false);
    assert.deepEqual(terminal.observation, { outcome: 'inconclusive', reason: 'insufficient-evidence', evidence: 'none',
        note: 'OSC 710 font selection was not attempted; this probe has no effect readback or prior-state restoration' });
    return { terminal, termless: null, observation: terminal.observation };
}

export function withRun(callback) {
    return withOwnedArchive(publication, readManifest(publication, manifestHash, assert.ok), callback);
}

function verifyAttempt(attempt) {
    const directory = mkdtempSync(join(tmpdir(), 'ntilde-osc710-attempt-'));
    try {
        assert.match(attempt.archive, /^attempts\/owned-[a-zA-Z0-9]+\.zip$/);
        const pin = { archives: { 'owned-run.zip': attempt.sha256 } };
        extractOwnedArchive(publication, pin, directory, join(publication, attempt.archive));
        const context = readJson(directory, 'context.json');
        assert.equal(context.runId, attempt.runId);
        assert.ok(context.appVersion.endsWith('+' + attempt.appRevision));
        const releasedAt = leaseReleasedAt(directory, attempt.runId, assert.ok);
        const proof = readJson(directory, 'ownership-proof.json');
        assert.ok(Date.parse(releasedAt) >= Date.parse(proof.cleanedUpAt));
        if (attempt.status === 'superseded') {
            assert.equal(proof.completed, true);
            const report = readJson(directory, 'osc710-report.json');
            const receipt = readJson(directory, 'osc710-receipt.json');
            assert.equal(report.runId, receipt.runId);
            assert.equal(receipt.runId, attempt.runId);
            for (const [file, digestExpected] of Object.entries(receipt.files)) {
                assert.equal(digest(readFileSync(join(directory, file))), digestExpected);
            }
            return { ...attempt, releasedAt, grades: report.grades };
        }
        assert.equal(attempt.status, 'failed');
        assert.equal(proof.completed, false);
        assert.equal(existsSync(join(directory, 'osc710-receipt.json')), false);
        const failure = readJson(directory, 'failure.json');
        const frames = journal(directory, 'osc710-frames.jsonl');
        assert.equal(failure.error, frames.at(-1).error);
        const controls = frames.filter(frame => frame.action).map(frame => ({
            stage: frame.stage, requested: frame.action.family, observed: frame.pixel?.renderDetails.font.primaryFamily ?? null,
            error: frame.action.error ?? null,
        }));
        return { ...attempt, releasedAt, reason: failure.error, controls };
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
}

export async function buildPublication() {
    const { owned, measurement, summary, attempts } = withRun((directory, manifest) => {
        const { context, frames, report, receipt } = deriveRun(directory);
        assert.deepEqual(report, readJson(directory, 'osc710-report.json'));
        assert.deepEqual(receipt, readJson(directory, 'osc710-receipt.json'));
        verifySources(directory, context, capturedOsc710SourceFiles, capturedOsc710SourcePolicy);
        const measurement = focusedMeasurement(directory, manifest, context, receipt, frames[0].screen);
        assert.match(measurement.appRevision, /^[a-f\d]{40}$/);
        assert.match(measurement.scriptsRevision, /^[a-f\d]{40}$/);
        assert.ok(Date.parse(measurement.releasedAt) >= Date.parse(readJson(directory, 'ownership-proof.json').sourceSnapshot.removedAt));
        const summary = { ownedRunId: context.runId, measuredAt: context.startedAt, appRevision: measurement.appRevision,
            scriptsRevision: measurement.scriptsRevision, receipt: { ...receipt, suiteId }, context: {
                adapter: context.adapter, appVersion: context.appVersion, appVersionSource: context.appVersionSource,
                initialSettingsSha256: context.initialSettingsSha256, executableSha256: context.executableSha256,
                sourceSnapshotPolicy: context.sourceSnapshotPolicy, sourceSnapshotManifestSha256: context.sourceSnapshotManifestSha256,
            } };
        return { owned: report, measurement, summary, attempts: manifest.attempts.map(verifyAttempt) };
    });
    const pinned = await replayPinned();
    const stock = readJson(qa, '2026-11-09-stock-baseline.json');
    assert.equal(stock.source.pinnedBundleSha256, pinnedBundle);
    assert.equal(stock.outcomes[caseId], 'inconclusive');
    summary.stockCollector = { rerun: false, probeHash: stock.source.probeHash, rawSha256: stock.source.rawSha256,
        note: 'Historical stock outcome carried forward from 2026-11-09-stock-baseline.json.' };
    const { query, setter, outcome } = owned.grades;
    assert.deepEqual(owned.grades, {
        query: 'unsupported', setter: 'unsupported', outcome: 'unsupported', deliveryPassed: true, fontChanged: true, restored: true,
    });
    assert.equal(owned.statePreserved, true);
    const report = {
        suiteId, contractsVersion, scope: 'One disposable direct-local macOS pane with the BEL and seven-bit ST forms.', pinnedBundleSha256: pinnedBundle, probeHash: stock.source.probeHash, measurement, owned, attempts,
        cases: [{
            caseId, pinned, contractResult: { id: effectId, contract: contractsVersion, outcome, query, setter },
            stock: { historical: stock.outcomes[caseId], runId: stock.source.stockCollectorRunId, fresh: null },
            conclusion: { grading: 'owned-effect', outcome, evidence: 'query-bytes; controlled-pixels; pane-metadata; pty-geometry',
                note: 'Fenced OSC 710 query and setter, independently observed normal face and cell and PTY geometry.' },
            divergence: { kind: 'pinned-probe-has-no-effect-readback', pinnedOutcome: pinned.terminal.observation.outcome, contractOutcome: outcome },
        }],
    };
    return { summary, report };
}

const code = value => '\x60' + value + '\x60';
function describe(row) {
    return '| ' + row.stage + ' | ' + code(row.requestHex) + ' | ' + (row.replyHex ? code(row.replyHex) : '0 bytes')
        + ' | ' + row.observed + ' |';
}

function fontRow(stage) {
    const { font, cell, grid, window } = stage;
    return '| ' + stage.stage + ' | ' + stage.savedFamily + ' | ' + font.configuredFamily + ' | '
        + font.primaryFamily + ' | ' + cell.cellWidthDip + ' × ' + cell.cellHeightDip + ' | '
        + grid.rows + ' × ' + grid.cols + ' | ' + window.windowWidthDip + ' × ' + window.windowHeightDip + ' |';
}

export function renderReport(report) {
    const { owned, measurement } = report;
    return [
        '# OSC 710 normal font in Ntilde', '',
        'The owned query graded **' + owned.grades.query + '** and the setter graded **' + owned.grades.setter
            + '** in one disposable direct-local macOS pane. The combined effect graded **' + owned.grades.outcome + '**.', '',
        'rxvt-unicode dispatches OSC 710 after a semicolon and uses a sole question mark for the query. The setter takes an X11 font description such as '
            + code('xft:Monaco') + '. BEL and ESC followed by backslash terminate the sequence. The query mirrors its terminator and can reply with an empty payload when font description reporting is disabled. [OSC dispatch](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7515) · [Normal-font handler](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7808)', '',
        'Ntilde consumes OSC 710 without a font-service dispatch. The supported OSC 7770 control reads the current point size. '
            + '[OSC dispatch](https://github.com/benyblack/ntilde/blob/' + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.Osc.cs#L34-L147) '
            + '· [Font-size replies](https://github.com/benyblack/ntilde/blob/' + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.CellSizeReports.cs)', '',
        '## Fenced exchanges', '',
        '| Stage | Request (hex) | Reply (hex) | Observation |', '| --- | --- | --- | --- |',
        ...owned.exchanges.map(describe), '',
        'The two OSC 7770 controls report the independently observed 12-point size. Every exchange completed its own paired DECRPM fence. '
            + 'The OSC 710 requests returned zero bytes, which is distinct from a framed empty description or a capture timeout.', '',
        '## Font, geometry and restoration', '',
        '| Stage | Saved family | Configured family | Resolved primary | Cell (DIP) | App and PTY grid | App client (DIP) |',
        '| --- | --- | --- | --- | --- | --- | --- |',
        ...owned.stages.filter(stage => ['bind', 'setter-bel', 'setter-st', 'finish', 'change', 'restore'].includes(stage.stage)).map(fontRow), '',
        'The renderer reported its configured family and the resolved normal face fingerprint. The font, cell metrics, App and kernel PTY grid, styled alternate-screen cells and cursor stayed unchanged across the OSC exchanges. '
            + 'The Settings font picker changed Menlo to Monaco in the same pane. The observer recorded a different resolved face fingerprint, taller cells, and fewer rows in the same window. '
            + 'The second Settings action restored the original family, fingerprint, cell metrics, geometry and prepared main-screen state. Settings preview advanced the monotonic history generation from ' + owned.stages[0].historyGeneration + ' to ' + owned.stages.at(-1).historyGeneration + '. Teardown restored the original tty mode and removed the disposable fixture before releasing the shared desktop lease.', '',
        'The frozen terminfo.dev 4.0.0 terminal callback performs no font operation and returns inconclusive with reason ' + code('insufficient-evidence')
            + '. It has no Termless callback. The historical stock grade remains inconclusive.', '',
        '## Earlier attempts', '',
        ...report.attempts.map(attempt => '- [Run ' + attempt.runId + '](' + attempt.archive + ') '
            + (attempt.status === 'superseded' ? 'passed on earlier collector sources and was superseded by a new measurement.'
                : 'retained an inconclusive font control or restoration and verified disposable teardown.')),
        '', '## Reproduce', '',
        'Run ' + code(measurement.runId) + ' used App ' + code(measurement.appRevision) + ' and collector ' + code(measurement.scriptsRevision)
            + '. The [receipt-bound archive](owned-run.zip) retains raw reply bytes, full state and renderer observations, settings, sources and verified cleanup. [Machine-readable results](report.json)', '',
        'From the repository root with Node 24 and Python 3, rederive the publication offline.', '',
        '~~~sh', 'node scripts/terminfo/osc710-publication.mjs --check', '~~~', '',
        'For a new run, build the selected App revision into a private sidecar and use the macOS desktop with Accessibility available to the collector.', '',
        '~~~sh',
        'scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar',
        'node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version ' + measurement.version + ' --scope osc710-font-normal',
        '~~~', '',
    ].join('\n');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    assert.ok(process.argv.length === 3 && ['--write', '--check'].includes(process.argv[2]), 'expected --write or --check');
    const { report, summary } = await buildPublication();
    writePublicationFiles(publication, { 'report.json': JSON.stringify(report, null, 2) + '\n',
        'summary.json': JSON.stringify(summary, null, 2) + '\n', 'report.md': renderReport(report) }, process.argv[2] === '--check', assert.ok);
}
