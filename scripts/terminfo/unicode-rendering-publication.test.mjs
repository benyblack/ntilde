import assert from 'node:assert/strict';
import { copyFileSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { combining, emoji } from './unicode-rendering-contracts.mjs';
import { deriveRun } from './unicode-rendering-owned.mjs';
import { gradePixels } from './unicode-rendering-pixels.mjs';
import { buildPublication, publication, renderReport, withRenderingArchive } from './unicode-rendering-publication.mjs';
import { readJson } from './unicode-publication-inputs.mjs';

test('the two rendered fixtures and all eight unchanged predecessor verdicts rederive', () => {
    const report = buildPublication();
    assert.deepEqual(report, readJson(publication, 'report.json'));
    assert.equal(renderReport(report), readFileSync(join(publication, 'report.md'), 'utf8').replaceAll('\r\n', '\n'));
    assert.equal(Object.keys(report.predecessorVerdicts).length, 8);
    assert.ok(Object.values(report.predecessorVerdicts).every(row => row.pinnedPty === 'supported' && row.storedCellEffect === 'supported'));
    const { baseline, fixed } = report.runs;
    assert.equal(baseline.outcomes[combining.id].outcome, 'unsupported');
    assert.equal(baseline.outcomes[combining.id].changedPixelsOutsideCell, 25);
    assert.equal(baseline.outcomes[emoji.id].outcome, 'inconclusive');
    assert.equal(baseline.fallback.joined[0].family, 'Helvetica');
    assert.deepEqual(Object.keys(fixed.outcomes), [combining.id, emoji.id]);
    assert.ok(Object.values(fixed.outcomes).every(row => row.outcome === 'supported'));
    assert.equal(fixed.outcomes[combining.id].changedPixelsOutsideCell, 0);
    assert.equal(fixed.outcomes[emoji.id].changedPixelsOutsideCells, 0);
});

test('PNG substitution fails the retained frame binding', () => {
    withRenderingArchive(directory => {
        const root = join(directory, 'fixed');
        const pixels = join(root, 'unicode-pixels');
        copyFileSync(join(pixels, 'frame-004.png'), join(pixels, 'frame-006.png'));
        assert.throws(() => deriveRun(root), /Invalid or changed controlled pixel capture/);
    });
});

test('wrong fallback and unreliable repeat do not yield an emoji verdict', () => {
    withRenderingArchive(directory => {
        const oracle = readJson(publication, 'oracle.json');
        const { views } = deriveRun(join(directory, 'fixed'));
        const fallback = views.targets.details.font.fallbackRuns[0];
        const original = fallback.tables.morx;
        fallback.tables.morx = '0'.repeat(64);
        const wrongFont = gradePixels(views, oracle);
        assert.equal(wrongFont[combining.id].outcome, 'supported');
        assert.equal(wrongFont[emoji.id].outcome, 'inconclusive');
        fallback.tables.morx = original;
        const repeated = views['targets-repeat'].image;
        // A differing pixel in the emoji cells preserves the accent row's independent pair.
        const { x, y } = gradePixels(views, oracle)[emoji.id].cell;
        repeated.pixels[(y * repeated.width + x) * 4] ^= 1;
        const unstable = gradePixels(views, oracle);
        assert.equal(unstable[combining.id].outcome, 'supported');
        assert.equal(unstable[emoji.id].outcome, 'inconclusive');
    });
});
