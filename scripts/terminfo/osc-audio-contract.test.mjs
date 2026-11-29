import assert from 'node:assert/strict';
import test from 'node:test';
import { fixturePaths, gradeAudio, homeAndErase, player, query, request, syntheticWav } from './osc-audio-contract.mjs';
import { validateActions } from './osc-audio-owned.mjs';

const root = '/private/fixture';
const [fixture] = fixturePaths(root);

function exchange(writes, cpr, sent, nonces) {
    const barrier = nonces.map(n => '\x1b[?' + n + ';0$y').join('');
    const hex = cpr ? '1b5b313b3152' : '';
    return { writes, query: cpr, sent, fenced: sent + 9,
        sample: { hex, byteLength: hex.length / 2, barrier, nonces },
        attempt: { hex: hex + Buffer.from(barrier).toString('hex'), fenceRequested: true, completed: true, error: null, nonces } };
}

function trialFixture() {
    const actions = {
        baseline: { ...exchange([], undefined, 200, [35000, 35001]), start: 190, end: 2250 },
        before: { start: 2600, end: 3500, command: [player, fixture], code: 0 },
        trial: { ...exchange([homeAndErase, request], query, 3900, [36000, 36001]), end: 14000 },
        after: { start: 14400, end: 15400, command: [player, fixture], code: 0 },
    };
    const ready = { type: 'ready', exclusive: true, muted: false, stream: 0, channels: 2, transport: 1651274862,
        excludedProcesses: [], sampleRate: 48000, output: 1, systemOutput: 1, clockOffsetMs: 100 };
    const pulses = [[2640, 2820], [3000, 3260], [14460, 14640], [14820, 15080]];
    const frames = Array.from({ length: 1590 }, (_, i) => {
        const elapsed = i * 10 + 100;
        return [i * 10, i * 480, 480, pulses.some(([a, b]) => elapsed >= a && elapsed < b) ? 0.01 : 0];
    });
    const capture = { ready, finished: { type: 'finished', routeChanged: false, invalid: false,
        clockOffsetMs: 100, output: 1, systemOutput: 1, frames } };
    return { actions, capture };
}

test('the exact relative name resolves in the private root and sounds resources', () => {
    assert.deepEqual(fixturePaths(root), [root + '/bell.wav', root + '/sounds/bell.wav']);
    assert.equal(Buffer.from(request).toString('hex'), '1b5d3434303b62656c6c2e77617607');
    const wav = syntheticWav();
    assert.equal(wav.toString('ascii', 0, 4), 'RIFF');
    assert.equal(wav.toString('ascii', 8, 16), 'WAVEfmt ');
    assert.equal(wav.readUInt16LE(20), 1);
    assert.equal(wav.readUInt16LE(22), 1);
    assert.equal(wav.readUInt32LE(24), 48000);
    assert.equal(wav.readUInt16LE(34), 16);
    assert.equal(wav.readUInt32LE(40), 67200);
    assert.equal(wav.length, 67244);
});

test('quiet fenced trial is admissible with both same-path playback controls', () => {
    const { actions, capture } = trialFixture();
    validateActions(actions, actions.trial.attempt);
    const verdict = gradeAudio(actions, fixture, capture);
    assert.equal(verdict.outcome, 'unsupported');
    assert.deepEqual(verdict.controls, { before: true, after: true });
});

test('both controls must have a successful exit and the two-burst fixture envelope', () => {
    for (const phase of ['before', 'after']) {
        const { actions, capture } = trialFixture();
        const { start, end } = actions[phase];
        for (const row of capture.finished.frames) if (row[0] + 100 >= start && row[0] + 100 < end) row[3] = 0;
        assert.equal(gradeAudio(actions, fixture, capture).outcome, 'inconclusive');
        const fresh = trialFixture();
        fresh.actions[phase].code = '1';
        assert.equal(gradeAudio(fresh.actions, fixture, fresh.capture).outcome, 'inconclusive');
        delete fresh.actions[phase];
        assert.throws(() => gradeAudio(fresh.actions, fixture, fresh.capture));
    }
    const { actions, capture } = trialFixture();
    actions.before.command[1] = '/different/bell.wav';
    assert.throws(() => gradeAudio(actions, fixture, capture), /different file/);
});

test('failed fences or altered bytes cannot be admitted', () => {
    const { actions } = trialFixture();
    for (const phase of ['baseline', 'trial']) {
        const failed = structuredClone(actions);
        failed[phase].attempt.completed = false;
        assert.throws(() => validateActions(failed, failed.trial.attempt), /fence did not complete/);
    }
    const different = structuredClone(actions);
    different.trial.writes[1] = request.replace('bell', 'beep');
    assert.throws(() => validateActions(different, different.trial.attempt));
    assert.throws(() => validateActions(actions, { ...actions.trial.attempt, error: 'late input' }));
});

test('gaps, competing sound, route changes and capture failures leave playback inconclusive', () => {
    const mutations = [
        tap => tap.finished.frames.splice(750, 1),
        tap => tap.finished.frames[40][3] = 0.1,
        tap => tap.finished.frames[1200][3] = 0.1,
        tap => tap.finished.output = 2,
        tap => tap.finished.routeChanged = true,
        tap => tap.finished.clockOffsetMs += 400,
        tap => tap.error = 'capture access denied',
    ];
    for (const mutate of mutations) {
        const { actions, capture } = trialFixture();
        mutate(capture);
        assert.equal(gradeAudio(actions, fixture, capture).outcome, 'inconclusive');
    }
    const { actions, capture } = trialFixture();
    capture.ready.excludedProcesses = [12];
    assert.throws(() => gradeAudio(actions, fixture, capture), /excluded processes/);
    actions.trial.end = actions.trial.fenced + 9999;
    assert.throws(() => gradeAudio(actions, fixture, capture), /window too short/);
});
