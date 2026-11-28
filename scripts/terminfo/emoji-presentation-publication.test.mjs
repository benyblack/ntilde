import assert from 'node:assert/strict';
import { copyFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { specimens } from './emoji-presentation-contracts.mjs';
import { deriveRun } from './emoji-presentation-owned.mjs';
import { gradePixels } from './emoji-presentation-pixels.mjs';
import { buildPublication, withPresentationArchive } from './emoji-presentation-publication.mjs';

test('the published runs distinguish the two new verdicts and preserve Unicode predecessors', () => {
    const report = buildPublication();
    assert.equal(Object.keys(report.predecessorVerdicts).length, 8);
    assert.equal(Object.keys(report.predecessorPixelVerdicts).length, 2);
    const { baseline, fixed } = report.runs;
    assert.deepEqual(Object.values(baseline.outcomes).map(value => value.outcome), ['supported', 'inconclusive']);
    assert.deepEqual(Object.values(fixed.outcomes).map(value => value.outcome), ['supported', 'supported']);
    assert.equal(fixed.specimens.bare.presentation, 'text');
    assert.equal(fixed.specimens.vs15.presentation, 'text');
    assert.equal(fixed.specimens.vs16.presentation, 'emoji');
    assert.ok(Object.values(fixed.specimens).every(item => item.changedPixelsOutsideCells === 0));
    for (const { stage, sha256 } of baseline.captures) {
        const after = fixed.captures.find(capture => capture.stage === stage);
        if (stage.startsWith('vs15')) assert.notEqual(after.sha256, sha256);
        else assert.equal(after.sha256, sha256);
    }
});

const withFixed = callback => withPresentationArchive((directory, _manifest, oracle) => {
    const root = join(directory, 'fixed'), { views, frames } = deriveRun(root);
    return callback({ views, frames, oracle, root });
});

const replacePair = (views, key, image) => ({
    ...views, [key]: { ...views[key], image }, [key + '-repeat']: { ...views[key + '-repeat'], image },
});

test('the fixed-pixel grader refuses a different flag, detached indicators and missing ink', () => {
    withFixed(({ views, oracle }) => {
        for (const stage of ['canada', 'indicatorU', 'indicatorS', 'blank']) {
            const grade = gradePixels(replacePair(views, 'us', views[stage].image), oracle);
            assert.equal(grade.outcomes[specimens.us.id].outcome, 'unsupported', stage);
        }
        const grade = gradePixels(replacePair(views, 'vs16', views.bare.image), oracle);
        assert.equal(grade.outcomes[specimens.vs16.id].outcome, 'unsupported');
    });
});

test('the publication refuses drift, unverified actual faces and unusable font references', () => {
    withFixed(({ views, oracle }) => {
        const drift = { ...views, 'us-repeat': views.canada };
        assert.equal(gradePixels(drift, oracle).outcomes[specimens.us.id].outcome, 'inconclusive');

        const unknown = { ...views.us, details: structuredClone(views.us.details) };
        unknown.details.font.fallbackRuns[0].tables.cmap = '0'.repeat(64);
        assert.equal(gradePixels({ ...views, us: unknown }, oracle).outcomes[specimens.us.id].outcome, 'inconclusive');

        const invalid = structuredClone(oracle);
        invalid.specimens.vs16.fallbackBitmap = null;
        assert.equal(gradePixels(views, invalid).outcomes[specimens.vs16.id].outcome, 'inconclusive');
    });
});

test('the retained receipt binds PNG bytes to the scene and its guard cells', () => {
    withFixed(({ root, frames }) => {
        const png = stage => join(root, frames.find(frame => frame.stage === stage).pixel.file);
        copyFileSync(png('canada'), png('us'));
        assert.throws(() => deriveRun(root), /Invalid or changed controlled pixel capture/);
    });
});
