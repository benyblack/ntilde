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
import { buildColumnSwitchPublication } from './terminfo/legacy-comparison/column-switch-publication.mjs';
import { buildPublication as buildDecssclsPublication } from './terminfo/decsscls-publication.mjs';
import { extractOwnedArchive } from './terminfo-core-results.mjs';
import { buildPublication as buildOsc440Publication } from './terminfo/osc-audio-publication.mjs';
import { buildPublication as buildOsc701Publication } from './terminfo/osc701-publication.mjs';
import { buildPublication as buildOsc702Publication } from './terminfo/osc702-publication.mjs';
import { buildPublication as buildOsc710Publication } from './terminfo/osc710-publication.mjs';
import { buildOsc720SupportPublication } from './terminfo/osc720-support-publication.mjs';

const publication = '2026-11-28-legacy';
const manifestSha256 = '8545c79d60b5bd426cc4f31dec4b6268dad58fdb20e58efc16deb55aecf48d3f';
const manifestV2Sha256 = '7cbbcefed7dca51f59b09c76ac7acbdf9e1265d0499b9716fda0441bc91be90c';
const manifestV3Sha256 = '555a0d839b4bce12460ea1bcfb4dc1bba7360b49536fb3e18afa672b3eeb930d';
const osc710Id = 'extensions.osc710-font-normal';
const osc702Id = 'extensions.osc702-version';
const manifestV4Sha256 = '3118fb8ca034b65de0af8e650e91b55f83bed160eed4f4fa37963252f1fc105d';
const osc440Id = 'extensions.osc440-audio';
const manifestV5Sha256 = '8085c3de45d64843466e3499fa393a5968ace82aa5eb4ea0adafca2a206f0122';
const osc701Id = 'extensions.osc701-locale';
const checksumId = 'editing.decrqcra';
const manifestV6Sha256 = '7ee016152bd284d5f88a3a4ef88c077d1c44b408dcc0b42602c3dd28546d8428';
const manifestV7Sha256 = '05db0fc5e5a3afa8e84fa7b3ad66389e7db24f0d7e2613a5fefa87b72b2e370f';
const manifestV8Sha256 = '7e737b5e631c41bb9d17b68d37b72b8262206f73482425348b29e3b44f1f29ef';
const columnModeId = 'modes.deccolm';
const scrollUpId = 'extensions.osc720-scroll-up';
const scrollSpeedId = 'modes.decsscls';
const queryRequests = {
    [checksumId]: '1b5b313b313b313b313b313b312a79',
    [osc701Id]: '1b5d3730313b3f07',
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

export async function buildLegacyReportV2(base) {
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v2.json'), manifestV2Sha256));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === 2 && manifest.reassessment.caseId === osc702Id
        && manifest.baseRequirements.sha256 === base.manifestSha256, 'v2 requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification } = await buildOsc702Publication();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), 'OSC 702 qualification differs');
    const item = exactCase(qualification.cases, osc702Id, 'caseId');
    const before = exactCase(base.rows, osc702Id, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(before.pinnedVerdict === pinnedVerdict && before.historicalStock === item.stock.historical
        && item.stock.fresh === null, 'OSC 702 pinned or stock scope differs');
    const replacement = { ...before, pinnedVerdict, ownedDefault,
        pinnedPaths: { terminal: item.pinned.terminal.observation.outcome, termlessReplay: pinnedVerdict },
        note: 'The bare BEL request completed with zero reply bytes. The explicit ;? request returned one Ntilde version frame with matching BEL or ST.',
        reassessment: { spellings: item.contractResult.spellings, measurement: qualification.measurement,
            qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === osc702Id ? replacement : row);
    const results = {
        ...base.totals, pinnedDefault: totals(rows, 'pinnedVerdict'), ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: 2, assessment: { requirementsSha256: manifestV2Sha256,
        previous: manifest.previousAssessment, caseId: osc702Id, changes }, totals: results, rows };
}

export async function buildLegacyReportV3(base) {
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v3.json'), manifestV3Sha256));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === 3 && manifest.reassessment.caseId === osc710Id
        && manifest.baseRequirements.sha256 === base.manifestSha256, 'v3 requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification } = await buildOsc710Publication();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), 'OSC 710 qualification differs');
    const item = exactCase(qualification.cases, osc710Id, 'caseId');
    const before = exactCase(base.rows, osc710Id, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(before.pinnedVerdict === pinnedVerdict && before.historicalStock === item.stock.historical
        && item.stock.fresh === null && item.pinned.termless === null, 'OSC 710 pinned or stock scope differs');
    const replacement = { ...before, pinnedVerdict, ownedDefault,
        pinnedPaths: { terminal: item.pinned.terminal.observation.outcome, termlessReplay: null },
        note: 'The BEL and ST queries completed with zero reply bytes. The named setter left the configured and resolved face unchanged. Settings selected Monaco in the same pane, then restored Menlo.',
        reassessment: { query: item.contractResult.query, setter: item.contractResult.setter,
            measurement: qualification.measurement, qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === osc710Id ? replacement : row);
    const results = {
        ...base.totals, pinnedDefault: totals(rows, 'pinnedVerdict'), ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: 3, assessment: { requirementsSha256: manifestV3Sha256,
        previous: manifest.previousAssessment, caseId: osc710Id, changes }, totals: results, rows };
}

export async function buildLegacyAudioReport(base) {
    const version = 4;
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v' + version + '.json'), manifestV4Sha256));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === version && manifest.reassessment.caseId === osc440Id
        && manifest.baseRequirements.sha256 === base.manifestSha256, 'audio reassessment requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification } = await buildOsc440Publication();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), 'OSC 440 qualification differs');
    const item = exactCase(qualification.cases, osc440Id, 'caseId');
    const before = exactCase(base.rows, osc440Id, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(before.pinnedVerdict === pinnedVerdict && before.historicalStock === item.stock.historical
        && item.stock.fresh === null, 'OSC 440 pinned or stock scope differs');
    const replacement = { ...before, pinnedVerdict, ownedDefault,
        pinnedPaths: { terminal: pinnedVerdict, termlessReplay: null },
        note: 'The exact bell.wav request completed its fence. The unfiltered output tap detected both playbacks of the same WAV. The baseline and the 10-second post-fence window were silent.',
        reassessment: { measurement: qualification.measurement, qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === osc440Id ? replacement : row);
    const results = {
        ...base.totals, pinnedDefault: totals(rows, 'pinnedVerdict'), ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: version, assessment: { requirementsSha256: manifestV4Sha256,
        previous: manifest.previousAssessment, caseId: osc440Id, changes }, totals: results, rows };
}

export async function buildLegacyLocaleReport(base) {
    const version = 5;
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v' + version + '.json'), manifestV5Sha256));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === version && manifest.reassessment.caseId === osc701Id
        && manifest.baseRequirements.sha256 === base.manifestSha256, 'locale reassessment requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification } = await buildOsc701Publication();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), 'OSC 701 qualification differs');
    const item = exactCase(qualification.cases, osc701Id, 'caseId');
    const before = exactCase(base.rows, osc701Id, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(before.pinnedVerdict === pinnedVerdict && before.historicalStock === item.stock.historical
        && item.stock.fresh === null, 'OSC 701 pinned or stock scope differs');
    const replacement = { ...before, pinnedVerdict, ownedDefault,
        pinnedPaths: { terminal: item.pinned.terminal.observation.outcome, termlessReplay: pinnedVerdict },
        note: 'Both OSC 701 queries completed with zero reply bytes. The ISO-8859-1 setter left the same specimen decoded as UTF-8. An independent control made the same pane decode the identical bytes as Latin-1 before reset.',
        reassessment: { query: item.contractResult.query, setter: item.contractResult.setter,
            measurement: qualification.measurement, qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === osc701Id ? replacement : row);
    const results = {
        ...base.totals, pinnedDefault: totals(rows, 'pinnedVerdict'), ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: version, assessment: { requirementsSha256: manifestV5Sha256,
        previous: manifest.previousAssessment, caseId: osc701Id, changes }, totals: results, rows };
}

export function buildLegacyScrollReport(base) {
    const version = 6;
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v' + version + '.json'), manifestV6Sha256));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === version && manifest.reassessment.caseId === scrollSpeedId
        && manifest.baseRequirements.sha256 === base.manifestSha256, 'scroll speed reassessment requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification } = buildDecssclsPublication();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), 'DECSSCLS qualification differs');
    const item = exactCase(qualification.cases, scrollSpeedId, 'caseId');
    const before = exactCase(base.rows, scrollSpeedId, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(before.pinnedVerdict === pinnedVerdict && before.historicalStock === null && item.stock.historical === null
        && item.stock.fresh === null && item.pinned.notTested?.reason === 'no-registration'
        && isDeepStrictEqual(before.pinnedRegistration, { app: false, headless: false })
        && isDeepStrictEqual(before.pinnedPaths, { terminal: null, termlessReplay: null }), 'DECSSCLS pinned or stock scope differs');
    const replacement = { ...before, ownedDefault,
        note: 'The VT510 smooth requests and explicit jump first showed all twelve rows together. Paced controls resolved 9 and 18 lines per second using the same native window frames.',
        reassessment: { measurement: qualification.measurement, qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === scrollSpeedId ? replacement : row);
    const results = {
        ...base.totals, ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: version, assessment: { requirementsSha256: manifestV6Sha256,
        previous: manifest.previousAssessment, caseId: scrollSpeedId, changes }, totals: results, rows };
}

function buildLatestLegacyAssessment(base, version, manifestSha, caseId, publicationResult, describe) {
    const directory = join(defaultQaRoot, publication);
    const manifest = JSON.parse(pinnedBytes(join(directory, 'requirements-v' + version + '.json'), manifestSha));
    const verify = pin => JSON.parse(pinnedBytes(join(directory, pin.path), pin.sha256));
    requireLegacy(manifest.schemaVersion === version && manifest.reassessment.caseId === caseId
        && manifest.baseRequirements.sha256 === base.manifestSha256, caseId + ' reassessment requirements differ');
    verify(manifest.baseRequirements);
    requireLegacy(isDeepStrictEqual(verify(manifest.previousAssessment), base), 'previous assessment differs');
    const { report: qualification, summary } = publicationResult();
    requireLegacy(isDeepStrictEqual(verify(manifest.reassessment.qualification), qualification), caseId + ' qualification differs');
    const item = exactCase(qualification.cases, caseId, 'caseId');
    const before = exactCase(base.rows, caseId, 'id');
    const pinnedVerdict = pinnedVerdictOf(item), ownedDefault = effectVerdictOf(item);
    requireLegacy(pinnedVerdict === before.pinnedVerdict && before.ownedDefault === 'unsupported' && ownedDefault === 'supported',
        caseId + ' default pinned or owned effect differs');
    const { measurement, ...description } = describe(item, qualification, summary);
    const replacement = { ...before, ownedDefault, ...description,
        reassessment: { measurement, qualification: manifest.reassessment.qualification, doc: manifest.reassessment.doc } };
    const rows = base.rows.map(row => row.id === caseId ? replacement : row);
    const results = {
        ...base.totals, ownedDefault: totals(rows, 'ownedDefault'),
        ownedWithChecksumOptIn: totals(rows.map(row => ({ owned: row.optIn?.ownedEffect ?? row.ownedDefault })), 'owned'),
    };
    const changes = Object.fromEntries(['pinnedDefault', 'ownedDefault', 'ownedWithChecksumOptIn', 'historicalStock'].map(key =>
        [key, Object.fromEntries(verdicts.map(verdict => [verdict, results[key][verdict] - base.totals[key][verdict]]))]));
    return { ...base, schemaVersion: version, assessment: { requirementsSha256: manifestSha,
        previous: manifest.previousAssessment, caseId, changes }, totals: results, rows };
}

export function buildLegacyColumnSwitchReport(base) {
    return buildLatestLegacyAssessment(base, 7, manifestV7Sha256, columnModeId, buildColumnSwitchPublication, (item, qualification) => ({
        pinnedPaths: { terminal: item.pinned.terminal.observation.outcome, termlessReplay: pinnedVerdictOf(item) },
        note: 'Child-sent mode 40 enabled both width transitions. The internal clamp, painted pane and PTY moved 80→132→80. The terminal query recognized mode 3. The primary Termless replay remained inconclusive.',
        measurement: qualification.measurement,
    }));
}

export function buildLegacyScrollUpReport(base) {
    return buildLatestLegacyAssessment(base, 8, manifestV8Sha256, scrollUpId, buildOsc720SupportPublication, (item, qualification, summary) => ({
        pinnedPaths: { terminal: item.pinned.terminal.observation.outcome, termlessReplay: item.pinned.termlessReplay.observation.outcome },
        note: 'Positive counts scroll toward older history and clamp at the oldest retained line. Zero and empty counts erase saved lines. The bare fixture leaves the viewport unchanged, as in rxvt-unicode.',
        measurement: { runId: qualification.runId, appRevision: summary.appRevision, scriptsRevision: summary.scriptsRevision,
            receiptSchemaVersion: summary.receipt.schemaVersion, settingsSha256: summary.context.initialSettingsSha256 },
    }));
}

export function renderLegacy(report) {
    const display = key => {
        const { supported, unsupported, inconclusive } = report.totals[key];
        return `${supported} supported / ${unsupported} unsupported / ${inconclusive} inconclusive`;
    };
    const version = report.schemaVersion;
    const v2 = version === 2, v3 = version === 3, v4 = version === 4, v5 = version === 5, v6 = version === 6, v7 = version === 7;
    const claimNotes = {
        1: 'This publication reuses those runs and adds zero benchmark inventory claims.',
        2: 'The OSC 702 qualification adds one owned claim and uses the existing benchmark ID.',
        3: 'The OSC 710 and OSC 702 qualifications each add one owned claim for an existing benchmark ID.',
        4: 'This assessment carries forward the OSC 702 and OSC 710 results and adds the OSC 440 playback result.',
        5: 'This assessment carries forward the OSC 702, OSC 710 and OSC 440 results and adds the independently graded OSC 701 query and setter.',
        6: 'This assessment adds the DECSSCLS window presentation result and carries forward the previous 16 rows.',
        7: 'This assessment updates DECCOLM. A child sends mode 40 as part of the width-switch protocol. The measured App uses its normal feature settings.',
        8: 'This assessment updates the direct-local OSC 720 viewport and saved-line effects. The measured App uses its normal viewport behavior.',
    };
    const versionSuffix = version > 1 ? '-v' + version : '';
    const origin = 'https://terminfo.dev';
    const ref = report.inventory.revision;
    const revisionLink = 'https://github.com/benyblack/ntilde/blob/' + ref + '/';
    return [
        '# Legacy baseline evidence in Ntilde' + (version > 1 ? ' (v' + version + ')' : ''), '',
        ...(version === 8 ? ['OSC 720 changes from unsupported to supported in both owned-effect columns. The primary pinned and historical stock totals stay at their v7 values. [Prior assessment](report-v7.md) · [Version 8 manifest](requirements-v8.json)', ''] : []),
        ...(v7 ? ['DECCOLM changes from unsupported to supported in both owned-effect columns. The primary pinned and historical stock totals stay at their v6 values. [Prior assessment](report-v6.md) · [Version 7 manifest](requirements-v7.json)', ''] : []),
        ...(v6 ? ['This assessment adds DECSSCLS to the 17 frozen requirements. [Prior assessment](report-v5.md) · [Version 6 manifest](requirements-v6.json)', ''] : []),
        ...(v5 ? ['This assessment adds OSC 701 to the 17 frozen requirements. [Prior assessment](report-v4.md) · [Version 5 manifest](requirements-v5.json)', ''] : []),
        ...(v4 ? ['This assessment adds OSC 440 to the 17 frozen requirements. [Prior assessment](report-v3.md) · [Version 4 manifest](requirements-v4.json)', ''] : []),
        ...(v3 ? ['This assessment adds OSC 710 to the same 17 frozen requirements and carries forward the OSC 702 qualification. [Prior assessment](report-v2.md) · [Version 3 manifest](requirements-v3.json)', ''] : []),
        ...(v2 ? ['This assessment updates OSC 702 using a new owned run against the same 17 frozen requirements. [Prior assessment](report.md) · [Version 2 manifest](requirements-v2.json)', ''] : []),
        `Both tables on the [Legacy baseline page](${report.upstream.source}) listed the same ${report.totals.denominator} rows on ${report.upstream.retrievedOn}. The [captured membership](upstream-membership.json) preserves both lists. The [frozen manifest](requirements-v1.json) crosswalks the live links to the archived catalogue and \`${report.collector.package}\` (probe hash \`${report.collector.probeHash}\`). DECSSCLS appears in the catalogue and both tables. The pinned collector has no registration for it.`,
        `The [qualification inventory](${revisionLink}docs/qa/terminfo/${report.inventory.path}) at \`${ref}\` supplies the selected suite digests. The [machine-readable report](report${versionSuffix}.json) records the retained run IDs, App and scripts revisions, receipt versions, and settings digests.`, '',
        '## Results', '',
        'Every line below has a denominator of 17. The owned column grades the named bounded effects on the retained direct-local macOS App runs. “Default” refers to the feature gate. The runs use their own receipt-bound settings. ' + claimNotes[version], '',
        `- **Owned effects with default feature gates** — ${display('ownedDefault')}.`,
        `- **Owned effects with checksum opt-in** — ${display('ownedWithChecksumOptIn')}. Only DECRQCRA changes. This combines evidence across runs.`,
        `- **Primary pinned verdicts with default feature gates** — ${display('pinnedDefault')}. The supplemental OSC 720 Termless-shaped replay appears in the row notes.`,
        `- **Historical stock** — ${display('historicalStock')} / ${report.totals.historicalStockUngraded} ungraded (DECSSCLS).`, '',
        ...(v3 ? ['From v2, OSC 710 moves from inconclusive to unsupported in both owned-effect columns. Each gains one unsupported and loses one inconclusive. Pinned and historical stock totals retain their prior values.', ''] : []),
        ...(v2 ? ['OSC 702 moves from inconclusive to supported in both owned-effect columns. Each gains one supported and loses one inconclusive. The pinned and historical stock totals have a zero delta.', ''] : []),
        '| Public row | Exact ID | Historical stock | Primary pinned (default gate) | Owned effect (default gate) | Evidence and limits |',
        '| --- | --- | --- | --- | --- | --- |',
        ...report.rows.map(row => {
            let evidence = '';
            if (row.reassessment) evidence = ` [Qualification](${row.reassessment.doc}).`;
            else if (row.ownedSuite) evidence = ` [Qualification](../${report.ownedSources[row.ownedSuite].doc}).`;
            else if (row.queryWitness) evidence = ' [Exact query witness](../2026-11-05-query-observations.md).';
            return `| [${row.control}](${origin}${row.path}) | \`${row.id}\` | ${row.historicalStock ?? 'ungraded'} | ${row.pinnedVerdict} | ${row.ownedDefault} | ${row.note}${evidence} |`;
        }), '',
        '## Checksum settings and scope', '',
        `The [App default](${revisionLink}src/Ntilde.App/Shell/TerminalSettings.cs#L96) and [parser gate](${revisionLink}src/Ntilde.VT/AnsiParser.RectangleChecksum.cs#L24) disable replies by default. The [earlier exact query](../2026-11-05-query-observations.md) retained ordered silence for the same request on its own measured App revision. The opt-in run measured framed replies and arithmetic with the setting enabled. Its separate stock run also scored DECRQCRA supported. The opt-in measurement covers the direct-local path. The [App session wiring](${revisionLink}src/Ntilde.App/Controls/TerminalPane.Session.cs#L251) leaves the gate disabled for mux-backed panes.`,
        'The bounded results carry the original observer limits. Stored cells establish rectangle editing and extent effects. DECSCLM covers processing time and stored state. OSC 776 covers the documented parameterized reply. Platform and observer details are in the linked qualifications. Frozen stock and common-harness scores retain their original basis.', '',
        '## Reproduce', '',
        'Run from the repository root with Node 24 and Python 3. The command verifies the frozen inputs and selected evidence digests and re-creates both views for comparison. Add `--rederive` to also run the original publication validators over the retained observations. Both modes work offline.', '',
        '```sh', 'node scripts/terminfo-legacy-baseline.mjs --check' + (version > 1 ? ' --v' + version : ''), '```', '',
    ].join('\n');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const [mode, ...extra] = process.argv.slice(2);
    const reassessments = new Map([
        ['--v2', buildLegacyReportV2], ['--v3', buildLegacyReportV3],
        ['--v4', buildLegacyAudioReport], ['--v5', buildLegacyLocaleReport], ['--v6', buildLegacyScrollReport], ['--v7', buildLegacyColumnSwitchReport],
        ['--v8', buildLegacyScrollUpReport],
    ]);
    const versions = extra.filter(arg => reassessments.has(arg));
    requireLegacy(['--check', '--write'].includes(mode) && extra.length === new Set(extra).size
        && versions.length <= 1 && extra.every(arg => reassessments.has(arg) || arg === '--rederive'),
    'use (--check | --write) [--v2 | --v3 | --v4 | --v5 | --v6 | --v7 | --v8] [--rederive]');
    let report = buildLegacyReport({ replay: extra.includes('--rederive') });
    if (versions.length) {
        for (const [version, reassess] of reassessments) {
            report = await reassess(report); // NOSONAR: each reassessment verifies its predecessor.
            if (version === versions[0]) break;
        }
    }
    const name = report.schemaVersion > 1 ? 'report-v' + report.schemaVersion : 'report';
    for (const [file, derived] of [[name + '.json', json(report)], [name + '.md', renderLegacy(report)]]) {
        const path = join(defaultQaRoot, publication, file);
        if (mode === '--check') requireLegacy(readText(path) === derived, file + ' does not rederive');
        else writeFileSync(path, derived);
    }
    console.log('Legacy report verified for ' + report.rows.length + ' rows.');
}
