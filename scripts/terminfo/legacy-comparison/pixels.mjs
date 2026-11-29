import { decodeCapturePng } from '../pixels-png.mjs';

const colors = { red: 4, yellow: 6, blue: 1, cyan: 3, green: 2, magenta: 5 };

export function inspectImage(bytes) {
    const { width, height, pixels } = decodeCapturePng(bytes);
    return { width, height, ...scan(pixels, width, height) };
}

function channel(value) {
    if (value <= 140) return 0;
    if (value >= 183) return 1;
    return -1;
}

function colorAt(pixels, offset) {
    if (pixels[offset + 3] < 250) return 0;
    const r = channel(pixels[offset]), g = channel(pixels[offset + 1]), b = channel(pixels[offset + 2]);
    return r < 0 || g < 0 || b < 0 ? 0 : r * 4 + g * 2 + b;
}

function numberedLine(runs, i) {
    const start = runs[i];
    if (start.color !== colors.cyan) return null;
    const unit = start.width;
    let number = 0;
    let bits = 0;
    let x = start.x + unit;
    for (const run of runs.slice(i + 1)) {
        const length = Math.round(run.width / unit);
        if (!fitsBitRun(run, x, unit, length)) return null;
        if (run.color === colors.cyan) return finishLine(number, bits, length);
        if (run.color !== colors.green && run.color !== colors.magenta) return null;
        bits += length;
        if (bits > 8) return null;
        number <<= length;
        if (run.color === colors.magenta) number += (1 << length) - 1;
        x += run.width;
    }
    return null;
}

function fitsBitRun(run, x, unit, length) {
    return length >= 1 && Math.abs(x - run.x) <= 2 && Math.abs(run.width - length * unit) <= 4;
}

function finishLine(number, bits, length) {
    return bits === 8 && length === 1 ? number : null;
}

function scanline(pixels, width, y) {
    const runs = [];
    let start = 0;
    let last = 0;
    for (let x = 0; x <= width; x++) {
        const color = x < width ? colorAt(pixels, (y * width + x) * 4) : 0;
        if (color === last) continue;
        if (last && last !== 7 && x - start >= 8) runs.push({ x: start, width: x - start, color: last });
        start = x;
        last = color;
    }
    return runs;
}

function collectBands(runs, y, lines, marks, latest) {
    for (const [i, run] of runs.entries()) {
        const number = numberedLine(runs, i);
        const { x, width } = run;
        if (number !== null) {
            recordBand(lines, latest, 'line', { x, width, number }, y);
        } else {
            for (const name of Object.keys(marks)) {
                if (run.color === colors[name]) recordBand(marks[name], latest, name, { x, width }, y);
            }
        }
    }
}

function scan(pixels, width, height) {
    const marks = { red: [], yellow: [], blue: [] };
    const lines = [];
    const latest = new Map();
    for (let y = 0; y < height; y++) collectBands(scanline(pixels, width, y), y, lines, marks, latest);
    // A tag is a solid cell-height rectangle. Reject tiny edges and unrelated chrome.
    const solid = band => band.bottom - band.top >= 5;
    return {
        lines: lines.filter(solid),
        marks: Object.fromEntries(Object.entries(marks).map(([name, bands]) => [name, bands.filter(solid)])),
    };
}

function recordBand(bands, latest, kind, candidate, y) {
    const key = `${kind}:${candidate.x}:${candidate.width}:${candidate.number ?? ''}`;
    const prior = latest.get(key);
    if (prior?.bottom === y - 1) {
        prior.bottom = y;
    } else {
        const band = { ...candidate, top: y, bottom: y };
        bands.push(band);
        latest.set(key, band);
    }
}
