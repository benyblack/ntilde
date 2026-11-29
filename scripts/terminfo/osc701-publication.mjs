import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runInNewContext } from 'node:vm';
import { gunzipSync } from 'node:zlib';
import { verifySources } from './device-identity-publication.mjs';
import { da1 } from './device-identity-contracts.mjs';
import { alternate, caseId, hex, query, scope } from './osc701-contracts.mjs';
import { deriveRun } from './osc701-owned.mjs';
import { capturedOsc701SourceFiles, capturedOsc701SourcePolicy } from './owned-sources.mjs';
import { da } from './sixel-reports-contracts.mjs';
import { digest, focusedMeasurement, pinnedBundle, readJson, readManifest, withOwnedArchive, writePublicationFiles } from './unicode-publication-inputs.mjs';

const qa = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));
export const publication = join(qa, '2026-11-29-osc701-locale');
export const suiteId = scope.id;
export const contractsVersion = 1;
export const caseIds = [caseId];
const manifestSha = '7612b62f811458f0747b05fa671e22a1673fb4d29c2cafc473d7fd4659fe1df9';

function pinnedProbe() {
    const bytes = gunzipSync(readFileSync(join(qa, '2026-11-16-static-images/terminfo-dev-4.0.0.bundle.mjs.gz')), { maxOutputLength: 1_000_000 });
    assert.equal(digest(bytes), pinnedBundle);
    const source = bytes.toString('utf8');
    const span = (start, end) => {
        const from = source.indexOf(start), to = source.indexOf(end, from + start.length);
        assert.ok(from >= 0 && to > from && !source.includes(start, from + start.length));
        return source.slice(from, to);
    };
    const factory = span('function probe(id, termless, term, termObservationEvidence) {', '\nfunction readHyperlinkMetadata(');
    const result = span('function queryOnly(definition) {', '\nfunction unverifiedEffect(');
    const helper = span('function oscSimpleQueryProbe(', '\nfunction colorResetProbe(');
    const registration = span('    oscSimpleQueryProbe("' + caseId + '",', ',\n');
    const probe = runInNewContext(factory + result + helper + '\n' + registration, Object.create(null), { timeout: 1000 }); // NOSONAR: digest-verified frozen upstream code.
    assert.equal(probe.id, caseId);
    return probe;
}

export async function replayPinned(terminalExchange, termlessExchange) {
    assert.equal(terminalExchange.stage, 'pinned-terminal');
    assert.equal(termlessExchange.stage, 'explicit');
    assert.equal(terminalExchange.wireRequestHex, hex(query + da));
    assert.equal(termlessExchange.wireRequestHex, hex(query));
    assert.equal(terminalExchange.completed, true);
    assert.equal(termlessExchange.completed, true);
    assert.equal(terminalExchange.rawHex, terminalExchange.replyHex + hex(da1));
    assert.equal(termlessExchange.rawHex, termlessExchange.replyHex);
    const probe = pinnedProbe();
    let calls = 0;
    const terminal = await probe.term({
        queryWithSentinelOutcome(sequence, pattern) {
            calls++;
            assert.equal(sequence, query);
            const raw = Buffer.from(terminalExchange.rawHex, 'hex').toString('latin1');
            const match = pattern.exec(Buffer.from(terminalExchange.replyHex, 'hex').toString('latin1'));
            return { raw, match, reason: match ? 'reply' : 'sentinel' };
        },
    });
    const termless = probe.termless({
        feedCapture(sequence) {
            calls++;
            assert.equal(sequence, query);
            return Buffer.from(termlessExchange.replyHex, 'hex').toString('latin1');
        },
    });
    assert.equal(calls, 2);
    return { terminal: structuredClone(terminal), termless: structuredClone(termless), setter: null };
}

export function withRun(callback) {
    return withOwnedArchive(publication, readManifest(publication, manifestSha, assert.ok), callback);
}

export async function buildPublication() {
    const { context, owned, receipt, measurement, attempts } = withRun((directory, manifest) => {
        const { context, frames, report, receipt } = deriveRun(directory);
        assert.deepEqual(report, readJson(directory, 'osc701-report.json'));
        assert.deepEqual(receipt, readJson(directory, 'osc701-receipt.json'));
        verifySources(directory, context, capturedOsc701SourceFiles, capturedOsc701SourcePolicy);
        const measurement = focusedMeasurement(directory, manifest, context, receipt, frames[0].screen);
        assert.match(measurement.appRevision, /^[a-f\d]{40}$/);
        assert.match(measurement.scriptsRevision, /^[a-f\d]{40}$/);
        assert.equal(report.metadata.informationalVersion, measurement.version);
        assert.ok(Date.parse(measurement.releasedAt) >= Date.parse(readJson(directory, 'ownership-proof.json').sourceSnapshot.removedAt));
        const { historyGeneration } = report.decoding;
        assert.ok(historyGeneration.afterControlReset > historyGeneration.initial);
        assert.equal(historyGeneration.final, historyGeneration.afterControlReset);
        for (const attempt of manifest.attempts) {
            assert.equal(digest(readFileSync(join(publication, attempt.file))), attempt.sha256);
            assert.notEqual(attempt.runId, measurement.runId);
        }
        return { context, owned: report, receipt, measurement, attempts: manifest.attempts };
    });
    const terminal = owned.exchanges.find(row => row.stage === 'pinned-terminal');
    const explicit = owned.exchanges.find(row => row.stage === 'explicit');
    const pinned = await replayPinned(terminal, explicit);
    const stock = readJson(qa, '2026-11-09-stock-baseline.json');
    assert.equal(stock.source.pinnedBundleSha256, pinnedBundle);
    assert.equal(stock.outcomes[caseId], 'inconclusive');
    const outcome = owned.query === owned.setter.outcome ? owned.query : 'inconclusive';
    const pinnedOutcome = pinned.termless.observation.outcome;
    const summary = {
        ownedRunId: measurement.runId, measuredAt: measurement.startedAt, appRevision: measurement.appRevision,
        scriptsRevision: measurement.scriptsRevision, receipt, stockCollectorRunId: stock.source.stockCollectorRunId,
        context: {
            adapter: suiteId, appVersion: measurement.version, appVersionSource: context.appVersionSource,
            executableSha256: measurement.executableSha256, sourceSnapshotPolicy: measurement.sourcePolicy,
            sourceSnapshotManifestSha256: measurement.sourceSnapshotManifestSha256,
        },
        stockCollector: { rerun: false, note: 'Outcome carried forward from the frozen November 9 stock baseline.' },
    };
    return { summary, report: {
        suiteId, contractsVersion, pinnedBundleSha256: pinnedBundle, probeHash: stock.source.probeHash, measurement,
        scope: 'Fenced replies and paired stored cells in one disposable macOS direct-local pane.',
        owned, attempts,
        cases: [{
            caseId, pinned,
            contractResult: { outcome, query: { outcome: owned.query, exchanges: [terminal.kind, explicit.kind] }, setter: owned.setter },
            stock: { historical: stock.outcomes[caseId], fresh: null, runId: stock.source.stockCollectorRunId },
            conclusion: { outcome, grading: 'owned-effect', evidence: 'query-bytes-and-stored-cells',
                note: 'The pinned query requires a locale payload and leaves completed silence inconclusive. The owned setter grades the observable decoding transition.' },
            ...(pinnedOutcome === outcome ? {} : { divergence: { kind: 'completed-silence-and-independent-decoder-effect',
                pinnedOutcome, contractOutcome: outcome } }),
        }],
    } };
}

const code = value => '\x60' + value + '\x60';

function render(report) {
    const { measurement, owned } = report;
    const { contractResult, pinned, stock } = report.cases[0];
    const { decoding } = owned;
    return [
        '# OSC 701 locale in the direct-local macOS App', '',
        '| Criterion | Verdict | Observation |', '| --- | --- | --- |',
        '| Owned locale query | ' + contractResult.query.outcome + ' | Both requests completed their fences with zero OSC 701 reply bytes. |',
        '| Owned locale setter | ' + contractResult.setter.outcome + ' | The pane decoded ' + code(decoding.specimenHex)
            + ' as ' + code(decoding.before) + ' before and ' + code(decoding.after) + ' after the alternate-locale request. |',
        '| Pinned terminal and Termless callbacks | ' + pinned.terminal.observation.outcome + ' / ' + pinned.termless.observation.outcome
            + ' | Both callbacks returned ' + code(pinned.terminal.observation.reason) + '. The pinned registration grades only the query. |',
        '| Historical stock | ' + stock.historical + ' | November 9 baseline. Fresh stock is unmeasured. |', '',
        'rxvt-unicode 9.31 accepts ' + code('OSC 701;?') + ' and mirrors the request terminator. With locale disclosure disabled, it returns a complete OSC 701 frame with an empty payload. A locale argument changes its decoder locale and updates tty UTF-8 mode and X locale handling. Its PTY reader decodes multibyte input with ' + code('mbrtowc') + '. [rxvt-unicode manual](https://man.archlinux.org/man/extra/rxvt-unicode/urxvt.7.en) · [rxvt-unicode implementation](https://sources.debian.org/src/rxvt-unicode/9.31-3/src/command.C/)', '',
        'The pinned terminfo.dev 4.0.0 registration sends ' + code(hex(query)) + ' (OSC 701;? BEL) and accepts a nonempty ASCII locale token in a complete BEL- or ST-terminated frame. The terminal path added the probe’s DA1 sentinel. A second, independently fenced write of the same OSC supplied the isolated bytes for the Termless callback replay. XTVERSION returned the App’s version before and after the series. The retained exact-query witness also recorded completed silence for these OSC bytes. [Earlier witness](../2026-11-05-query-observations.md)', '',
        'For the setter, macOS ' + code('locale charmap') + ' verified both ' + code('en_US.UTF-8') + ' and ' + code(alternate)
            + '. System ' + code('iconv') + ' independently decoded the exact specimen to ' + code(decoding.before) + ' under UTF-8 and '
            + code(decoding.alternateCells) + ' under ISO-8859-1. In the disposable pane, ' + code('ESC % @')
            + ' selected the existing Latin-1 decoder. The exact original bytes then produced ' + code(decoding.alternateCells)
            + ' in the App’s stored cells. ' + code('RIS') + ' restored automatic coding before the OSC trials. Separate fenced writes of the same specimen populated the before, after and restoration rows. The setter and restore requests each completed their own fence. [Coding selector](https://github.com/benyblack/ntilde/blob/'
            + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.cs#L809) · [Reset](https://github.com/benyblack/ntilde/blob/'
            + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.Reset.cs#L50)', '',
        'The final specimen decoded as ' + code(decoding.restored) + ' after the UTF-8 restore request. The reset advanced the empty history’s generation from '
            + decoding.historyGeneration.initial + ' to ' + decoding.historyGeneration.afterControlReset
            + ', which stayed stable through the remaining stages. The grid, other pane metadata and original tty modes matched their initial values after leaving the alternate screen. The worker, private fixture and App were cleaned up before the desktop lease was released. The observed policy consumes OSC 701 silently and keeps the original decoding. [OSC dispatch](https://github.com/benyblack/ntilde/blob/'
            + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.Osc.cs#L45) · [UTF-8 decoder](https://github.com/benyblack/ntilde/blob/'
            + measurement.appRevision + '/src/Ntilde.VT/AnsiParser.OutputBytes.cs#L67)', '',
        '## Reproduce', '',
        'Run ' + code(measurement.runId) + ' used App ' + code(measurement.appRevision) + ' and collector ' + code(measurement.scriptsRevision)
            + ' on ' + measurement.platform + '. The retained archive includes request bytes, reply bytes, nonce fences, App snapshots, independent decode controls and cleanup proof. [Owned archive](owned-run.zip) · [Machine-readable result](report.json)', '',
        ...report.attempts.map(attempt => '- ' + attempt.disposition + ' [Earlier archive](' + attempt.file + ')'), '',
        'From the repository root with Node 24 and Python 3, rederive the retained qualification offline.', '',
        '~~~sh', 'node scripts/terminfo/osc701-publication.mjs --check', '~~~', '',
        'For a fresh desktop run, build the selected App revision into a private sidecar and use a checkout with the OSC 701 scope. The owned runner acquires the shared desktop lock before any App launch.', '',
        '~~~sh',
        'scripts/build.sh publish src/Ntilde.App -c Release -r osx-arm64 --self-contained false -p:PublishAot=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:SkipCliShim=true -o /absolute/private/sidecar',
        'node scripts/terminfo-owned.mjs --executable /absolute/private/sidecar/Ntilde --app-version ' + measurement.version + ' --scope osc701-locale',
        '~~~', '',
    ].join('\n');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    const mode = process.argv[2];
    assert.ok(process.argv.length === 3 && ['--check', '--write'].includes(mode));
    const { summary, report } = await buildPublication();
    const json = value => JSON.stringify(value, null, 2) + '\n';
    writePublicationFiles(publication, { 'summary.json': json(summary), 'report.json': json(report),
        'report.md': render(report) }, mode === '--check', assert.ok);
}
