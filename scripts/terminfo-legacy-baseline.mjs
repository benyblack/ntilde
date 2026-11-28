#!/usr/bin/env node
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { gunzipSync } from 'node:zlib';
import { upstreamBundleSha256, upstreamReceipt } from './terminfo/collector.mjs';
import { benchmarkSuites, defaultQaRoot, effectVerdictOf, evidenceDigest, loadPublication, pinnedVerdictOf,
    readText, rederive, verdicts } from './terminfo/qualification-inventory.mjs';
import { extractOwnedArchive } from './terminfo-core-results.mjs';

const publication = '2026-11-28-legacy';
const manifestSha256 = '8545c79d60b5bd426cc4f31dec4b6268dad58fdb20e58efc16deb55aecf48d3f';
const checksumId = 'editing.decrqcra';
const scrollSpeedId = 'modes.decsscls';
const queryRequests = {
    [checksumId]: '1b5b313b313b313b313b313b312a79',
    'extensions.osc701-locale': '1b5d3730313b3f07',
    'extensions.osc702-version': '1b5d37303207',
};
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const json = value => JSON.stringify(value, null, 2) + '\n';

function requireLegacy(condition, reason) {
    if (!condition) throw new Error('Legacy baseline: ' + reason);
}

function pinnedBytes(path, sha256) {
    const bytes = readFileSync(path);
    requireLegacy(hash(bytes) === sha256, 'evidence digest mismatch for ' + path);
    return bytes;
}

function readArchive(root, pin, read) {
    const scratch = mkdtempSync(join(tmpdir(), 'ntilde-legacy-'));
    try {
        extractOwnedArchive(root, { archives: { 'owned-run.zip': pin.sha256 } }, scratch, join(root, pin.path));
        return read(scratch);
    } finally {
        rmSync(scratch, { recursive: true, force: true });
    }
}

export function validateMembership(rows, upstream, snapshot) {
    requireLegacy(snapshot.schemaVersion === 1 && snapshot.source === upstream.source
        && snapshot.retrievedOn === upstream.retrievedOn && rows.length === upstream.rowCount, 'live membership source differs');
    const expected = rows.map(({ name, path }) => ({ name, path }));
    for (const name of ['Terminal Applications', 'Headless Backends']) {
        requireLegacy(isDeepStrictEqual(snapshot.tables[name], expected), 'live membership differs for ' + name);
    }
}

export function validateRows(rows, catalogue) {
    const legacy = Object.entries(catalogue).filter(([, item]) => item?.baseline === 'legacy');
    const byId = new Map(legacy);
    requireLegacy(rows.length === 17 && byId.size === 17, 'expected 17 Legacy rows');
    requireLegacy(new Set(rows.map(row => row.id)).size === 17 && new Set(rows.map(row => row.path)).size === 17,
        'duplicate Legacy ID or public row link');
    for (const row of rows) {
        const item = byId.get(row.id);
        requireLegacy(item && row.path === '/' + row.id.split('.')[0] + '/' + item.slug && row.name === item.name,
            'public row link/name does not map to ' + row.id);
    }
}

function loadCollector(root, pin) {
    const bundle = gunzipSync(readFileSync(join(root, pin.bundlePath)));
    requireLegacy(hash(bundle) === pin.bundleSha256 && pin.bundleSha256 === upstreamBundleSha256
        && pin.collectorRevision === upstreamReceipt.collectorRevision && pin.probeHash === upstreamReceipt.probeHash,
    'collector pin differs');
    // The exact frozen bundle embeds these JSON ID arrays in its suite manifest. Read them as data.
    const registrations = /manifest: \{ probeHash: "([^"]+)".*?probes: \{ app: (\[[^\n]*?\]), headless: (\[[^\n]*?\]), mux: (\[[^\n]*?\]) \} \}, collectorRevision: "([^"]+)"/.exec(bundle.toString('utf8'));
    requireLegacy(registrations?.[1] === pin.probeHash && registrations[5] === pin.collectorRevision, 'collector registration differs');
    return { app: new Set(JSON.parse(registrations[2])), headless: new Set(JSON.parse(registrations[3])) };
}

export function verifySuite(root, suite, pin) {
    requireLegacy(pin.publication === suite.dir + '/' && pin.doc === suite.doc, 'suite publication mismatch for ' + suite.suite);
    requireLegacy(isDeepStrictEqual(evidenceDigest(root, suite), pin.evidence), 'evidence digest mismatch for ' + suite.suite);
    if (pin.archiveSha256) pinnedBytes(join(root, suite.dir, 'owned-run.zip'), pin.archiveSha256);
}

function requireRederivation(suite) {
    const result = rederive(suite);
    requireLegacy(result.status === 'passed', result.command + ' failed\n' + result.output);
}

function verifiedSuites(root, pins, replay) {
    const sources = new Map();
    for (const [name, pin] of Object.entries(pins)) {
        const suite = benchmarkSuites.find(item => item.suite === name);
        requireLegacy(suite, 'unknown retained suite ' + name);
        verifySuite(root, suite, pin);
        if (replay) requireRederivation(suite);
        const { summary, report } = loadPublication(root, suite);
        const identity = {
            runId: report.runId,
            measuredAt: summary.measuredAt ?? summary.context.startedAt,
            appRevision: summary.appRevision,
            scriptsRevision: summary.scriptsRevision,
            appVersion: summary.context.appVersion,
            appVersionSource: summary.context.appVersionSource,
            initialSettingsSha256: summary.context.initialSettingsSha256,
            receiptSchema: summary.receipt.schemaVersion,
        };
        sources.set(name, { cases: report.cases, summary, identity, rederive: 'node --test scripts/terminfo/' + suite.test });
    }
    return sources;
}

function verifiedQueries(root, inputs, replay) {
    const report = JSON.parse(pinnedBytes(join(root, inputs.queries.path), inputs.queries.sha256));
    return readArchive(root, inputs.queryArchive, scratch => {
        if (replay) requireRederivation({ test: 'query-publication.test.mjs' });
        const settings = pinnedBytes(join(scratch, 'initial-settings.json'), report.context.initialSettingsSha256);
        const witnesses = {};
        for (const [caseId, commandHex] of Object.entries(queryRequests)) {
            const id = 'q07.' + caseId;
            const witness = exactCase(report.queryReport.observations, id, 'id');
            const action = exactCase(report.queryReport.actions, id, 'id');
            requireLegacy(witness.featureId === caseId && witness.observedEvidence === 'silence' && witness.contractMatched
                && witness.receivedHex === '' && action.commandHex === commandHex, 'query witness mismatch for ' + caseId);
            witnesses[caseId] = { id, commandHex, observedEvidence: witness.observedEvidence };
        }
        return {
            runId: report.ownedRunId, appRevision: report.appBuildSource, scriptsRevision: report.adapterSource,
            measuredAt: report.context.startedAt, receiptSchema: report.receipt.schemaVersion,
            initialSettingsSha256: report.context.initialSettingsSha256,
            checksumSettingInArchive: JSON.parse(settings).AllowRectangleChecksumReport ?? null,
            witnesses,
        };
    });
}

function exactCase(items, id, field) {
    const matches = items.filter(item => item[field] === id);
    requireLegacy(matches.length === 1, 'expected one retained case for ' + id);
    return matches[0];
}

function projectRow(row, stock, suites, queryWitness, { app, headless }) {
    const { id, ownedSuite } = row;
    const registered = app.has(id) || headless.has(id);
    requireLegacy(registered === (id !== scrollSpeedId) && Object.hasOwn(stock, id) === registered,
        'unexpected collector or stock membership for ' + id);
    const historicalStock = stock[id] ?? null;
    requireLegacy(historicalStock === null || verdicts.includes(historicalStock), 'invalid historical stock grade for ' + id);
    const item = ownedSuite ? exactCase(suites.get(ownedSuite).cases, id, 'caseId') : null;
    const pinnedVerdict = item ? pinnedVerdictOf(item) : 'inconclusive';
    const effect = item ? effectVerdictOf(item) : 'inconclusive';
    const pinned = item?.pinned;
    const pinnedPaths = {
        terminal: pinned?.terminal?.observation?.outcome ?? null,
        termlessReplay: pinned?.termlessReplay?.observation?.outcome ?? pinned?.termless?.observation?.outcome
            ?? (pinned && !pinned.terminal ? pinnedVerdict : null),
    };
    const result = { ...row, historicalStock, pinnedRegistration: { app: app.has(id), headless: headless.has(id) },
        pinnedVerdict, pinnedPaths, ownedDefault: effect, queryWitness: queryWitness ?? null };
    if (item?.rectangleExperiment) {
        result.rectangleExperiment = { selection: 'CSI 2 * x', pinnedReplay: item.rectangleExperiment.outcome,
            basis: 'Labeled experiment after explicit DECSACE selection.' };
    }
    if (id === checksumId) {
        const { summary } = suites.get(ownedSuite);
        const stockOptIn = summary.stockCollector.probes[id].outcome;
        requireLegacy(queryWitness?.observedEvidence === 'silence' && summary.queryWitness.featureId === id
            && summary.queryWitness.observedEvidence === 'positive-reply' && summary.queryWitness.contractMatched
            && stockOptIn === 'supported', 'checksum setting witnesses differ');
        result.pinnedVerdict = 'inconclusive';
        result.pinnedPaths = { terminal: null, termlessReplay: null };
        result.ownedDefault = 'unsupported';
        result.defaultBasis = 'Off-by-default App setting and parser gate, corroborated by historical exact-query silence.';
        result.optIn = { setting: 'AllowRectangleChecksumReport', value: true, scope: 'direct-local pane',
            pinnedVerdict, pinnedPaths, ownedEffect: effect, separatelyMeasuredStock: stockOptIn,
            stockRunId: summary.stockCollectorRunId, ownedWitnessReplyHex: summary.queryWitness.receivedHex };
    }
    return result;
}

function totals(rows, key) {
    return Object.fromEntries(verdicts.map(verdict => [verdict, rows.filter(row => (row[key] ?? 'ungraded') === verdict).length]));
}

export function buildLegacyReport({ replay = false } = {}) {
    const root = defaultQaRoot;
    const manifest = JSON.parse(pinnedBytes(join(root, publication, 'requirements-v1.json'), manifestSha256));
    const { inputs, collector, upstream, inventory } = manifest;
    const snapshot = JSON.parse(pinnedBytes(join(root, publication, upstream.snapshot.path), upstream.snapshot.sha256));
    validateMembership(manifest.rows, upstream, snapshot);
    const catalogue = readArchive(root, inputs.catalogue, scratch => JSON.parse(readFileSync(join(scratch, 'features.json'))));
    validateRows(manifest.rows, catalogue);
    const registrations = loadCollector(root, collector);
    const stock = JSON.parse(pinnedBytes(join(root, inputs.stock.path), inputs.stock.sha256));
    requireLegacy(stock.source.probeHash === collector.probeHash && stock.source.pinnedBundleSha256 === collector.bundleSha256,
        'historical stock collector differs');
    const suites = verifiedSuites(root, manifest.suites, replay);
    const queries = verifiedQueries(root, inputs, replay);
    const rows = manifest.rows.map(row => projectRow(row, stock.outcomes, suites, queries.witnesses[row.id], registrations));
    return {
        schemaVersion: 1, baseline: 'legacy', upstream, manifestSha256, inventory, collector, inputs,
        historicalStockRun: { runId: stock.source.stockCollectorRunId, measuredAt: stock.source.measuredAt, identity: stock.source.identity,
            suiteComplete: stock.source.suiteComplete, collectorRevision: stock.source.collectorSourceRevision,
            rawSha256: stock.source.rawSha256, fullRunCounts: stock.counts },
        ownedSources: Object.fromEntries([...suites].map(([id, source]) => [id, { ...manifest.suites[id], ...source.identity, rederive: source.rederive }])),
        querySource: queries,
        totals: { denominator: rows.length, historicalStock: totals(rows, 'historicalStock'),
            historicalStockUngraded: rows.filter(row => row.historicalStock === null).length,
            pinnedDefault: totals(rows, 'pinnedVerdict'), ownedDefault: totals(rows, 'ownedDefault'),
            ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned') },
        rows,
    };
}

export function renderLegacy(report) {
    const display = key => {
        const { supported, unsupported, inconclusive } = report.totals[key];
        return `${supported} supported / ${unsupported} unsupported / ${inconclusive} inconclusive`;
    };
    const origin = 'https://terminfo.dev';
    const ref = report.inventory.revision;
    const revisionLink = 'https://github.com/benyblack/ntilde/blob/' + ref + '/';
    return [
        '# Legacy baseline evidence in Ntilde', '',
        `Both tables on the [Legacy baseline page](${report.upstream.source}) listed the same ${report.totals.denominator} rows on ${report.upstream.retrievedOn}. The [captured membership](upstream-membership.json) preserves both lists. The [frozen manifest](requirements-v1.json) crosswalks the live links to the archived catalogue and \`${report.collector.package}\` (probe hash \`${report.collector.probeHash}\`). DECSSCLS appears in the catalogue and both tables. The pinned collector has no registration for it.`,
        `The [qualification inventory](${revisionLink}docs/qa/terminfo/${report.inventory.path}) at \`${ref}\` supplies the selected suite digests. The [machine-readable report](report.json) records the retained run IDs, App and scripts revisions, receipt versions, and settings digests.`, '',
        '## Results', '',
        'Every line below has a denominator of 17. The owned column grades the named bounded effects on the retained direct-local macOS App runs. “Default” refers to the feature gate. The runs use their own receipt-bound settings. This publication reuses those runs and adds zero benchmark inventory claims.', '',
        `- **Owned effects with default feature gates** — ${display('ownedDefault')}.`,
        `- **Owned effects with checksum opt-in** — ${display('ownedWithChecksumOptIn')}. Only DECRQCRA changes. This combines evidence across runs.`,
        `- **Primary pinned verdicts with default feature gates** — ${display('pinnedDefault')}. The supplemental OSC 720 Termless-shaped replay appears in the row notes.`,
        `- **Historical stock** — ${display('historicalStock')} / ${report.totals.historicalStockUngraded} ungraded (DECSSCLS).`, '',
        '| Public row | Exact ID | Historical stock | Primary pinned (default gate) | Owned effect (default gate) | Evidence and limits |',
        '| --- | --- | --- | --- | --- | --- |',
        ...report.rows.map(row => {
            let evidence = '';
            if (row.ownedSuite) evidence = ` [Qualification](../${report.ownedSources[row.ownedSuite].doc}).`;
            else if (row.queryWitness) evidence = ' [Exact query witness](../2026-11-05-query-observations.md).';
            return `| [${row.control}](${origin}${row.path}) | \`${row.id}\` | ${row.historicalStock ?? 'ungraded'} | ${row.pinnedVerdict} | ${row.ownedDefault} | ${row.note}${evidence} |`;
        }), '',
        '## Checksum settings and scope', '',
        `The [App default](${revisionLink}src/Ntilde.App/Shell/TerminalSettings.cs#L96) and [parser gate](${revisionLink}src/Ntilde.VT/AnsiParser.RectangleChecksum.cs#L24) disable replies by default. The [earlier exact query](../2026-11-05-query-observations.md) retained ordered silence for the same request on its own measured App revision. The opt-in run measured framed replies and arithmetic with the setting enabled. Its separate stock run also scored DECRQCRA supported. The opt-in measurement covers the direct-local path. The [App session wiring](${revisionLink}src/Ntilde.App/Controls/TerminalPane.Session.cs#L251) leaves the gate disabled for mux-backed panes.`,
        'The bounded results carry the original observer limits. Stored cells establish rectangle editing and extent effects. DECSCLM covers processing time and stored state. OSC 776 covers the documented parameterized reply. Platform and observer details are in the linked qualifications. Frozen stock and common-harness scores retain their original basis.', '',
        '## Reproduce', '',
        'Run from the repository root with Node 24 and Python 3. The command verifies the frozen inputs and selected evidence digests and re-creates both views for comparison. Add `--rederive` to also run the original publication validators over the retained observations. Both modes work offline.', '',
        '```sh', 'node scripts/terminfo-legacy-baseline.mjs --check', '```', '',
    ].join('\n');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const [mode, ...extra] = process.argv.slice(2);
    requireLegacy(['--check', '--write'].includes(mode) && (extra.length === 0 || (extra.length === 1 && extra[0] === '--rederive')),
        'use (--check | --write) [--rederive]');
    const report = buildLegacyReport({ replay: extra.includes('--rederive') });
    for (const [file, derived] of [['report.json', json(report)], ['report.md', renderLegacy(report)]]) {
        const path = join(defaultQaRoot, publication, file);
        if (mode === '--check') requireLegacy(readText(path) === derived, file + ' does not rederive');
        else writeFileSync(path, derived);
    }
    console.log('Legacy report verified for ' + report.rows.length + ' rows.');
}
