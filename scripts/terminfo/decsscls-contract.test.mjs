import assert from 'node:assert/strict';
import test from 'node:test';
import { burst, gradePresentation, groups, hash, holdMs, numberedWrites, prepare, readBands, verifyTrialTiming } from './decsscls-contract.mjs';
import { rgbaPng } from './fixtures/static-images-journal.mjs';

const rows = 20;
const band = (color, y) => ({ color, x: 6, y, end: y + 9 });
const times = [null, null, null, null, 9, 18];

function run(rates = times) {
    const records = [], pairs = [];
    for (const [index, group] of groups.entries()) {
        const startMs = 3000 * (index + 1), anchor = band(-(index + 1), 50);
        const rate = rates[index], arm = { atMs: startMs - 100 };
        const writes = (group.rate ? numberedWrites : [burst]).map((bytes, offset) => ({
            startMs: startMs + (group.rate ? offset * 1000 / group.rate : 0), sha256: hash(bytes),
        })).map(write => ({ ...write, endMs: write.startMs + 1 }));
        pairs.push({ arm, trial: { writes, fenceMs: writes.at(-1).endMs + 1, endMs: startMs + holdMs } });
        records.push({ displayMs: startMs - 20, bands: [anchor] });
        for (let count = rate ? 1 : 12; count <= 12; count++) {
            const delay = rate ? 1000 * (count - 1) / rate : 0;
            const visible = Array.from({ length: count }, (_, n) => band(n + 1, 50 + (rows - 1 - count + n) * 20));
            records.push({ displayMs: startMs + 20 + delay, bands: [anchor, ...visible] });
        }
    }
    return { records, pairs };
}
const result = ({ records, pairs }) => gradePresentation(records, pairs, rows);

test('VT510 speed classes keep the literal space and send one identical numbered burst', () => {
    for (const [index, ps] of [[1, 9], [2, 0], [3, 4]]) assert.ok(prepare(rows, index).endsWith('\x1b[' + ps + ' p'));
    for (const index of [0, 4, 5]) assert.doesNotMatch(prepare(rows, index), /\x1b\[\d+ p/);
    assert.equal(numberedWrites.length, 12);
    assert.equal(burst, numberedWrites.join(''));
    assert.deepEqual([...burst.matchAll(/ROW-(\d\d)/g)].map(match => Number(match[1])), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
});

test('jump-like trials settle unsupported only if both paced controls resolve their rates', () => {
    const actual = result(run());
    assert.equal(actual.outcome, 'unsupported');
    assert.deepEqual(actual.observations.map(row => row.distinctFrames), [1, 1, 1, 1, 12, 12]);
    assert.equal(result(run([null, null, null, null, 9, 9])).outcome, 'inconclusive');
    assert.equal(result(run([null, null, null, null, null, null])).outcome, 'inconclusive');
    assert.equal(result(run([null, null, 9, null, 9, 18])).outcome, 'inconclusive');
    assert.equal(result(run([null, null, 9, 18, 9, 18])).outcome, 'supported');
});

test('missing, duplicated, reordered and stale visible rows never prove a verdict', () => {
    for (const mutate of [
        frame => frame.bands.splice(6, 1),
        frame => frame.bands.splice(6, 0, frame.bands[5]),
        frame => { [frame.bands[6], frame.bands[7]] = [frame.bands[7], frame.bands[6]]; },
        frame => { frame.displayMs -= 40; },
    ]) {
        const data = run();
        mutate(data.records[5]);
        assert.match(result(data).reason, /^smooth-2:/);
    }
});

test('a complete ordered write journal and a distinct later fence are required', () => {
    const { arm, trial } = run().pairs[0];
    assert.equal(verifyTrialTiming(trial, groups[0], arm.atMs, trial.endMs + 1), trial.writes[0].startMs);
    assert.throws(() => verifyTrialTiming({ ...trial, fenceMs: trial.writes[0].startMs }, groups[0], arm.atMs, trial.endMs + 1), /fence/);
    assert.throws(() => verifyTrialTiming({ ...trial, writes: [{ ...trial.writes[0], sha256: hash('fake') }] },
        groups[0], arm.atMs, trial.endMs + 1), /fixture write/);
});

test('lossless stripe decodes spatially distinct row copies and requires parity and three scanlines', () => {
    const width = 100, height = 32;
    const rgba = Buffer.alloc(width * height * 4);
    for (let i = 3; i < rgba.length; i += 4) rgba[i] = 255;
    const paint = (code, top, count) => {
        for (let y = top; y < top + count; y++) {
            for (const [offset, bit] of [...code].entries()) {
                if (bit === '1') for (let x = 4 + 7 * offset; x < 11 + 7 * offset; x++) rgba.fill(255, 4 * (y * width + x), 4 * (y * width + x) + 3);
            }
        }
    };
    paint('110100010011', 3, 3); // Anchor id 17 with even parity.
    paint('110001111011', 8, 5); // Row 7 with odd parity.
    paint('110001111011', 16, 3);
    paint('110001110011', 22, 3); // Corrupt parity.
    paint('110001111011', 27, 2); // Row has yet to cover three scanlines.
    const png = rgbaPng(width, height, rgba);
    assert.deepEqual(readBands(png, [width, height]), [
        { color: -1, x: 4, y: 3, end: 5 }, { color: 7, x: 4, y: 8, end: 12 }, { color: 7, x: 4, y: 16, end: 18 },
    ]);
    assert.throws(() => readBands(png, [width, height + 1]), /crop geometry/);
});
