import { isDeepStrictEqual as same } from 'node:util';
import { column, row, specimens } from './emoji-presentation-contracts.mjs';
import { boundsFor, changedOutside, compositeTiles, contextFor, distance, inkBounds, matchColor, resolvedPrimary, rgb, round, sampleOutline,
    sum } from './unicode-rendering-pixels.mjs';

const colorKeys = ['us', 'canada', 'vs16', 'party'];
const outlineKeys = { primary: ['bare', 'vs15', 'vs16'], fallback: ['indicatorU', 'indicatorS'] };
const counterpart = { indicatorU: 'indicatorS', indicatorS: 'indicatorU' };
const inconclusive = reason => ({ outcome: 'inconclusive', reason });

function colorReferences(oracle, background) {
    const bitmaps = colorKeys.map(key => oracle.specimens[key].fallbackBitmap);
    if (!bitmaps.every(bitmap => /^[0-9a-f]{1152}$/.test(bitmap?.tiles)
        && /^[a-f0-9]{64}$/.test(bitmap.pngSha256)
        && bitmap.bounds?.length === 4 && bitmap.bounds.every(Number.isSafeInteger)
        && bitmap.bounds[2] - bitmap.bounds[0] >= oracle.tileSide && bitmap.bounds[3] - bitmap.bounds[1] >= oracle.tileSide)
        || new Set(bitmaps.map(bitmap => bitmap.pngSha256)).size !== bitmaps.length) return null;
    return bitmaps.map(bitmap => ({ bounds: bitmap.bounds, tiles: compositeTiles(Buffer.from(bitmap.tiles, 'hex'), background) }));
}

function outlineReference(item) {
    const box = item?.box;
    if (!box || ![box.width, box.height, box.yFromBaseline].every(Number.isSafeInteger)
        || box.width <= 0 || box.height <= 0 || item.mask?.length !== box.height
        || !item.mask.every(line => typeof line === 'string' && line.length === box.width && /^[0-4]+$/.test(line))) return null;
    const values = Array.from(item.mask.join(''), coverage => Number(coverage) / 4);
    const x = [], y = [];
    for (const [i, coverage] of values.entries()) {
        if (coverage > 0) {
            x.push(i % box.width);
            y.push(Math.floor(i / box.width));
        }
    }
    if (sum(values) < 10) return null;
    const left = Math.min(...x), top = Math.min(...y);
    return { box, values, ink: { x: left, y: top, width: Math.max(...x) - left + 1, height: Math.max(...y) - top + 1 } };
}

function outlinesFor(oracle) {
    const refs = Object.fromEntries(Object.entries(outlineKeys).flatMap(([face, keys]) => keys.map(key => [
        key, outlineReference(oracle.specimens[key][face + 'Outline']),
    ])));
    if (Object.values(refs).some(ref => !ref) || !same(refs.bare, refs.vs15) || !same(refs.bare, refs.vs16)
        || !same(refs.indicatorU.box, refs.indicatorS.box) || distance(refs.indicatorU.values, refs.indicatorS.values) <= 5)
        return null;
    return refs;
}

function matchText({ image }, blank, cell, { box, values, ink }, alignment, other) {
    const { grid, theme } = blank.details;
    // Menlo defines the grid baseline. Fallback ink is compared from its
    // origin because the grid baseline comes from a different font.
    const observed = inkBounds(image, blank.image, cell);
    if (observed.width <= 0 || observed.height <= 0 || Math.abs(observed.width - ink.width) > 3
        || Math.abs(observed.height - ink.height) > 3) return { matches: false, reason: 'outline ink dimensions differ' };
    const baseline = grid.baselineOffsetPx + box.yFromBaseline;
    const shiftX = alignment === 'ink' ? observed.x - cell.x - ink.x : 0;
    const shiftY = alignment === 'ink' ? observed.y - cell.y - ink.y : baseline;
    const actual = sampleOutline(image, cell, theme);
    const target = actual.map((_, i) => {
        const x = i % cell.width - shiftX, y = Math.floor(i / cell.width) - shiftY;
        return x >= 0 && x < box.width && y >= 0 && y < box.height ? y * box.width + x : -1;
    });
    const error = distance(actual, target.map(i => values[i] ?? 0));
    const alternative = other ? distance(actual, target.map(i => other.values[i] ?? 0)) : null;
    const referenceInk = sum(values);
    return {
        matches: error < 0.45 * referenceInk && (alternative === null || alternative - error > 0.30 * distance(values, other.values)),
        errorOverInk: round(error / referenceInk), alternativeOverInk: alternative === null ? null : round(alternative / referenceInk),
        box: observed,
        offsetFromDesignOrigin: [shiftX, shiftY - baseline],
    };
}

function resolvedFace(view, specimen, oracle) {
    const { fallbackRunsComplete, fallbackRuns } = view.details.font;
    if (!fallbackRunsComplete) return null;
    if (fallbackRuns.length === 0) return 'primary';
    return same(fallbackRuns, [{ row, column, columns: specimen.width, family: oracle.fallback.family, tables: oracle.fallback.tables }])
        ? 'fallback' : null;
}

function inspectSpecimen(key, views, oracle, refs) {
    const specimen = specimens[key], view = views[key], repeat = views[key + '-repeat'], { blank } = views;
    const { grid, theme } = blank.details;
    const face = resolvedFace(view, specimen, oracle);
    const cell = boundsFor(grid, row, column, specimen.width);
    const observed = { face, fallbackRuns: view.details.font.fallbackRuns, cell };
    if (!face || face !== resolvedFace(repeat, specimen, oracle)) return { ...observed, ...inconclusive('resolved face is unverified') };
    if (!view.image.pixels.equals(repeat.image.pixels)) return { ...observed, ...inconclusive('repeated specimen pixels differ') };
    const outside = changedOutside(view.image, blank.image, [cell]);
    const index = colorKeys.indexOf(key === 'bare' ? 'vs16' : key);
    const outline = outlineKeys[face].includes(key) ? refs.outlines[key] : null;
    let match;
    if (face === 'fallback' && index >= 0) {
        match = matchColor(view.image, blank.image, cell, refs.colors, index, oracle.tileSide, refs.background);
    } else if (outline) {
        match = matchText(view, blank, cell, outline, face === 'primary' ? 'baseline' : 'ink',
            refs.outlines[counterpart[key]]);
    }
    const expectedFace = key === 'vs15' ? 'primary' : 'fallback';
    const matches = match?.matches === true;
    const outcome = matches && outside === 0 && (key === 'bare' || face === expectedFace) ? 'supported' : 'unsupported';
    const presentation = outline ? 'text' : 'emoji';
    return { ...observed, outcome, presentation: matches ? presentation : 'unmatched', match, changedPixelsOutsideCells: outside };
}

function referencesFor(oracle, theme) {
    if (oracle.schemaVersion !== 1 || oracle.tileSide !== 12 || oracle.fallback?.family !== 'Apple Color Emoji'
        || !Object.entries(specimens).every(([key, item]) => oracle.specimens?.[key]?.text === item.text)) return null;
    const background = rgb(theme.backgroundArgb);
    const colors = colorReferences(oracle, background), outlines = outlinesFor(oracle);
    if (!colors || !outlines || distance(rgb(theme.foregroundArgb), background) < 300) return null;
    return { background, colors, outlines };
}

function measure(views, oracle) {
    const { blank, start } = views, { grid, theme, font } = blank.details;
    const captures = Object.values(views);
    if (!resolvedPrimary(font, oracle) || blank.details.platform !== 'macos' || blank.details.architecture !== 'arm64' || !blank.details.enableComplexShaping
        || resolvedFace(blank, { width: 0 }, oracle) !== 'primary'
        || !captures.every(view => same(contextFor(view.details), contextFor(blank.details)))) {
        return { reason: 'primary face or fixed capture context is unverified' };
    }
    const refs = referencesFor(oracle, theme);
    if (!refs) return { reason: 'independent font references are unusable' };
    const guards = [column - 1, column + 2].map(col => boundsFor(grid, row, col, 1));
    if (!guards.every(box => inkBounds(blank.image, start.image, box).width > 0)
        || changedOutside(blank.image, start.image, [...guards, boundsFor(grid, start.details.presentation.cursorRow,
            start.details.presentation.cursorCol, 1)]) !== 0) {
        return { reason: 'guard-only control is unverified' };
    }
    return { specimens: Object.fromEntries(Object.keys(specimens).map(key => [key, inspectSpecimen(key, views, oracle, refs)])) };
}

export function gradePixels(views, oracle) {
    const result = measure(views, oracle);
    const comparisons = result.specimens ?? {};
    const grade = (target, controls) => {
        if (result.reason) return inconclusive(result.reason);
        if (controls.some(key => comparisons[key].outcome !== 'supported')) return inconclusive('required controls did not match their references');
        const { outcome, reason } = comparisons[target];
        return reason ? { outcome, reason } : { outcome };
    };
    return {
        outcomes: {
            [specimens.us.id]: grade('us', ['canada', 'indicatorU', 'indicatorS']),
            [specimens.vs16.id]: grade('vs16', ['vs15', 'party']),
        },
        specimens: comparisons,
    };
}
