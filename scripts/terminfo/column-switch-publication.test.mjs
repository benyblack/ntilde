import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import { buildColumnSwitchPublication, deriveColumnSwitch } from './legacy-comparison/column-switch-publication.mjs';
import { withArchive } from './legacy-comparison/publication.mjs';

const directory = new URL('../../docs/qa/terminfo/2026-11-29-deccolm-switching/', import.meta.url);

test('DECCOLM publication rederives from the owned run with distinct pinned verdicts', () => {
    const publication = buildColumnSwitchPublication();
    for (const [key, value] of Object.entries(publication))
        assert.deepEqual(value, JSON.parse(readFileSync(new URL(key + '.json', directory))));
    const { cases, observations } = publication.report;
    const item = cases[0];
    assert.deepEqual([item.pinned.termless.observation.outcome, item.pinned.terminal.observation.outcome,
        item.contractResult.outcome], ['inconclusive', 'supported', 'supported']);
    assert.deepEqual(observations.filter(x => ['baseline', 'off-set', 'off-reset', 'set', 'reset', 'blocked',
        'trusted-wide', 'off-wide-reset', 'trusted-restore'].includes(x.name))
        .map(x => [x.cursorClamp, x.paintedCols, x.pty[1]]),
    [[80, 80, 80], [80, 80, 80], [80, 80, 80], [132, 132, 132], [80, 80, 80], [80, 80, 80],
        [132, 132, 132], [132, 132, 132], [80, 80, 80]]);
});

test('foreign geometry, changed native captures, and failed cleanup cannot qualify', () => {
    withArchive(fileURLToPath(new URL('owned-run.zip', directory)), (raw, read) => {
        const changed = structuredClone(raw);
        changed.steps.find(x => x.name === 'set').before.id++;
        assert.throws(() => deriveColumnSwitch(changed, read), assert.AssertionError);
        assert.throws(() => deriveColumnSwitch(raw, name =>
            read(name === 'set-geometry.png' ? 'baseline-geometry.png' : name)), assert.AssertionError);
        const failedCleanup = structuredClone(raw);
        failedCleanup.cleanup.passed = false;
        assert.throws(() => deriveColumnSwitch(failedCleanup, read), assert.AssertionError);
    });
});
