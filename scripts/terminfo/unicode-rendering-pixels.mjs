import { isDeepStrictEqual as same } from 'node:util';
import { column, combining, combiningRow, components, componentColumns, emoji, emojiRow, family, sizeDip } from './unicode-rendering-contracts.mjs';

export const rgb = argb => [argb >>> 16 & 255, argb >>> 8 & 255, argb & 255];
export const distance = (a, b) => a.reduce((sum, value, i) => sum + Math.abs(value - b[i]), 0);
export const sum = values => values.reduce((total, value) => total + value, 0);
export const round = value => Math.round(1000 * value) / 1000;
const inconclusive = reason => ({ outcome: 'inconclusive', reason });
const within = (box, x, y) => x >= box.x && x < box.x + box.width && y >= box.y && y < box.y + box.height;

export function boundsFor(grid, row, start, columns) {
    return {
        x: grid.originXPx + start * grid.cellWidthPx, y: grid.originYPx + row * grid.cellHeightPx,
        width: columns * grid.cellWidthPx, height: grid.cellHeightPx,
    };
}

export function changedOutside(a, b, boxes) {
    let count = 0;
    for (let y = 0; y < a.height; y++) {
        for (let x = 0; x < a.width; x++) {
            const offset = (y * a.width + x) * 4;
            if (a.pixels.readUInt32BE(offset) !== b.pixels.readUInt32BE(offset) && !boxes.some(box => within(box, x, y))) count++;
        }
    }
    return count;
}

export function contextFor({ presentation, font, ...details }) {
    const { fallbackRuns, fallbackRunsComplete, ...stable } = font;
    return { ...details, font: stable, phase: { timeMs: presentation.timeMs, textBlinkVisible: presentation.textBlinkVisible } };
}

export function sampleOutline(image, box, theme) {
    const bg = rgb(theme.backgroundArgb), fg = rgb(theme.foregroundArgb);
    const deltas = fg.map((component, i) => component - bg[i]);
    const contrast = sum(deltas.map(delta => delta ** 2));
    const values = [];
    for (let y = box.y; y < box.y + box.height; y++) {
        for (let x = box.x; x < box.x + box.width; x++) {
            const offset = (y * image.width + x) * 4;
            const projected = sum(deltas.map((delta, i) => (image.pixels[offset + i] - bg[i]) * delta));
            values.push(Math.min(1, Math.max(0, projected / contrast)));
        }
    }
    return values;
}

function matchOutline(actual, expected, other) {
    const error = distance(actual, expected), alternative = distance(actual, other);
    return { error: round(error), alternative: round(alternative),
        matches: error < 0.45 * sum(expected) && alternative - error > 0.30 * distance(expected, other) };
}

function gradeCombining(views, oracle, grid, theme) {
    const { blank, 'control-base': base, 'target-accent': accent, controls, targets,
        'controls-repeat': repeatBase, 'targets-repeat': repeatAccent } = views;
    const cell = boundsFor(grid, combiningRow, column, combining.width);
    const { width, height, yFromBaseline } = oracle.outlineBox;
    const box = { x: cell.x, y: cell.y + grid.baselineOffsetPx + yFromBaseline, width, height };
    const mask = item => Array.from(item.mask.join(''), coverage => Number(coverage) / 4);
    const [baseMask, accentMask] = oracle.text.map(mask);
    if (!same(oracle.text.map(item => [item.text, item.glyph.id]), [['e', 72], [combining.sample, 171]])
        || width > cell.width || box.y < cell.y || box.y + height > cell.y + cell.height
        || baseMask.length !== width * height || accentMask.length !== width * height
        || distance(baseMask, accentMask) <= 5 || distance(rgb(theme.foregroundArgb), rgb(theme.backgroundArgb)) < 300)
        return inconclusive('reference outline or contrast does not fit the capture');
    const controlMatch = matchOutline(sampleOutline(base.image, box, theme), baseMask, accentMask);
    if (!controlMatch.matches || changedOutside(base.image, blank.image, [box]) !== 0)
        return { ...inconclusive('plain e drawing did not agree with the independent outline'), controlMatch };
    const emojiBand = { x: 0, y: grid.originYPx + emojiRow * grid.cellHeightPx, width: blank.image.width, height: grid.cellHeightPx };
    if (changedOutside(base.image, controls.image, [emojiBand]) || changedOutside(base.image, repeatBase.image, [emojiBand])
        || changedOutside(accent.image, targets.image, [emojiBand]) || changedOutside(accent.image, repeatAccent.image, [emojiBand]))
        return inconclusive('repeated accent or base changed when the other row was written');
    const targetMatch = matchOutline(sampleOutline(accent.image, box, theme), accentMask, baseMask);
    const outside = changedOutside(accent.image, blank.image, [cell]);
    return { outcome: targetMatch.matches && outside === 0 ? 'supported' : 'unsupported',
        controlMatch, targetMatch, cell, changedPixelsOutsideCell: outside };
}

// Derive the ink bounds against the blank control. A 6-level RGB difference excludes
// tiny fringe samples at the antialias edge, while the guard compares exact pixels.
export function inkBounds(image, blank, box) {
    let left = box.x + box.width, top = box.y + box.height, right = box.x, bottom = box.y;
    for (let y = box.y; y < box.y + box.height; y++) {
        for (let x = box.x; x < box.x + box.width; x++) {
            const offset = (y * image.width + x) * 4;
            const notable = [0, 1, 2].some(i => Math.abs(image.pixels[offset + i] - blank.pixels[offset + i]) > 6);
            if (!notable) continue;
            left = Math.min(x, left); right = Math.max(x + 1, right);
            top = Math.min(y, top); bottom = Math.max(y + 1, bottom);
        }
    }
    return { x: left, y: top, width: right - left, height: bottom - top };
}

function tileSpan(start, length, tile, side) {
    const from = start + Math.round(tile * length / side);
    return [from, start + Math.round((tile + 1) * length / side)];
}

function sampledColor(image, box, side) {
    const color = [];
    for (let ty = 0; ty < side; ty++) {
        const [y0, y1] = tileSpan(box.y, box.height, ty, side);
        for (let tx = 0; tx < side; tx++) {
            const [x0, x1] = tileSpan(box.x, box.width, tx, side);
            const totals = [0, 0, 0];
            for (let y = y0; y < y1; y++) {
                for (let x = x0; x < x1; x++) {
                    const offset = (y * image.width + x) * 4;
                    for (const i of [0, 1, 2]) totals[i] += image.pixels[offset + i];
                }
            }
            color.push(...totals.map(value => value / ((y1 - y0) * (x1 - x0))));
        }
    }
    return color;
}

export function compositeTiles(bytes, bg) {
    const result = [];
    for (let offset = 0; offset < bytes.length; offset += 4) {
        const opacity = bytes[offset + 3] / 255;
        result.push(...bg.map((channel, i) => bytes[offset + i] + channel * (1 - opacity)));
    }
    return result;
}

function expectedColor(oracle, bg) {
    const glyphs = [oracle.joined, ...oracle.unjoined];
    if (oracle.tileSide !== 12 || !same(glyphs.map(item => item.text), [emoji.sample, ...components])
        || !same(glyphs.map(item => item.glyph.id), [1544, 1193, 1366, 1187])
        || !glyphs.every(item => /^[0-9a-f]{1152}$/.test(item.bitmap.tiles))) return null;
    return glyphs.map(({ bitmap }) => ({ bounds: bitmap.bounds, tiles: compositeTiles(Buffer.from(bitmap.tiles, 'hex'), bg) }));
}

export function matchColor(image, blank, cell, all, index, side, bg) {
    const box = inkBounds(image, blank, cell), { bounds, tiles } = all[index];
    const expectedWidth = bounds[2] - bounds[0], expectedHeight = bounds[3] - bounds[1];
    if (box.width < side || box.height < side || Math.abs(box.width - expectedWidth) > 3 || Math.abs(box.height - expectedHeight) > 3)
        return { matches: false, box, reason: 'color ink dimensions differ from the 26 ppem reference' };
    const actual = sampledColor(image, box, side);
    const error = distance(actual, tiles);
    const alternative = Math.min(...all.filter((_, i) => i !== index).map(other => distance(actual, other.tiles)));
    const ink = distance(tiles, Array.from({ length: tiles.length }, (_, i) => bg[i % 3]));
    return { matches: ink > 0 && error < 0.45 * ink && alternative - error > 0.08 * ink,
        errorOverInk: round(error / ink), alternativeOverInk: round(alternative / ink), box };
}

function resolvedRuns(view, expected, oracle) {
    const font = view.details.font;
    return font.fallbackRunsComplete === true && same(font.fallbackRuns, expected.map(col => ({
        row: emojiRow, column: col, columns: emoji.width, family: oracle.fallback.family, tables: oracle.fallback.tables,
    })));
}

function gradeEmoji(views, oracle, grid, theme) {
    const { 'control-base': base, 'target-accent': accent, controls, targets,
        'controls-repeat': repeatControls, 'targets-repeat': repeatTargets } = views;
    if (!resolvedRuns(controls, componentColumns, oracle) || !resolvedRuns(repeatControls, componentColumns, oracle)
        || !resolvedRuns(targets, [column], oracle) || !resolvedRuns(repeatTargets, [column], oracle))
        return inconclusive('render did not attest the pinned fallback for every emoji run');
    if (!controls.image.pixels.equals(repeatControls.image.pixels) || !targets.image.pixels.equals(repeatTargets.image.pixels))
        return inconclusive('repeated emoji pixels changed');
    const bg = rgb(theme.backgroundArgb);
    const expected = expectedColor(oracle, bg);
    if (!expected) return inconclusive('invalid independent color reference');
    const cell = boundsFor(grid, emojiRow, column, emoji.width);
    const boxes = componentColumns.map(col => boundsFor(grid, emojiRow, col, emoji.width));
    const controlMatches = boxes.map((box, i) => matchColor(controls.image, base.image, box, expected, i + 1, oracle.tileSide, bg));
    const controlOutside = changedOutside(controls.image, base.image, boxes);
    if (controlOutside !== 0 || controlMatches.some(match => !match.matches))
        return { ...inconclusive('unjoined components did not independently match their reference glyphs'), controlMatches, controlOutside };
    const targetMatch = matchColor(targets.image, accent.image, cell, expected, 0, oracle.tileSide, bg);
    const outside = changedOutside(targets.image, accent.image, [cell]);
    return { outcome: targetMatch.matches && outside === 0 ? 'supported' : 'unsupported',
        controlMatches, targetMatch, cell, changedPixelsOutsideCells: outside };
}

export function resolvedPrimary(font, oracle) {
    return oracle.primary?.family === family && oracle.sizeDip === sizeDip && font.sizeDip === sizeDip
        && font.configuredFamily === family && font.primaryFamily === family && font.weight === 400 && font.width === 5
        && font.slant === 'Upright' && same(font.primaryTables, oracle.primary.tables);
}

export function gradePixels(views, oracle) {
    const { blank } = views, { grid, theme, font } = blank.details;
    const scenes = Object.entries(views).filter(([stage]) => !['start', 'finish'].includes(stage)).map(([, view]) => view);
    if (!resolvedPrimary(font, oracle) || blank.details.platform !== 'macos' || blank.details.architecture !== 'arm64'
        || !blank.details.enableComplexShaping || !scenes.every(view => same(contextFor(view.details), contextFor(blank.details)))) {
        const outcome = inconclusive('resolved primary font or fixed capture context differs');
        return { [combining.id]: outcome, [emoji.id]: outcome };
    }
    const textStages = [blank, views['control-base'], views['target-accent']];
    return {
        [combining.id]: textStages.every(view => resolvedRuns(view, [], oracle))
            ? gradeCombining(views, oracle, grid, theme) : inconclusive('primary-only draw not attested'),
        [emoji.id]: gradeEmoji(views, oracle, grid, theme),
    };
}
