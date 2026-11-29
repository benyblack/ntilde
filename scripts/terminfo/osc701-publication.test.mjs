import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { da1 } from './device-identity-contracts.mjs';
import { classifyReply, gradeSetter, hex, planFor, verifyExchange } from './osc701-contracts.mjs';
import { deriveRun } from './osc701-owned.mjs';
import { buildPublication, publication, replayPinned, withRun } from './osc701-publication.mjs';

test('the real OSC 701 run, both grades and the unchanged pinned callbacks rederive', async () => {
    const { summary, report } = await buildPublication();
    assert.deepEqual(summary, JSON.parse(readFileSync(join(publication, 'summary.json'))));
    assert.deepEqual(report, JSON.parse(readFileSync(join(publication, 'report.json'))));
    const [row] = report.cases;
    assert.equal(row.contractResult.outcome, 'unsupported');
    assert.deepEqual(row.contractResult.query, { outcome: 'unsupported', exchanges: ['completed-silence', 'completed-silence'] });
    assert.equal(row.contractResult.setter.outcome, 'unsupported');
    assert.equal(row.pinned.terminal.observation.reason, 'no-response');
    assert.equal(row.pinned.termless.observation.reason, 'no-response');
    assert.equal(row.pinned.setter, null);
    assert.deepEqual([report.owned.decoding.before, report.owned.decoding.after, report.owned.decoding.restored,
        report.owned.decoding.alternateCells], ['é', 'é', 'é', 'Ã©']);
    assert.equal(row.stock.fresh, null);
    assert.equal(report.attempts.length, 3);
    const { historyGeneration } = report.owned.decoding;
    assert.ok(historyGeneration.afterControlReset > historyGeneration.initial);
    assert.equal(historyGeneration.final, historyGeneration.afterControlReset);
});

const plan = planFor('synthetic');
const step = stage => plan.find(item => item.stage === stage);
const sample = (step, raw) => ({ requestBytes: step.write, sample: {
    byteLength: Buffer.byteLength(raw), hex: hex(raw), nonces: [40000, 50000], barrier: '\x1b[?40000;0$y\x1b[?50000;0$y',
} });
const exchange = (stage, raw) => verifyExchange(step(stage), sample(step(stage), raw), new Set(), '0.14.0');

test('byte classification distinguishes completed silence, empty frames, payloads, and timeouts', () => {
    assert.equal(classifyReply(Buffer.alloc(0), false), 'timeout');
    assert.equal(classifyReply(Buffer.from('\x1b]701;'), false), 'timeout');
    assert.equal(exchange('explicit', '').kind, 'completed-silence');
    assert.equal(exchange('explicit', '\x1b]701;\x07').kind, 'framed-empty-reply');
    assert.equal(exchange('explicit', '\x1b]701;en_US.UTF-8\x1b\\').kind, 'locale-reply');
    assert.throws(() => exchange('explicit', '\x1b]701;en_US.UTF-8'), /partial/);
    assert.throws(() => exchange('explicit', '\x1b]701;\x07\x1b]701;\x07'), /duplicate/);
    assert.throws(() => exchange('delivery-before', ''), /delivery failed/);
    assert.throws(() => exchange('pinned-terminal', ''), /DA1 sentinel/);
    const used = new Set();
    verifyExchange(step('explicit'), sample(step('explicit'), ''), used, '0.14.0');
    assert.throws(() => verifyExchange(step('explicit'), sample(step('explicit'), ''), used, '0.14.0'), /Invalid or incomplete owned routed-input evidence/);
});

test('pinned code grades an empty frame invalid and refuses an incomplete or wrong exchange', async () => {
    const empty = '\x1b]701;\x07', reply = '\x1b]701;en_US.UTF-8\x07';
    const pinned = exchange('pinned-terminal', empty + da1), explicit = exchange('explicit', empty);
    const emptyGrade = await replayPinned(pinned, explicit);
    for (const result of [emptyGrade.terminal, emptyGrade.termless]) {
        assert.equal(result.observation.outcome, 'inconclusive');
        assert.equal(result.observation.reason, 'invalid-reply');
    }
    const localeGrade = await replayPinned(exchange('pinned-terminal', reply + da1), exchange('explicit', reply));
    assert.equal(localeGrade.terminal.observation.outcome, 'supported');
    assert.equal(localeGrade.termless.observation.outcome, 'supported');
    await assert.rejects(replayPinned({ ...pinned, completed: false }, explicit));
    await assert.rejects(replayPinned({ ...pinned, rawHex: pinned.replyHex }, explicit));
    await assert.rejects(replayPinned(pinned, { ...explicit, wireRequestHex: hex(step('setter').write) }));
});

test('the setter requires a discriminating baseline, an interpretable reading and restoration', () => {
    for (const stage of ['alternate-control', 'before-setter', 'after-setter', 'after-restore']) {
        assert.equal(hex(step(stage).write).slice(-8), '5bc3a95d');
    }
    const capture = exchange('setter', '');
    const decoding = { before: 'é', after: 'é', restored: 'é', alternateCells: 'Ã©' };
    assert.equal(gradeSetter(decoding, capture).outcome, 'unsupported');
    assert.equal(gradeSetter({ ...decoding, after: 'Ã©' }, capture).outcome, 'supported');
    assert.equal(gradeSetter({ ...decoding, alternateCells: 'é' }, capture).outcome, 'inconclusive');
    assert.equal(gradeSetter({ ...decoding, after: '�' }, capture).outcome, 'inconclusive');
    assert.equal(gradeSetter(decoding, { kind: 'timeout' }).outcome, 'inconclusive');
    assert.throws(() => gradeSetter({ ...decoding, restored: 'Ã©' }, capture), /did not restore/);
});

test('archive derivation rejects changed requests, missing fences, broken controls and cleanup failures', () => {
    withRun(directory => {
        const path = join(directory, 'osc701-frames.jsonl');
        const raw = readFileSync(path, 'utf8');
        const modify = (stage, change, diagnostic) => {
            const frames = raw.trimEnd().split('\n').map(line => JSON.parse(line));
            change(frames.find(frame => frame.stage === stage));
            writeFileSync(path, frames.map(frame => JSON.stringify(frame)).join('\n') + '\n');
            assert.throws(() => deriveRun(directory), diagnostic);
        };
        modify('setter', frame => { frame.requestBytes = step('explicit').write; }, /exchange request differs/);
        modify('explicit', frame => { frame.sample.barrier = ''; }, /Invalid or incomplete owned routed-input evidence/);
        modify('start', frame => { frame.localeControls[1].outputHex = 'c3a9'; }, /independent decode control differs/);
        modify('control-reset', frame => { frame.metadata.buffer.historyGeneration = 0; }, /history generation/);
        modify('after-setter', frame => { frame.screen.lines[3] = 'A[Ã©]'; }, /paired snapshot/);
        writeFileSync(path, raw);
        writeFileSync(join(directory, 'osc701-abort.json'), '{}');
        assert.throws(() => deriveRun(directory), /aborted collection/);
    });
});
