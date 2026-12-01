import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { buildOsc720SupportPublication } from './osc720-support-publication.mjs';

const directory = new URL('../../docs/qa/terminfo/2026-12-01-osc720-support/', import.meta.url);

test('the OSC 720 support publication rederives from the owned run', () => {
    const publication = buildOsc720SupportPublication();
    for (const [name, value] of Object.entries(publication))
        assert.deepEqual(value, JSON.parse(readFileSync(new URL(name + '.json', directory))));
    const [item] = publication.report.cases;
    assert.deepEqual(item.effectContract.protocolExperiments.map(row => [row.name, row.observed, row.passed]), [
        ['pinned-bare', 'none', true],
        ['count-zero', 'erase-saved', true],
        ['count-empty', 'erase-saved', true],
        ['count-3', 'view-up', true],
        ['count-3-st', 'view-up', true],
        ['count-clamped', 'view-up', true],
        ['count-2-from-scrolled', 'view-up', true],
    ]);
});
