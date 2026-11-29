import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runInNewContext } from 'node:vm';
import { gunzipSync } from 'node:zlib';
import { verifySources } from './device-identity-publication.mjs';
import { bare, caseId, scope } from './osc702-contracts.mjs';
import { deriveRun } from './osc702-owned.mjs';
import { capturedOsc702SourceFiles, capturedOsc702SourcePolicy } from './owned-sources.mjs';
import { da } from './sixel-reports-contracts.mjs';
import { digest, focusedMeasurement, pinnedBundle, readJson, readManifest, withOwnedArchive, writeUnicodeReport } from './unicode-publication-inputs.mjs';

const qa = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));
export const publication = join(qa, '2026-11-29-osc702-version');
export const suiteId = scope.id;
export const contractsVersion = 1;
export const caseIds = [caseId];
const archiveManifests = {
    before: '326d3ac4f43b56bfdba7bef6b1f72bd9817012e8f3ae0468776f0341b6a7320b',
    after: 'f3e8997f902d9cee3c48c590ec82c516ed25833a94875352eea6f7bbab707d74',
};

function span(source, start, end) {
    const from = source.indexOf(start), to = source.indexOf(end, from + start.length);
    assert.ok(from >= 0 && to > from && !source.includes(start, from + start.length), 'pinned code span differs');
    return source.slice(from, to);
}

function pinnedProbe() {
    const path = join(qa, '2026-11-16-static-images/terminfo-dev-4.0.0.bundle.mjs.gz');
    const bytes = gunzipSync(readFileSync(path), { maxOutputLength: 1_000_000 });
    assert.equal(digest(bytes), pinnedBundle);
    const source = bytes.toString('utf8');
    const factory = span(source, 'function probe(id, termless, term, termObservationEvidence) {', '\nfunction readHyperlinkMetadata(');
    const result = span(source, 'function queryOnly(definition) {', '\nfunction unverifiedEffect(');
    const helper = span(source, 'function oscSimpleQueryProbe(', '\nfunction colorResetProbe(');
    const registration = span(source, '    oscSimpleQueryProbe("' + caseId + '",', ',\n');
    const probe = runInNewContext(factory + result + helper + '\n' + registration, Object.create(null), { timeout: 1000 }); // NOSONAR: digest-pinned upstream code.
    assert.equal(probe.id, caseId);
    return probe;
}

export async function replayPinned(terminalExchange, termlessExchange) {
    assert.equal(terminalExchange.stage, 'pinned-terminal');
    assert.equal(termlessExchange.stage, 'bare');
    assert.equal(terminalExchange.request, bare);
    assert.equal(termlessExchange.request, bare);
    assert.equal(terminalExchange.wireRequestHex, Buffer.from(bare + da).toString('hex'));
    assert.equal(termlessExchange.wireRequestHex, Buffer.from(bare).toString('hex'));
    assert.equal(terminalExchange.completed, true);
    assert.equal(termlessExchange.completed, true);
    const probe = pinnedProbe();
    let calls = 0;
    const terminal = await probe.term({
        queryWithSentinelOutcome(sequence, pattern) {
            calls++;
            assert.equal(sequence, bare);
            const raw = terminalExchange.raw;
            const sentinel = /\x1b\[\?[0-9;]+c/.exec(raw);
            assert.ok(sentinel && sentinel.index === terminalExchange.reply.length);
            const match = pattern.exec(raw);
            return match && match.index < sentinel.index
                ? { raw, match: [...match], reason: 'reply' } : { raw, match: null, reason: 'sentinel' };
        },
    });
    const termless = probe.termless({
        feedCapture(sequence) {
            calls++;
            assert.equal(sequence, bare);
            return termlessExchange.reply;
        },
    });
    assert.equal(calls, 2);
    return { terminal: structuredClone(terminal), termless: structuredClone(termless) };
}

export function withRun(kind, callback) {
    assert.ok(Object.hasOwn(archiveManifests, kind));
    const directory = kind === 'after' ? publication : join(publication, kind);
    return withOwnedArchive(directory, readManifest(directory, archiveManifests[kind], assert.ok), callback);
}

function rebuildRun(kind) {
    return withRun(kind, (directory, manifest) => {
        const { context, frames, report, receipt } = deriveRun(directory);
        assert.deepEqual(report, readJson(directory, 'osc702-report.json'));
        assert.deepEqual(receipt, readJson(directory, 'osc702-receipt.json'));
        verifySources(directory, context, capturedOsc702SourceFiles, capturedOsc702SourcePolicy);
        const measurement = focusedMeasurement(directory, manifest, context, receipt, frames[0].screen);
        assert.match(measurement.appRevision, /^[a-f\d]{40}$/);
        assert.match(measurement.scriptsRevision, /^[a-f\d]{40}$/);
        assert.ok(report.metadata.informationalVersion.endsWith('+' + measurement.appRevision));
        assert.ok(Date.parse(measurement.releasedAt) >= Date.parse(readJson(directory, 'ownership-proof.json').sourceSnapshot.removedAt));
        return { context, report, receipt, measurement, superseded: manifest.superseded };
    });
}

function expectSpellings({ exchanges }, expected) {
    assert.deepEqual(exchanges.filter(row => row.verdict).map(row => [row.stage, row.verdict]), [
        ['bare', 'unsupported'], ['pinned-terminal', 'unsupported'], ['explicit-bel', expected], ['explicit-st', expected],
    ]);
}

export async function buildPublication() {
    const before = rebuildRun('before'), after = rebuildRun('after');
    assert.notEqual(before.context.runId, after.context.runId);
    assert.notEqual(before.report.metadata.sha256, after.report.metadata.sha256);
    assert.equal(before.measurement.scriptsRevision, after.measurement.scriptsRevision);
    expectSpellings(before.report, 'unsupported');
    expectSpellings(after.report, 'supported');

    const { exchanges } = after.report;
    const pinned = await replayPinned(exchanges.find(row => row.stage === 'pinned-terminal'), exchanges.find(row => row.stage === 'bare'));
    for (const path of Object.values(pinned)) {
        assert.equal(path.observation.outcome, 'inconclusive');
        assert.equal(path.observation.reason, 'no-response');
    }
    const stock = readJson(qa, '2026-11-09-stock-baseline.json');
    assert.equal(stock.source.pinnedBundleSha256, pinnedBundle);
    assert.equal(stock.outcomes[caseId], 'inconclusive');
    const outcome = exchanges.find(row => row.stage === 'explicit-bel').verdict;
    const proof = { ownedRunId: after.context.runId, measuredAt: after.context.startedAt, appRevision: after.measurement.appRevision,
        scriptsRevision: after.measurement.scriptsRevision, receipt: { ...after.receipt, suiteId },
        context: {
            adapter: after.context.adapter, appVersion: after.context.appVersion, appVersionSource: after.context.appVersionSource,
            executableSha256: after.context.executableSha256, sourceSnapshotPolicy: after.context.sourceSnapshotPolicy,
            sourceSnapshotManifestSha256: after.context.sourceSnapshotManifestSha256,
        },
        stockCollectorRunId: stock.source.stockCollectorRunId,
        stockCollector: { rerun: false, counts: stock.counts, suiteComplete: stock.source.suiteComplete,
            probeHash: stock.source.probeHash, rawSha256: stock.source.rawSha256, sourceRevision: stock.source.collectorSourceRevision,
            note: 'Stock provenance carried forward from the frozen November 9 baseline. No fresh stock run for OSC 702.' },
    };
    const report = {
        suiteId, contractsVersion, scope: 'Fenced replies, stored cells, cursor and pane title in one disposable macOS direct-local pane per App revision.',
        pinnedBundleSha256: pinnedBundle, probeHash: stock.source.probeHash,
        measurement: after.measurement,
        before: { measurement: before.measurement, owned: before.report },
        after: after.report,
        superseded: { before: before.superseded, after: after.superseded },
        cases: [{
            caseId, pinned: { ...pinned, note: 'The pinned probe sends bare OSC 702 BEL. The catalogue requires the explicit ;? query.' },
            contractResult: { contract: contractsVersion, outcome, spellings: Object.fromEntries(exchanges
                .filter(row => row.verdict && row.stage !== 'pinned-terminal').map(row => [row.stage, row.verdict])) },
            stock: { historical: stock.outcomes[caseId], runId: stock.source.stockCollectorRunId, fresh: null },
            conclusion: { grading: 'owned-effect', outcome, evidence: 'query-bytes-and-unchanged-state; pane-metadata',
                note: 'The owned effect grades the documented explicit query.' },
            divergence: { kind: 'pinned-request-differs-from-documented-query', pinnedOutcome: pinned.termless.observation.outcome, contractOutcome: outcome },
        }],
    };
    return { summary: proof, report };
}

const code = text => '\x60' + text + '\x60';
const wire = text => code(text.replaceAll('\x1b]', 'OSC ').replaceAll('\x1b\\', ' ST').replaceAll('\x07', ' BEL'));
const displayReply = entry => entry.reply ? wire(entry.reply) : '0 bytes (completed fence)';

function renderReport(report) {
    const { measurement, before, after } = report;
    const comparison = after.exchanges.filter(row => ['bare', 'explicit-bel', 'explicit-st', 'malformed'].includes(row.stage));
    return [
        '# OSC 702 version query in Ntilde', '',
        'Ntilde answers the explicit ' + code('OSC 702;?') + ' request with its product name and version, using the same assembly version and build-metadata omission as XTVERSION. It mirrors BEL or ST. Bare OSC 702 and malformed parameters are consumed silently.', '',
        'The rxvt-unicode 9.31 implementation dispatches OSC parameters after a semicolon and answers a sole question mark. Its reply mirrors the terminator and carries rxvt-unicode-specific product, resource and version fields. Ntilde uses its own XTVERSION identity payload. [rxvt-unicode dispatch and version handler](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/#L7515)', '',
        '| Request | Before implementation | After implementation | Owned result |',
        '| --- | --- | --- | --- |',
        ...comparison.map(row => '| ' + wire(row.request) + ' | ' + displayReply(before.owned.exchanges.find(entry => entry.stage === row.stage))
            + ' | ' + displayReply(row) + ' | ' + (row.verdict ?? 'rejection control passed') + ' |'), '',
        'Each App revision used one disposable direct-local pane for all spellings. Every exchange completed an independent paired DECRPM fence. XTVERSION returned the exact assembly-derived version before the query series and again after the malformed query. The App snapshots preserved styled marker cells, a displaced cursor and the raw and displayed title across the queries. Cleanup restored the original grid, display title and tty modes, cleared the fixture OSC title to an empty value and removed the private fixture before releasing the desktop lease.', '',
        'The unchanged terminfo.dev 4.0.0 probe sends ' + wire(bare) + ' and accepts a complete OSC 702 reply with a nonempty payload terminated by BEL or ST. Its terminal callback used a dedicated bare exchange followed by the probe’s DA1 sentinel. Its Termless callback received the independently fenced bare exchange. Both replays returned inconclusive with reason ' + code('no-response') + '. The historical stock outcome is inconclusive. Fresh stock was unmeasured.', '',
        'The explicit reply was newly implemented and measured. Completed silence for the bare request was newly reverified. [Frozen Legacy report](../2026-11-28-legacy/report.md) · [Legacy v2](../2026-11-28-legacy/report-v2.md) · [Retained exact-query witness](../2026-11-05-query-observations.md)', '',
        '## Reproduce', '',
        'The before App revision was ' + code(before.measurement.appRevision) + ' and the after App revision was ' + code(measurement.appRevision)
            + '. The collector revision for both runs was ' + code(measurement.scriptsRevision) + '. The [before archive](before/owned-run.zip) and [after archive](owned-run.zip) retain the exact requests, replies, order, count, nonce fences, snapshots, source inputs, assembly metadata and cleanup proof. [Machine-readable results](report.json)', '',
        'An earlier pair used the same App builds and produced the same verdicts. Both runs were repeated after code analysis changes to the collector. '
            + '[Earlier before archive](' + report.superseded.before.archiveUrl + ') · [Earlier after archive](' + report.superseded.after.archiveUrl + ')', '',
        'From the repository root with Node 24 and Python 3, rederive the retained evidence and the Legacy reports.', '',
        '~~~sh',
        'node scripts/terminfo/osc702-publication.mjs --check',
        'node scripts/terminfo-legacy-baseline.mjs --check --v2 --rederive',
        '~~~', '',
        'For a fresh run, build the selected App revision into a private sidecar and run the collector from a checkout with the OSC 702 scope. Substitute the selected App SHA for APP_SHA.', '',
        '~~~sh',
        'scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar',
        'node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version 0.14.0+APP_SHA --scope osc702-version',
        '~~~', '',
    ].join('\n');
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    assert.ok(process.argv.length === 3 && ['--write', '--check'].includes(process.argv[2]));
    const { report, summary } = await buildPublication();
    const check = process.argv[2] === '--check';
    writeUnicodeReport(publication, report, renderReport(report), check, assert.ok);
    if (check) assert.deepEqual(readJson(publication, 'summary.json'), summary);
    else writeFileSync(join(publication, 'summary.json'), JSON.stringify(summary, null, 2) + '\n');
}
