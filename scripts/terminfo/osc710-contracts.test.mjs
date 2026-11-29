import assert from 'node:assert/strict';
import { test } from 'node:test';
import { exchangeResult, grades, planFor } from './osc710-contracts.mjs';

const steps = planFor('a'.repeat(32));
const queryBel = steps.find(step => step.stage === 'query-bel');
const querySt = steps.find(step => step.stage === 'query-st');
const delivery = steps.find(step => step.stage === 'control-before');
const expectedControls = { fontChanged: true, restored: true, statePreserved: true };

function frame(step, reply, nonces = [32768, 32769]) {
    return {
        requestBytes: step.request,
        metadata: { fontGeometry: { fontSizeDip: 16 }, cellGeometry: { renderScaling: 2, backingScale: 2 } },
        sample: { hex: Buffer.from(reply).toString('hex'), byteLength: reply.length, nonces,
            barrier: nonces.map(number => `\x1b[?${number};0$y`).join('') },
    };
}

test('OSC 710 freezes both BEL and ST requests and distinguishes empty replies from completed silence', () => {
    assert.deepEqual(steps.filter(step => step.kind === 'setter').map(step => step.request),
        ['\x1b]710;xft:Monaco\x07', '\x1b]710;xft:Monaco\x1b\\']);
    assert.equal(queryBel.request, '\x1b]710;?\x07');
    assert.equal(querySt.request, '\x1b]710;?\x1b\\');
    for (const [step, terminator] of [[queryBel, '\x07'], [querySt, '\x1b\\']]) {
        const observed = reply => exchangeResult(step, frame(step, reply), new Set()).observed;
        assert.equal(observed(''), 'completed-silence');
        assert.equal(observed('\x1b]710;' + terminator), 'empty-framed-reply');
        assert.equal(observed('\x1b]710;xft:Monaco' + terminator), 'font-description-reply');
        assert.equal(observed('\x1b]710;' + terminator + '\x1b]710;' + terminator), 'unexpected-bytes');
        assert.equal(observed('\x1b]710;'), 'unexpected-bytes');
    }
});

test('wrong request, absent fence and duplicate fence cannot establish silence', () => {
    const sample = frame(queryBel, '');
    assert.throws(() => exchangeResult(querySt, sample, new Set()), /request/);
    assert.throws(() => exchangeResult(queryBel, { ...sample, sample: null }, new Set()));
    const used = new Set();
    exchangeResult(queryBel, sample, used);
    assert.throws(() => exchangeResult(queryBel, sample, used));
});

test('delivery needs the exact independently observed OSC 7770 reply', () => {
    const result = reply => exchangeResult(delivery, frame(delivery, reply), new Set()).observed;
    assert.equal(result('\x1b]7770;12\x07'), 'passed');
    assert.equal(result('\x1b]7770;11\x07'), 'failed');
    assert.equal(result('\x1b]7777;12\x07'), 'failed');
    assert.equal(result(''), 'failed');
});

test('failed controls and target outcomes degrade the affected grade', () => {
    const exchanges = steps.filter(step => step.kind).map(({ kind }) => ({
        kind, completed: true, observed: kind === 'delivery' ? 'passed' : 'completed-silence', fontUnchanged: true, stateUnchanged: true,
    }));
    assert.deepEqual(grades(exchanges, expectedControls), {
        query: 'unsupported', setter: 'unsupported', outcome: 'unsupported', deliveryPassed: true, fontChanged: true, restored: true,
    });
    for (const control of ['fontChanged', 'restored', 'statePreserved']) {
        assert.equal(grades(exchanges, { ...expectedControls, [control]: false }).outcome, 'inconclusive');
    }
    assert.equal(grades(exchanges, { ...expectedControls, fontChanged: false }).query, 'unsupported');
    assert.equal(grades(exchanges, { ...expectedControls, fontChanged: false }).setter, 'inconclusive');
    const changed = structuredClone(exchanges);
    changed.find(row => row.kind === 'setter').fontUnchanged = false;
    assert.equal(grades(changed, expectedControls).setter, 'inconclusive');
    for (const observed of ['empty-framed-reply', 'timeout']) {
        const changed = structuredClone(exchanges);
        Object.assign(changed.find(row => row.kind === 'query'), { observed, completed: observed !== 'timeout' });
        const result = grades(changed, expectedControls);
        assert.equal(result.query, 'inconclusive');
        assert.equal(result.setter, 'unsupported');
    }
    const missing = structuredClone(exchanges);
    missing.find(row => row.kind === 'delivery').observed = 'failed';
    assert.equal(grades(missing, expectedControls).query, 'inconclusive');
    assert.equal(grades(missing, expectedControls).setter, 'inconclusive');
});
