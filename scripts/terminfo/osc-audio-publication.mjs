import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runInNewContext } from 'node:vm';
import { gunzipSync } from 'node:zlib';
import { parseCursorReport } from './cursor-report.mjs';
import { caseIds, contractsVersion, suiteId } from './osc-audio-contract.mjs';
import { verifyReceipt } from './osc-audio-owned.mjs';
import { assertRetainedSourceClosure, capturedAudioSourceFiles, capturedAudioSourcePolicy } from './owned-sources.mjs';
import { replayPinned } from './rich-identity-results.mjs';
import { digest, focusedMeasurement, pinnedBundle, readJson, readManifest, withOwnedArchive, writePublicationFiles } from './unicode-publication-inputs.mjs';

const root = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));
export const publication = join(root, '2026-11-29-osc440-audio');
const manifestSha = '2011ac5d4928d5dd6bc21b145f6e90ed47648e86e63be38bc5cd2769796c416b';
const upstream = '2026-11-16-static-images/terminfo-dev-4.0.0.bundle.mjs.gz';
const stockPath = '2026-11-09-stock-baseline.json';
const caseId = caseIds[0];

function pinnedRegistration() {
    const bundle = gunzipSync(readFileSync(join(root, upstream)), { maxOutputLength: 1_000_000 });
    assert.equal(digest(bundle), pinnedBundle);
    const source = bundle.toString('utf8');
    const span = (first, next) => {
        const start = source.indexOf(first), end = source.indexOf(next, start + first.length);
        assert.ok(start >= 0 && end > start);
        return source.slice(start, end);
    };
    const helpers = span('function probe(id, termless, term, termObservationEvidence)', 'function readHyperlinkMetadata(')
        + span('function unmeasuredCellResult(', 'function sgrProbe(');
    const registration = span('    probe("extensions.osc440-audio",', ',\n    oscSimpleQueryProbe("extensions.osc7770-font-size"');
    return runInNewContext(helpers + registration, Object.create(null), { timeout: 1000 }); // NOSONAR: evaluated source is the digest-verified frozen upstream bundle.
}

export function replayAudioProbe(trial) {
    const probe = pinnedRegistration();
    assert.equal(probe.id, caseId);
    assert.equal(probe.termless, null);
    const reply = Buffer.from(trial.sample.hex, 'hex').toString('latin1');
    return replayPinned(probe, [...trial.writes, trial.query], parseCursorReport(reply));
}

function verifySources(directory, context) {
    const snapshot = readJson(directory, 'source-snapshot.json'), sources = join(directory, 'sources');
    assert.equal(context.sourceSnapshotPolicy, capturedAudioSourcePolicy);
    assert.equal(snapshot.policy, capturedAudioSourcePolicy);
    assert.deepEqual(readJson(sources, 'owned-source-inventory.json'), capturedAudioSourceFiles);
    assert.deepEqual(new Set(readdirSync(sources)), new Set(Object.values(capturedAudioSourceFiles)));
    const hashes = Object.fromEntries(Object.entries(capturedAudioSourceFiles).map(([field, file]) => {
        const sha = digest(readFileSync(join(sources, file)));
        assert.equal(context[field], sha, 'retained source differs: ' + file);
        return [field, sha];
    }));
    assert.deepEqual(hashes, snapshot.hashes);
    assertRetainedSourceClosure(sources, capturedAudioSourceFiles);
}

export async function buildPublication() {
    const manifest = readManifest(publication, manifestSha, assert.ok);
    const { actions, capture, context, effect, receipt, measurement } = withOwnedArchive(publication, manifest, (directory, input) => {
        const run = verifyReceipt(directory);
        verifySources(directory, run.context);
        const measurement = focusedMeasurement(directory, input, run.context, run.receipt, run.screen);
        const proof = readJson(directory, 'ownership-proof.json');
        assert.ok(Date.parse(measurement.releasedAt) >= Date.parse(proof.sourceSnapshot.removedAt));
        return { ...run, measurement };
    });
    const pinned = await replayAudioProbe(actions.trial);
    const stock = readJson(root, stockPath);
    assert.equal(stock.source.pinnedBundleSha256, pinnedBundle);
    assert.equal(pinned.observation.outcome, 'inconclusive');
    assert.equal(stock.outcomes[caseId], 'inconclusive');
    const summary = {
        ownedRunId: measurement.runId, measuredAt: measurement.startedAt, appRevision: measurement.appRevision,
        scriptsRevision: measurement.scriptsRevision, receipt, stockCollectorRunId: stock.source.stockCollectorRunId,
        context: {
            adapter: suiteId, appVersion: measurement.version, appVersionSource: context.appVersionSource,
            executableSha256: measurement.executableSha256, sourceSnapshotPolicy: measurement.sourcePolicy,
            sourceSnapshotManifestSha256: measurement.sourceSnapshotManifestSha256,
        },
        stockCollector: { rerun: false, note: 'Outcome carried forward from ' + stockPath + '.' },
    };
    const report = {
        suiteId, contractsVersion, runId: measurement.runId, pinnedBundleSha256: pinnedBundle, measurement,
        scope: 'Direct-local macOS pane and a default-output CoreAudio device tap.',
        capture: {
            executableSha256: capture.executableSha256, bufferCount: capture.finished?.frames.length ?? 0,
            route: capture.ready, finalRoute: capture.finished && { output: capture.finished.output, systemOutput: capture.finished.systemOutput },
            diagnostic: capture.error ?? null,
        },
        delivery: {
            writesHex: actions.trial.writes.map(write => Buffer.from(write).toString('hex')),
            queryHex: Buffer.from(actions.trial.query).toString('hex'),
            replyHex: actions.trial.sample.hex, fence: actions.trial.attempt,
        },
        fixture: { name: 'bell.wav', resource: 'sounds/bell.wav', sha256: receipt.files['bell.wav'] },
        cases: [{ caseId, pinned, termless: null, contractResult: effect,
            stock: { historical: stock.outcomes[caseId], fresh: null, runId: stock.source.stockCollectorRunId },
            conclusion: { outcome: pinned.observation.outcome, grading: 'pinned', evidence: 'stored-cells-and-cpr-and-timed-audio-device-tap' },
            ...(pinned.observation.outcome === effect.outcome ? {} : { divergence: { kind: 'pinned-inconclusive-by-design',
                pinnedOutcome: pinned.observation.outcome, contractOutcome: effect.outcome } }) }],
    };
    return { summary, report };
}

function render(report) {
    const [{ pinned, contractResult: audio, stock }] = report.cases;
    const control = label => audio.controls?.[label] ? 'detected' : 'unverified';
    const m = report.measurement;
    return [
        '# OSC 440 audio on the direct-local macOS App', '',
        '| Verdict | Result |', '| --- | --- |',
        '| Pinned terminfo.dev 4.0.0 terminal probe | ' + pinned.observation.outcome + ' |',
        '| Owned playback effect | ' + (audio.outcome === 'unsupported' ? 'Unsupported under the tested policy' : audio.outcome) + ' |',
        '| Historical stock | ' + stock.historical + ' |', '',
        'Ntilde consumes OSC 440 silently. The [policy audit](https://github.com/benyblack/ntilde/pull/1078) covers parser routing. This run used the existing App with its ordinary audible and visual BEL settings enabled.', '',
        'The pinned probe writes the home-and-erase sequence, then the exact hex request `' + report.delivery.writesHex[1]
            + '`, followed by the cursor query. The worker retained the reply `' + report.delivery.replyHex
            + '` and both ordered nonce replies. The cursor reply establishes stream consumption. The pinned callback grades playback inconclusive and has no Termless path.', '',
        'The 700 ms synthetic PCM file has two separate bursts. The App and the pane worker started in the same disposable directory. '
            + 'The pathname `bell.wav` and the Mintty-style resource name `sounds/bell.wav` resolved to the same WAV, with hashes verified before and after. [Mintty OSC 440 documentation](https://github.com/mintty/mintty/wiki/CtrlSeqs#user-content-audio-support).', '',
        'The observer tapped the single stream of the default macOS output device and checked that the system output used that same device. '
            + 'The tap was unmuted and excluded zero processes. The controls played the same WAV through `afplay` during the same continuous capture. '
            + 'The observer retains buffer times and peak amplitudes without recording raw PCM.', '',
        '| Audio phase | Observation |', '| --- | --- |',
        '| No-request baseline | ' + (audio.baselinePeak ?? 'unverified') + ' peak |',
        '| Positive playback before the request | ' + control('before') + ' |',
        '| OSC 440 trial | ' + (audio.trialPeak ?? 'unverified') + ' peak · ' + (audio.observationAfterFenceMs?.toFixed(1) ?? 'unverified') + ' ms after the fence |',
        '| Positive playback after the request | ' + control('after') + ' |', '',
        'The bounded result covers playback routed through the observed local output stream during the trial. ' + audio.reason + '.', '',
        'The [retained run](owned-run.zip) includes the WAV, pane proof, exact exchange, audio buffer summaries, and receipt. The receipt was issued after the worker and App exited and the fixture was removed.', '',
        'Measured App revision `' + m.appRevision + '` and captured scripts revision `' + m.scriptsRevision + '`. Run `' + m.runId
            + '` used `' + m.sourcePolicy + '`, receipt schema ' + m.receiptSchema + ', and a ' + m.geometry.rows + ' × ' + m.geometry.cols + ' pane.', '',
        '## Reproduce from retained evidence', '',
        '```sh', 'node scripts/terminfo/osc-audio-publication.mjs --check', '```', '',
        'Run at the repository root with Node 24 and Python 3. This command verifies the archive and receipt, regrades the capture, and replays the frozen pinned callback offline.', '',
    ].join('\n');
}

export async function publish(check) {
    const { summary, report } = await buildPublication();
    const json = value => JSON.stringify(value, null, 2) + '\n';
    writePublicationFiles(publication, { 'summary.json': json(summary), 'report.json': json(report), 'report.md': render(report) }, check, assert.ok);
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    assert.ok(process.argv.length === 3 && ['--write', '--check'].includes(process.argv[2]));
    await publish(process.argv[2] === '--check');
}
