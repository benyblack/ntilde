import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { isDeepStrictEqual as same } from 'node:util';
import { decodeCapturePng } from './pixels-png.mjs';

export const caseIds = Object.freeze(['modes.decsscls']);
export const contractsVersion = 1;
export const suiteId = 'ntilde-decsscls-presentation-v1';
export const scope = Object.freeze({ id: suiteId, persistence: 'Off', deadlineMs: 45000 });
export const prefix = 'decsscls-';
export const clockMs = () => Number(process.hrtime.bigint()) / 1e6;
export const hash = bytes => createHash('sha256').update(bytes).digest('hex');

export const groups = Object.freeze([
    { id: 'baseline' }, { id: 'jump', ps: 9 }, { id: 'smooth-2', ps: 0 }, { id: 'smooth-4', ps: 4 },
    { id: 'paced-9', rate: 9 }, { id: 'paced-18', rate: 18 },
].map(Object.freeze));

const lineCount = 12;
const smoothRates = Object.freeze({ 0: 9, 4: 18 });
export const holdMs = 1500;
const rowNumbers = Array.from({ length: lineCount }, (_, index) => index + 1);
const white = '\x1b[48;2;255;255;255m', black = '\x1b[48;2;0;0;0m';
const codeCells = 12;
function paint(id) {
    const bits = id.toString(2).padStart(5, '0');
    const parity = [...bits].filter(bit => bit === '1').length % 2;
    return [...('110' + bits + parity + '011')].map(bit => (bit === '1' ? white : black) + ' ').join('') + '\x1b[0m';
}
const label = number => 'ROW-' + String(number).padStart(2, '0');
const lines = rowNumbers.map(label);
export const numberedWrites = Object.freeze(rowNumbers.map(number => '\r\n' + paint(number) + label(number)));
export const burst = numberedWrites.join('');
const indentation = ' '.repeat(codeCells);
export const finalCursorColumn = codeCells + label(1).length;
const anchorLabel = index => 'ANCHOR-' + groups[index].id;

export function prepare(rows, index) {
    const command = groups[index].ps === undefined ? '' : '\x1b[' + groups[index].ps + ' p';
    return '\x1b[?1049h\x1b[?25l\x1b[0m\x1b[2J\x1b[H' + paint(17 + index) + anchorLabel(index)
        + '\x1b[2;' + (rows - 1) + 'r\x1b[' + (rows - 1) + ';1H' + command;
}

export const restore = visible => '\x1bc\x1b[?25' + (visible ? 'h' : 'l');

export function expectedLines(rows, index, written) {
    const expected = new Array(rows).fill('');
    expected[0] = indentation + anchorLabel(index);
    if (written) lines.forEach((line, i) => { expected[rows - 2 - lineCount + 1 + i] = indentation + line; });
    return expected;
}

export function verifyTrialTiming(trial, group, armed, recorded) {
    const { writes, fenceMs, endMs } = trial;
    const expected = group.rate ? numberedWrites : [burst];
    assert.ok(Array.isArray(writes) && writes.length === expected.length, 'partial trial writes');
    let previous = armed;
    for (const [index, write] of writes.entries()) {
        assert.equal(write.sha256, hash(expected[index]), 'numbered fixture write differs');
        assert.ok([previous, write.startMs, write.endMs].every(Number.isFinite) && previous <= write.startMs
            && write.startMs <= write.endMs && write.endMs - write.startMs <= 100, 'invalid write times');
        previous = write.endMs;
    }
    assert.ok(Number.isFinite(fenceMs) && Number.isFinite(endMs) && previous <= fenceMs && fenceMs <= endMs
        && endMs <= recorded && writes[0].startMs + holdMs <= endMs
        && fenceMs <= writes[0].startMs + 3500 && endMs <= writes[0].startMs + 3750, 'invalid fence or observation times');
    return writes[0].startMs;
}

const whitePixel = (pixels, i) => pixels[i] >= 245 && pixels[i + 1] >= 245 && pixels[i + 2] >= 245;
const blackPixel = (pixels, i) => pixels[i] <= 10 && pixels[i + 1] <= 10 && pixels[i + 2] <= 10;

function decodeBandAt(pixels, rowOffset, width, start, end) {
    const cell = (end - start) / 2;
    if (cell < 6 || cell > 64 || start + cell * codeCells > width) return 0;
    const values = [];
    for (let i = 2; i < codeCells; i++) {
        const offset = rowOffset + 4 * Math.floor(start + cell * (i + 0.5));
        if (whitePixel(pixels, offset)) values.push(1);
        else if (blackPixel(pixels, offset)) values.push(0);
        else return 0;
    }
    const [leadingGap, ...payload] = values;
    const [parity, trailingGap, firstStop, secondStop] = payload.slice(-4);
    if (leadingGap || trailingGap || !firstStop || !secondStop) return 0;
    const bits = payload.slice(0, 5);
    if (bits.reduce((check, bit) => check ^ bit, 0) !== parity) return 0;
    const id = bits.reduce((value, bit) => 2 * value + bit, 0);
    if (id >= 17 && id < 17 + groups.length) return 16 - id;
    return id > 0 && id <= lineCount ? id : 0;
}

function rowMarks(pixels, rowOffset, width) {
    const marks = [];
    let x = 0;
    while (x < width) {
        if (!whitePixel(pixels, rowOffset + 4 * x)) { x++; continue; }
        const start = x++;
        while (x < width && whitePixel(pixels, rowOffset + 4 * x)) x++;
        const color = decodeBandAt(pixels, rowOffset, width, start, x);
        if (color) {
            marks.push({ color, x: start });
            x = Math.ceil(start + (x - start) * codeCells / 2);
        }
    }
    return marks;
}

/** Read duplicate-aware row and anchor marks directly from the lossless native stripe. */
export function readBands(bytes, size) {
    const { width, height, pixels } = decodeCapturePng(bytes);
    assert.deepEqual([width, height], [Math.min(512, size[0]), size[1]], 'presentation crop geometry differs');
    const bands = [], previous = new Map();
    for (let y = 0; y < height; y++) {
        const rowOffset = width * y * 4;
        for (const { color, x } of rowMarks(pixels, rowOffset, width)) {
            const key = color + ',' + x;
            const band = previous.get(key);
            if (band?.end === y - 1) band.end = y;
            else {
                const next = { color, x, y, end: y };
                previous.set(key, next);
                bands.push(next);
            }
        }
    }
    return bands.filter(band => band.end - band.y >= 2);
}

function analyzeFrames({ records, armed, writeStart, end, index, rows }) {
    const before = records.findLast(frame => frame.displayMs <= writeStart);
    const frames = records.filter(frame => frame.displayMs > writeStart && frame.displayMs <= end);
    const firstMs = new Array(lineCount).fill(null);
    let seen = 0;
    const invalid = reason => ({ reason, firstMs, frames: frames.length });
    if (!before || before.displayMs < armed - 300 || !same(before.bands.map(band => band.color), [-(index + 1)])) {
        return invalid('armed frame did not show the unique anchor and empty scroll band');
    }
    if (!frames.length) return invalid('no complete frame showed the burst');
    let final;
    for (const frame of frames) {
        const [anchor, ...visible] = frame.bands;
        if (anchor?.color !== -(index + 1) || anchor.x !== before.bands[0].x || anchor.y !== before.bands[0].y
            || visible.length > lineCount || visible.length < seen
            || visible.some((band, offset) => band.color !== offset + 1 || band.x !== anchor.x)) {
            return invalid('presentation anchor, row order or multiplicity changed');
        }
        for (let next = seen; next < visible.length; next++) firstMs[next] = frame.displayMs;
        seen = visible.length;
        final = { anchor, visible };
    }
    if (seen !== lineCount) return invalid('one or more numbered rows never became visible');
    const { anchor, visible } = final;
    const stride = (visible.at(-1).y - visible[0].y) / (lineCount - 1);
    if (stride < 6 || visible.some((band, offset) => Math.abs(band.y - anchor.y
        - (rows - 1 - lineCount + offset) * stride) > 4)) {
        return invalid('final presentation rows do not occupy the expected scrolling positions');
    }
    return { firstMs, frames: frames.length, stride };
}

const within = (windows, rate, tolerance) => windows.every(interval => Math.abs(interval - 1000 / rate) <= tolerance);
const increments = times => times.slice(1).map((time, index) => time - times[index]);
const rateOf = intervals => intervals.length * 1000 / intervals.reduce((total, interval) => total + interval, 0);

export function gradePresentation(records, pairs, rows) {
    const observations = pairs.map(({ arm, trial }, index) => {
        const group = groups[index], writeStart = trial.writes[0].startMs;
        const seen = analyzeFrames({ records, armed: arm.atMs, writeStart, end: trial.endMs, index, rows });
        const valid = !seen.reason;
        const smoothRate = smoothRates[group.ps];
        const intervals = valid ? increments(seen.firstMs) : [];
        const spreadMs = valid ? seen.firstMs.at(-1) - seen.firstMs[0] : null;
        const writeToFirstMs = valid ? seen.firstMs[0] - writeStart : null;
        const resolvesRate = rate => valid && within(intervals, rate, 30) && Math.abs(rateOf(intervals) / rate - 1) <= 0.12;
        const paced = group.rate && resolvesRate(group.rate) && within(increments(trial.writes.map(write => write.startMs)), group.rate, 15)
            && seen.firstMs.every((display, offset) => display >= trial.writes[offset].startMs
                && display - trial.writes[offset].startMs <= 55);
        return { id: group.id, ps: group.ps ?? null, requestedRate: group.rate ?? smoothRate ?? null,
            ...seen, writeStartMs: writeStart, writeEndMs: trial.writes.at(-1).endMs, fenceMs: trial.fenceMs,
            writeToFirstMs, spreadMs, distinctFrames: new Set(seen.firstMs.filter(time => time !== null)).size,
            resolvedLinesPerSecond: spreadMs > 0 && valid ? rateOf(intervals) : null,
            jumpLike: valid && writeToFirstMs <= 100 && spreadMs <= 30, paced: Boolean(paced),
            matchesSmoothRate: Boolean(smoothRate && resolvesRate(smoothRate)) };
    });
    const [baseline, jump, smooth2, smooth4, slow, fast] = observations;
    const invalid = observations.find(row => row.reason);
    if (invalid) return { outcome: 'inconclusive', reason: invalid.id + ': ' + invalid.reason, observations };
    if (!(baseline.jumpLike && jump.jumpLike && slow.paced && fast.paced)) {
        return { outcome: 'inconclusive', reason: 'baseline, jump or one of the two paced presentation controls failed', observations };
    }
    if (smooth2.matchesSmoothRate && smooth4.matchesSmoothRate) {
        return { outcome: 'supported', reason: 'both smooth cadences and jump matched the VT510 reference', observations };
    }
    const unchanged = [smooth2, smooth4].every(row => row.jumpLike
        && Math.abs(row.writeToFirstMs - jump.writeToFirstMs) <= 30
        && Math.abs(row.writeToFirstMs - baseline.writeToFirstMs) <= 30);
    return { outcome: unchanged ? 'unsupported' : 'inconclusive',
        reason: unchanged ? 'both smooth requests presented with the baseline and jump cadence'
            : 'smooth presentation differed without resolving both reference rates', observations };
}
