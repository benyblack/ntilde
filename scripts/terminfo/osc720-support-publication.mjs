import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { extractOwnedArchive } from '../terminfo-core-results.mjs';
import { osc720CaseIds, osc720ContractsVersion, osc720SuiteId } from './osc720-contracts.mjs';
import { buildOsc720Report } from './osc720-grading.mjs';
import { osc720Publication } from './osc720-publication.mjs';
import { completeOwnedReceipt } from './receipt.mjs';

export const suiteId = osc720SuiteId;
export const contractsVersion = osc720ContractsVersion;
export const caseIds = osc720CaseIds;
const directory = fileURLToPath(new URL('../../docs/qa/terminfo/2026-12-01-osc720-support/', import.meta.url));
const canonical = value => JSON.stringify(value, null, 2) + '\n';

/** Rebuild the parent verdict and cleanup receipt before projecting the new publication. */
export function buildOsc720SupportPublication(root = directory) {
    const manifest = JSON.parse(readFileSync(join(root, 'manifest.json'), 'utf8'));
    assert.equal(manifest.schemaVersion, 1);
    for (const revision of [manifest.appRevision, manifest.scriptsRevision]) assert.match(revision, /^[a-f0-9]{40}$/);
    assert.match(manifest.archives['owned-run.zip'], /^[a-f0-9]{64}$/);
    const scratch = mkdtempSync(join(tmpdir(), 'ntilde-osc720-support-'));
    try {
        extractOwnedArchive(root, manifest, scratch, join(root, 'owned-run.zip'));
        const read = name => readFileSync(join(scratch, name), 'utf8');
        const context = JSON.parse(read('context.json'));
        assert.ok(context.appVersion.endsWith('+' + manifest.appRevision), 'The retained App version label differs');
        const original = JSON.parse(read('cell-receipt.json'));
        const { schemaVersion, ownershipProofSha256, contextSha256, rawSha256, fixtureRemoved, completedAt, ...evidence } = original;
        assert.equal(fixtureRemoved, true);
        assert.equal(evidence.runId, manifest.runId);
        const measured = JSON.parse(read('ovu-observations.json'));
        const frames = read('ovu-snapshots.jsonl').trim().split('\n').map(line => JSON.parse(line));
        const rebuilt = buildOsc720Report(frames, JSON.parse(read('ovu-run.json')), manifest.runId, measured.adapter);
        assert.deepEqual(rebuilt, measured);
        rmSync(join(scratch, 'cell-receipt.json'));
        const receipt = completeOwnedReceipt(scratch, join(scratch, 'removed-fixture'), evidence);
        assert.deepEqual({ ...receipt, completedAt }, original);
        const publication = osc720Publication(scratch, manifest);
        publication.summary.receipt = original;
        const [item] = publication.report.cases;
        assert.equal(item.caseId, caseIds[0]);
        assert.equal(item.effectContract.outcome, 'supported');
        assert.equal(item.effectContract.controlsHeld, true);
        assert.equal(item.pinned.qualifiedOutcome, 'inconclusive');
        assert.equal(item.pinned.termlessReplay.observation.outcome, 'unsupported');
        assert.equal(item.stock.outcome, 'inconclusive');
        return publication;
    } finally {
        rmSync(scratch, { recursive: true, force: true });
    }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const [mode] = process.argv.slice(2);
    assert.ok(mode === '--check' || mode === '--write', 'Use --check or --write');
    const publication = buildOsc720SupportPublication();
    for (const [name, value] of Object.entries(publication)) {
        const path = join(directory, name + '.json');
        if (mode === '--check') assert.equal(readFileSync(path, 'utf8').replaceAll('\r\n', '\n'), canonical(value), name + ' differs');
        else writeFileSync(path, canonical(value));
    }
}
