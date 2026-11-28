import assert from 'node:assert/strict';
import { copyFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { charsetsCellAt } from './charsets-contracts.mjs';
import { cursorReportQuery } from './cursor-report.mjs';
import { testWithPinnedCollector } from './real-bundle-test.mjs';
import { pinnedUnicodeProbes } from './unicode-pinned-test.mjs';
import { ambiguousId, da, wrapId } from './unicode-width-rendering-contracts.mjs';
import { deriveRun } from './unicode-width-rendering-owned.mjs';
import { gradePixels } from './unicode-width-rendering-pixels.mjs';
import { buildPublication, withRenderingArchive } from './unicode-width-rendering-publication.mjs';

const withFixed = callback => withRenderingArchive((directory, _manifest, oracle) => {
    const root = join(directory, 'fixed'), { views, frames } = deriveRun(root);
    return callback({ views, frames, oracle, root, geometry: frames[0].screen });
});

test('owned pixels preserve the earlier Unicode results and isolate the geometric glyph fix', () => {
    const { predecessorVerdicts, predecessorPixelVerdicts, runs: { baseline, fixed } } = buildPublication();
    assert.equal(Object.keys(predecessorVerdicts).length, 8);
    assert.ok(Object.values(predecessorVerdicts).every(row => row.pinnedPty === 'supported' && row.storedCellEffect === 'supported'));
    assert.deepEqual(Object.values(predecessorPixelVerdicts), Array(4).fill('supported'));
    assert.equal(baseline.outcomes[wrapId].outcome, 'supported');
    assert.equal(fixed.outcomes[wrapId].outcome, 'supported');
    assert.ok(Object.values(fixed.outcomes[wrapId].setups).every(value =>
        value.differentFromInterior === 0 && value.previousRowFinalCellChanges === 0 && value.changedPixelsOutsideCells === 0));

    assert.equal(baseline.ambiguousWidth, 1);
    assert.equal(fixed.ambiguousWidth, 1);
    assert.equal(baseline.outcomes[ambiguousId].outcome, 'unsupported');
    assert.equal(baseline.outcomes[ambiguousId].neighbors.leftChangedPixels, 2);
    assert.equal(fixed.outcomes[ambiguousId].outcome, 'supported');
    assert.deepEqual(fixed.outcomes[ambiguousId].neighbors, { leftChangedPixels: 0, rightChangedPixels: 0 });
    assert.equal(fixed.ambiguousCellSha256, baseline.ambiguousCellSha256);
    for (const { stage, sha256 } of baseline.captures) {
        const after = fixed.captures.find(capture => capture.stage === stage);
        if (stage === 'ambiguous-target') assert.notEqual(after.sha256, sha256);
        else assert.equal(after.sha256, sha256);
    }
});

function changePixel(view, x, y, pixel) {
    const pixels = Buffer.from(view.image.pixels);
    const offset = (y * view.image.width + x) * 4;
    assert.notEqual(pixels.readUInt32BE(offset), pixel, 'control must alter the original pixel');
    pixels.writeUInt32BE(pixel, offset);
    return { ...view, image: { ...view.image, pixels } };
}

test('one clipped or misplaced pixel at the margin invalidates the wrap rendering verdict', () => {
    withFixed(({ views, oracle, geometry }) => {
        const stage = 'parser-wrap-target', target = views[stage], { grid } = target.details;
        const rightmost = grid.originXPx + geometry.cols * grid.cellWidthPx - 1;
        const leak = changePixel(target, rightmost, 0, 0xffffffff);
        const clipped = changePixel(target, grid.originXPx + 12, grid.cellHeightPx + 12, 0x000000ff);
        for (const tampered of [leak, clipped]) {
            const result = gradePixels({ ...views, [stage]: tampered }, oracle, geometry)[wrapId];
            assert.equal(result.outcome, 'unsupported');
            assert.equal(result.setups['terminal-wrap-target'].outcome, 'supported');
        }
    });
});

test('missing ink fails and a missing capture, unusable reference or unknown face is inconclusive', () => {
    withFixed(({ views, oracle, geometry }) => {
        const blank = { ...views['ambiguous-target'], image: views['ambiguous-before'].image };
        assert.equal(gradePixels({ ...views, 'ambiguous-target': blank }, oracle, geometry)[ambiguousId].outcome, 'unsupported');
        assert.equal(gradePixels({ ...views, 'interior-before': null }, oracle, geometry)[wrapId].outcome, 'inconclusive');

        const unusable = structuredClone(oracle);
        unusable.specimens.circle.mask = '0'.repeat(unusable.specimens.circle.height);
        assert.equal(gradePixels(views, unusable, geometry)[ambiguousId].outcome, 'inconclusive');

        const stage = 'parser-wrap-target', unknown = structuredClone(views[stage].details);
        unknown.font.fallbackRuns[0].tables.GSUB = '0'.repeat(64);
        const unverified = { ...views, [stage]: { ...views[stage], details: unknown } };
        const grade = gradePixels(unverified, oracle, geometry);
        assert.equal(grade[wrapId].outcome, 'inconclusive');
        assert.equal(grade[ambiguousId].outcome, 'supported');
    });
});

test('the receipt refuses a replacement for the pre-write capture', () => {
    withFixed(({ root, frames }) => {
        const png = stage => join(root, frames.find(frame => frame.stage === stage).pixel.file);
        copyFileSync(png('parser-wrap-target'), png('parser-wrap-origin'));
        assert.throws(() => deriveRun(root), /Invalid or changed controlled pixel capture/);
    });
});

testWithPinnedCollector('the two new wrap capture paths replay the exact original callbacks', async bundle => {
    const wrap = (await pinnedUnicodeProbes(bundle)).find(item => item.id === wrapId);
    const records = withFixed(({ frames }) => frames);
    const frames = Object.fromEntries(records.map(frame => [frame.stage, frame]));
    const { rows, cols } = records[0].screen;
    const parserStages = ['parser-wrap-clear', 'parser-wrap-seed', 'parser-wrap-origin', 'parser-wrap-target'];
    let index = 0, screen;
    const parser = wrap.termless({
        cols, getScrollback: () => ({ screenLines: rows }),
        feed(bytes) {
            const step = frames[parserStages[index++]];
            assert.equal(step.requestBytes, bytes + cursorReportQuery + da);
            screen = step.screen;
        },
        getCell: (row, col) => charsetsCellAt(screen, row, col),
        getCursor: () => ({ x: screen.cursorCol, y: screen.cursorRow, visible: screen.cursorVisible }),
    });
    assert.equal(parser.observation.outcome, 'supported');
    assert.equal(index, parserStages.length);
    const ptyStages = ['terminal-wrap-clear', 'terminal-wrap-seed', 'terminal-wrap-target'];
    index = 0;
    const terminal = await wrap.term({
        cols, rows,
        write(bytes) {
            assert.equal(frames[ptyStages[index++]].requestBytes, bytes + cursorReportQuery + da);
        },
        queryCursorPosition: async () => {
            const { row, col } = frames['terminal-wrap-target'].reply;
            return { row, col };
        },
    });
    assert.equal(terminal.observation.outcome, 'supported');
    assert.equal(index, ptyStages.length);
});
