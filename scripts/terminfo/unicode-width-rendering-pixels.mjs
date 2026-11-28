import { isDeepStrictEqual as same } from 'node:util';
import { ambiguous, cjk } from './unicode-boundary-contracts.mjs';
import { ambiguousId, circle, interior, wrapId } from './unicode-width-rendering-contracts.mjs';
import { boundsFor, changedOutside, contextFor, distance, inkBounds, resolvedPrimary, rgb, round, sampleOutline,
    sum } from './unicode-rendering-pixels.mjs';

const wrapped = { row: 1, col: 0, width: 2 };
const inconclusive = reason => ({ outcome: 'inconclusive', reason });
const specimens = {
    cjk: [cjk, 183, 'fallback'],
    circle: [ambiguous, 2443, 'primary'],
    seed: ['A', 36, 'primary'],
    left: ['L', 47, 'primary'],
    right: ['X', 59, 'primary'],
};

function references(oracle) {
    if (oracle.schemaVersion !== 1 || oracle.fallback?.family !== 'PingFang SC') return null;
    const available = Object.entries(specimens).map(([key, [text, glyph, face]]) => {
        const ref = oracle.specimens?.[key];
        if (ref?.text !== text || ref.glyph !== glyph || ref.face !== face
            || ref.originX !== -4 || ref.yFromBaseline !== -26 || ref.width !== 36 || ref.height !== 33
            || !Array.isArray(ref.mask) || ref.mask.length !== ref.height || !ref.mask.every(line => /^[0-9a-g]{36}$/.test(line))) return [key, null];
        const values = Array.from(ref.mask.join(''), coverage => Number.parseInt(coverage, 17) / 16);
        const ink = sum(values);
        return [key, ink > 10 ? { ...ref, values, ink } : null];
    });
    return available.every(([, value]) => value) ? Object.fromEntries(available) : null;
}

function pixelDelta(first, second, box, other = box) {
    let count = 0;
    for (let y = 0; y < box.height; y++) {
        for (let x = 0; x < box.width; x++) {
            const before = ((box.y + y) * first.width + box.x + x) * 4;
            const after = ((other.y + y) * second.width + other.x + x) * 4;
            if (first.pixels.readUInt32BE(before) !== second.pixels.readUInt32BE(after)) count++;
        }
    }
    return count;
}

function fitReference(actual, ref, cell, baseline) {
    let best = { error: Infinity };
    // The draw grid rounds the baseline to a pixel. Allow a one-pixel shift
    // for hinting while comparing at the font's original scale.
    for (const dy of [0, -1, 1]) {
        for (const dx of [0, -1, 1]) {
            const expected = actual.map((_, i) => {
                const x = i % cell.width - ref.originX - dx;
                const y = Math.floor(i / cell.width) - baseline - ref.yFromBaseline - dy;
                return x < 0 || x >= ref.width || y < 0 || y >= ref.height ? 0 : ref.values[y * ref.width + x];
            });
            const error = distance(actual, expected) + Math.max(0, ref.ink - sum(expected));
            if (error < best.error) best = { error, offset: [dx, dy] };
        }
    }
    return best;
}

function match(view, before, cell, ref) {
    const { grid, theme } = view.details;
    const actual = sampleOutline(view.image, cell, theme);
    const { error, offset } = fitReference(actual, ref, cell, grid.baselineOffsetPx);
    return { matches: error < 0.45 * ref.ink, errorOverInk: round(error / ref.ink), offset,
        inkBounds: inkBounds(view.image, before.image, cell) };
}

function faceMatches(view, oracle, fallbackAt) {
    const { fallbackRunsComplete, fallbackRuns } = view.details.font;
    return fallbackRunsComplete === true && same(fallbackRuns, fallbackAt ? [
        { row: fallbackAt.row, column: fallbackAt.col, columns: fallbackAt.width, family: oracle.fallback.family,
            tables: oracle.fallback.tables },
    ] : []);
}

function scene(view, before, anchor, ref) {
    const cell = boundsFor(view.details.grid, anchor.row, anchor.col, anchor.width);
    const outside = changedOutside(view.image, before.image, [cell]);
    const glyph = match(view, before, cell, ref);
    return { outcome: glyph.matches && outside === 0 ? 'supported' : 'unsupported', cell, glyph,
        changedPixelsOutsideCells: outside };
}

function gradeWrap(views, oracle, refs, cols) {
    const blank = views.blank, before = views['interior-before'], target = views['interior-target'];
    const candidates = [['parser-wrap-origin', 'parser-wrap-target'], ['terminal-wrap-seed', 'terminal-wrap-target']];
    if (!faceMatches(target, oracle, interior) || !candidates.every(([, stage]) => faceMatches(views[stage], oracle, wrapped)))
        return inconclusive('CJK fallback face is unverified');

    const control = scene(target, before, interior, refs.cjk);
    if (control.outcome !== 'supported') return { ...inconclusive('interior CJK control failed'), control };

    const { grid } = blank.details;
    const edge = boundsFor(grid, 0, cols - 2, 2);
    const setups = Object.fromEntries(candidates.map(([seed, written], index) => {
        const pre = views[seed], post = views[written];
        const observation = scene(post, pre, wrapped, refs.cjk);
        const isFull = index === 0;
        const first = boundsFor(grid, 0, 0, 1);
        const penultimate = boundsFor(grid, 0, cols - 2, 1), last = boundsFor(grid, 0, cols - 1, 1);
        const seedValid = match(pre, blank, first, refs.seed).matches && match(pre, blank, penultimate, refs.seed).matches
            && (isFull ? match(pre, blank, last, refs.seed).matches : pixelDelta(pre.image, blank.image, last) === 0)
            && changedOutside(pre.image, blank.image, [boundsFor(grid, 0, 0, cols)]) === 0;
        const previousRowFinalCellChanges = pixelDelta(pre.image, post.image, edge);
        const differentFromInterior = pixelDelta(post.image, target.image, observation.cell, control.cell);
        let outcome = observation.outcome;
        if (differentFromInterior !== 0) outcome = 'unsupported';
        if (!seedValid) outcome = 'inconclusive';
        return [written, { ...observation, outcome, seedValid, previousRowFinalCellChanges, differentFromInterior }];
    }));
    const outcomes = new Set(Object.values(setups).map(setup => setup.outcome));
    if (outcomes.has('inconclusive')) return { outcome: 'inconclusive', control, setups };
    return { outcome: outcomes.has('unsupported') ? 'unsupported' : 'supported', control, setups };
}

function gradeAmbiguous(views, oracle, refs) {
    const blank = views.blank, before = views['ambiguous-before'], target = views['ambiguous-target'];
    const { grid } = blank.details;
    if (!faceMatches(target, oracle)) return inconclusive('circle face is unverified');

    const left = boundsFor(grid, circle.row, circle.col - 1, 1);
    const right = boundsFor(grid, circle.row, circle.col + 1, 1);
    if (!match(before, blank, left, refs.left).matches || !match(before, blank, right, refs.right).matches
        || changedOutside(before.image, blank.image, [left, right]) !== 0)
        return inconclusive('ASCII neighbors are unverified');
    return { ...scene(target, before, circle, refs.circle), neighbors: {
        leftChangedPixels: pixelDelta(before.image, target.image, left),
        rightChangedPixels: pixelDelta(before.image, target.image, right),
    } };
}

function fixedContext(views, oracle, geometry) {
    const { blank } = views, { grid, theme, font } = blank.details;
    const wholeGrid = boundsFor(grid, 0, 0, geometry.cols);
    return resolvedPrimary(font, oracle) && font.collectionIndex === oracle.primary.index
        && blank.details.platform === 'macos' && blank.details.architecture === 'arm64' && blank.details.enableComplexShaping
        && distance(rgb(theme.foregroundArgb), rgb(theme.backgroundArgb)) >= 300
        && grid.renderWidthPx >= wholeGrid.x + wholeGrid.width
        && Object.values(views).every(view => same(contextFor(view.details), contextFor(blank.details)));
}

export function gradePixels(views, oracle, geometry) {
    const controls = ['start', 'blank', 'interior-before', 'ambiguous-before', 'parser-wrap-origin', 'terminal-wrap-seed', 'finish'];
    const refs = references(oracle);
    const targets = ['interior-target', 'parser-wrap-target', 'terminal-wrap-target', 'ambiguous-target'];
    if (!refs || ![...controls, ...targets].every(stage => views[stage]?.image && views[stage]?.details)
        || !fixedContext(views, oracle, geometry) || !controls.every(stage => faceMatches(views[stage], oracle))
        || !views.blank.image.pixels.equals(views['interior-before'].image.pixels)) {
        const verdict = inconclusive('fixed capture context, blank or independent font reference is unverified');
        return { [wrapId]: verdict, [ambiguousId]: verdict };
    }
    return { [wrapId]: gradeWrap(views, oracle, refs, geometry.cols), [ambiguousId]: gradeAmbiguous(views, oracle, refs) };
}
