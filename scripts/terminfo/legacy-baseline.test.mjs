import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { validateMembership, validateRows, verifySuite } from '../terminfo-legacy-baseline.mjs';
import { benchmarkSuites, defaultQaRoot } from './qualification-inventory.mjs';

const publication = join(defaultQaRoot, '2026-11-28-legacy');
const manifest = JSON.parse(readFileSync(join(publication, 'requirements-v1.json')));
const report = JSON.parse(readFileSync(join(publication, 'report.json')));

test('both frozen Legacy views rederive from the verified publications', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check'], { stdio: 'pipe' });
    assert.equal(report.totals.denominator, 17);
    assert.deepEqual(report.totals.historicalStock, { supported: 0, unsupported: 0, inconclusive: 16 });
    assert.equal(report.totals.historicalStockUngraded, 1);
    assert.deepEqual(report.totals.ownedDefault, { supported: 8, unsupported: 4, inconclusive: 5 });
    assert.deepEqual(report.totals.ownedWithChecksumOptIn, { supported: 9, unsupported: 3, inconclusive: 5 });
    const checksum = report.rows.find(row => row.id === 'editing.decrqcra');
    assert.equal(checksum.historicalStock, 'inconclusive');
    assert.equal(checksum.pinnedVerdict, 'inconclusive');
    assert.equal(checksum.ownedDefault, 'unsupported');
    assert.equal(checksum.optIn.pinnedVerdict, 'supported');
    assert.equal(checksum.optIn.ownedEffect, 'supported');
    assert.equal(checksum.optIn.separatelyMeasuredStock, 'supported');
    for (const id of ['editing.deccara', 'editing.decrara']) {
        const row = report.rows.find(item => item.id === id);
        assert.equal(row.pinnedVerdict, 'inconclusive');
        assert.equal(row.rectangleExperiment.pinnedReplay, 'supported');
    }
    const scroll = report.rows.find(row => row.id === 'extensions.osc720-scroll-up');
    assert.deepEqual(scroll.pinnedPaths, { terminal: 'inconclusive', termlessReplay: 'unsupported' });
    const speed = report.rows.find(row => row.id === 'modes.decsscls');
    assert.deepEqual(speed.pinnedRegistration, { app: false, headless: false });
    assert.equal(speed.historicalStock, null);
});

test('Legacy v2 changes only OSC 702 and derives both one-row owned deltas', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v2'], { stdio: 'pipe' });
    const next = JSON.parse(readFileSync(join(publication, 'report-v2.json')));
    const id = 'extensions.osc702-version';
    assert.equal(next.totals.denominator, 17);
    assert.deepEqual(next.rows.filter(row => row.id !== id), report.rows.filter(row => row.id !== id));
    assert.equal(next.rows.find(row => row.id === id).ownedDefault, 'supported');
    const moved = { supported: 1, unsupported: 0, inconclusive: -1 };
    const none = { supported: 0, unsupported: 0, inconclusive: 0 };
    assert.deepEqual(next.assessment.changes, {
        pinnedDefault: none, ownedDefault: moved, ownedWithChecksumOptIn: moved, historicalStock: none,
    });
});

test('the public crosswalk refuses missing, duplicate and swapped mappings', () => {
    const { rows } = manifest;
    const catalogue = Object.fromEntries(rows.map(row => [row.id, {
        name: row.name, slug: row.path.split('/').at(-1), baseline: 'legacy',
    }]));
    validateRows(rows, catalogue);
    assert.throws(() => validateRows(rows.slice(1), catalogue), /expected 17/);
    assert.throws(() => validateRows([rows[1], ...rows.slice(1)], catalogue), /duplicate/);
    const swapped = structuredClone(rows);
    [swapped[0].id, swapped[1].id] = [swapped[1].id, swapped[0].id];
    assert.throws(() => validateRows(swapped, catalogue), /does not map/);
});

test('the live membership check verifies both tables and preserves their order', () => {
    const { rows, upstream } = manifest;
    const snapshot = JSON.parse(readFileSync(join(publication, upstream.snapshot.path)));
    validateMembership(rows, upstream, snapshot);
    const reordered = structuredClone(snapshot);
    reordered.tables['Headless Backends'].reverse();
    assert.throws(() => validateMembership(rows, upstream, reordered), /live membership differs for Headless Backends/);
    snapshot.tables['Terminal Applications'].pop();
    assert.throws(() => validateMembership(rows, upstream, snapshot), /live membership differs for Terminal Applications/);
});

test('the derivation refuses modified or missing retained evidence', () => {
    const suite = benchmarkSuites.find(item => item.suite === 'rect-edit');
    const pin = manifest.suites[suite.suite];
    const root = mkdtempSync(join(tmpdir(), 'ntilde-legacy-test-'));
    try {
        cpSync(join(defaultQaRoot, suite.dir), join(root, suite.dir), { recursive: true });
        verifySuite(root, suite, pin);
        const specimen = join(root, suite.dir, 'case-editing.decfra.json');
        const original = readFileSync(specimen, 'utf8');
        const tampered = original.replace('"supported"', '"unsupported"');
        assert.notEqual(tampered, original);
        writeFileSync(specimen, tampered);
        assert.throws(() => verifySuite(root, suite, pin), /evidence digest mismatch/);
        rmSync(specimen);
        assert.throws(() => verifySuite(root, suite, pin), /evidence digest mismatch/);
    } finally {
        rmSync(root, { recursive: true, force: true });
    }
});

test('Legacy v3 changes only the OSC 710 row and preserves frozen grades', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v3'], { stdio: 'pipe' });
    const refreshed = JSON.parse(readFileSync(join(publication, 'report-v3.json')));
    const previous = JSON.parse(readFileSync(join(publication, 'report-v2.json')));
    const id = 'extensions.osc710-font-normal';
    assert.deepEqual(refreshed.rows.filter(row => row.id !== id), previous.rows.filter(row => row.id !== id));
    const row = refreshed.rows.find(item => item.id === id);
    assert.deepEqual(row.pinnedPaths, { terminal: 'inconclusive', termlessReplay: null });
    assert.equal(row.historicalStock, 'inconclusive');
    assert.equal(row.ownedDefault, 'unsupported');
    assert.deepEqual(refreshed.totals, { ...previous.totals,
        ownedDefault: { supported: 9, unsupported: 5, inconclusive: 3 },
        ownedWithChecksumOptIn: { supported: 10, unsupported: 4, inconclusive: 3 } });
});

test('the audio reassessment preserves the other 16 rows and all stock grades', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v4'], { stdio: 'pipe' });
    const prior = JSON.parse(readFileSync(join(publication, 'report-v3.json')));
    const updated = JSON.parse(readFileSync(join(publication, 'report-v4.json')));
    const id = 'extensions.osc440-audio';
    assert.equal(updated.totals.denominator, prior.totals.denominator);
    assert.deepEqual(updated.rows.filter(row => row.id !== id), prior.rows.filter(row => row.id !== id));
    assert.deepEqual(updated.totals.historicalStock, prior.totals.historicalStock);
    assert.deepEqual(updated.totals.pinnedDefault, prior.totals.pinnedDefault);
    assert.deepEqual(updated.totals.ownedDefault, { supported: 9, unsupported: 6, inconclusive: 2 });
    assert.deepEqual(updated.totals.ownedWithChecksumOptIn, { supported: 10, unsupported: 5, inconclusive: 2 });
    const audio = updated.rows.find(row => row.id === id);
    assert.equal(audio.historicalStock, 'inconclusive');
    assert.deepEqual(audio.pinnedPaths, { terminal: 'inconclusive', termlessReplay: null });
    assert.equal(audio.ownedDefault, 'unsupported');
});

test('the locale reassessment preserves the frozen rows and publishes separate query and setter outcomes', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v5'], { stdio: 'pipe' });
    const prior = JSON.parse(readFileSync(join(publication, 'report-v4.json')));
    const updated = JSON.parse(readFileSync(join(publication, 'report-v5.json')));
    const id = 'extensions.osc701-locale';
    assert.deepEqual(updated.rows.filter(row => row.id !== id), prior.rows.filter(row => row.id !== id));
    assert.deepEqual(updated.totals, { ...prior.totals,
        ownedDefault: { supported: 9, unsupported: 7, inconclusive: 1 },
        ownedWithChecksumOptIn: { supported: 10, unsupported: 6, inconclusive: 1 } });
    const row = updated.rows.find(row => row.id === id);
    assert.equal(row.historicalStock, 'inconclusive');
    assert.equal(row.ownedDefault, 'unsupported');
    assert.deepEqual(row.pinnedPaths, { terminal: 'inconclusive', termlessReplay: 'inconclusive' });
    assert.deepEqual(row.queryWitness, prior.rows.find(row => row.id === id).queryWitness);
    assert.equal(row.reassessment.query.outcome, 'unsupported');
    assert.equal(row.reassessment.setter.outcome, 'unsupported');
});

test('the scroll presentation reassessment retains all other rows and the ungraded stock row', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v6'], { stdio: 'pipe' });
    const before = JSON.parse(readFileSync(join(publication, 'report-v5.json')));
    const after = JSON.parse(readFileSync(join(publication, 'report-v6.json')));
    const id = 'modes.decsscls', speed = after.rows.find(row => row.id === id);
    assert.deepEqual(after.rows.filter(row => row.id !== id), before.rows.filter(row => row.id !== id));
    assert.deepEqual(speed.pinnedRegistration, { app: false, headless: false });
    assert.deepEqual(speed.pinnedPaths, { terminal: null, termlessReplay: null });
    assert.equal(speed.historicalStock, null);
    assert.equal(speed.pinnedVerdict, 'inconclusive');
    assert.equal(speed.ownedDefault, 'unsupported');
    assert.deepEqual(after.totals, { ...before.totals,
        ownedDefault: { supported: 9, unsupported: 8, inconclusive: 0 },
        ownedWithChecksumOptIn: { supported: 10, unsupported: 7, inconclusive: 0 } });
});

test('the width-switch reassessment changes only the DECCOLM row and owned totals', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v7'], { stdio: 'pipe' });
    const before = JSON.parse(readFileSync(join(publication, 'report-v6.json')));
    const after = JSON.parse(readFileSync(join(publication, 'report-v7.json')));
    const id = 'modes.deccolm';
    const columnMode = after.rows.find(row => row.id === id);
    assert.deepEqual(after.rows.filter(row => row.id !== id), before.rows.filter(row => row.id !== id));
    assert.equal(columnMode.ownedDefault, 'supported');
    assert.equal(columnMode.pinnedVerdict, 'inconclusive');
    assert.deepEqual(columnMode.pinnedPaths, { terminal: 'supported', termlessReplay: 'inconclusive' });
    assert.deepEqual(after.totals, { ...before.totals,
        ownedDefault: { supported: 10, unsupported: 7, inconclusive: 0 },
        ownedWithChecksumOptIn: { supported: 11, unsupported: 6, inconclusive: 0 } });
});

test('the OSC 720 reassessment changes only its row and the owned totals', () => {
    const script = fileURLToPath(new URL('../terminfo-legacy-baseline.mjs', import.meta.url));
    execFileSync(process.execPath, [script, '--check', '--v8'], { stdio: 'pipe' });
    const before = JSON.parse(readFileSync(join(publication, 'report-v7.json')));
    const after = JSON.parse(readFileSync(join(publication, 'report-v8.json')));
    const id = 'extensions.osc720-scroll-up';
    const scrollUp = after.rows.find(row => row.id === id);
    assert.deepEqual(after.rows.filter(row => row.id !== id), before.rows.filter(row => row.id !== id));
    assert.equal(scrollUp.ownedDefault, 'supported');
    assert.equal(scrollUp.pinnedVerdict, 'inconclusive');
    assert.deepEqual(scrollUp.pinnedPaths, { terminal: 'inconclusive', termlessReplay: 'unsupported' });
    assert.deepEqual(after.totals, { ...before.totals,
        ownedDefault: { supported: 11, unsupported: 6, inconclusive: 0 },
        ownedWithChecksumOptIn: { supported: 12, unsupported: 5, inconclusive: 0 } });
});
