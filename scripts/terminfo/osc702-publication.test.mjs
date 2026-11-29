import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { bare, explicit, planFor, verifyExchange } from './osc702-contracts.mjs';
import { deriveRun } from './osc702-owned.mjs';
import { buildPublication, publication, replayPinned, withRun } from './osc702-publication.mjs';

test('both OSC 702 measurements, their receipts and the pinned outcomes rederive', async () => {
    const { report, summary } = await buildPublication();
    assert.deepEqual(report, JSON.parse(readFileSync(join(publication, 'report.json'))));
    assert.deepEqual(summary, JSON.parse(readFileSync(join(publication, 'summary.json'))));
    const [row] = report.cases;
    assert.deepEqual(row.contractResult.spellings, { bare: 'unsupported', 'explicit-bel': 'supported', 'explicit-st': 'supported' });
    assert.equal(row.stock.fresh, null);
    assert.equal(row.pinned.terminal.observation.reason, 'no-response');
    assert.equal(row.pinned.termless.observation.reason, 'no-response');
});

test('the pinned replay refuses the explicit request and incomplete exchanges', async () => {
    const { report } = await buildPublication();
    const [terminal, termless, explicitQuery] = ['pinned-terminal', 'bare', 'explicit-bel'].map(stage => report.after.exchanges.find(row => row.stage === stage));
    await assert.rejects(replayPinned(terminal, explicitQuery));
    await assert.rejects(replayPinned({ ...terminal, completed: false }, termless));
    await assert.rejects(replayPinned({ ...terminal, raw: '' }, termless));
});

test('a repeated frame or wrong reply terminator does not satisfy the owned explicit contract', () => {
    const step = planFor('test').find(item => item.stage === 'explicit-bel');
    const oneReply = '\x1b]702;Ntilde 0.14.0\x07';
    const nonces = [40000, 40001];
    const sample = (raw, requestBytes = explicit) => [{ requestBytes, sample: {
        byteLength: raw.length, hex: Buffer.from(raw).toString('hex'), nonces,
        barrier: '\x1b[?40000;0$y\x1b[?40001;0$y',
    } }];
    const verify = raw => verifyExchange(step, sample(raw), new Set(), '0.14.0');
    assert.equal(verify(oneReply).verdict, 'supported');
    assert.equal(verify(oneReply + oneReply).verdict, 'inconclusive');
    assert.equal(verify(oneReply + oneReply).replyCount, 2);
    assert.equal(verify(oneReply.slice(0, -1) + '\x1b\\').verdict, 'inconclusive');
    assert.throws(() => verifyExchange(step, sample(oneReply, bare), new Set(), '0.14.0'), /query bytes/);
});

test('receipt derivation refuses title mutation and missing fences', () => {
    withRun('after', directory => {
        const file = join(directory, 'osc702-frames.jsonl');
        const original = readFileSync(file, 'utf8').trimEnd().split('\n').map(line => JSON.parse(line));
        const write = frames => writeFileSync(file, frames.map(frame => JSON.stringify(frame)).join('\n') + '\n');
        const frames = structuredClone(original);
        frames.find(frame => frame.stage === 'explicit-bel').metadata.oscTitle = 'mutated';
        write(frames);
        assert.throws(() => deriveRun(directory), /query changed cells, cursor, or pane metadata/);
        original.find(frame => frame.stage === 'bare').samples[0].sample.barrier = '';
        write(original);
        assert.throws(() => deriveRun(directory), /Invalid or incomplete owned routed-input evidence/);
    });
});
