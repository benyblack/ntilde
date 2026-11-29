import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { posix } from 'node:path';
import { validateInputBytes } from './input-state.mjs';

export const caseIds = ['extensions.osc440-audio'];
export const suiteId = 'ntilde-owned-osc440-audio-v1';
export const contractsVersion = 1;
export const scope = { id: suiteId, persistence: 'Off', deadlineMs: 60000 };
export const homeAndErase = '\x1b[1;1H\x1b[2K';
export const request = '\x1b]440;bell.wav\x07';
export const query = '\x1b[6n';
export const filename = 'bell.wav';
export const player = '/usr/bin/afplay';
export const baselineMs = 2000;
export const trialMs = 10000;
export const guardMs = 300;
export const clockMs = () => Number(process.hrtime.bigint()) / 1e6;
export const hash = bytes => createHash('sha256').update(bytes).digest('hex');

const sampleRate = 48000;
const pulses = [[0, 180], [360, 620]];
const fixtureMs = 700;

export function syntheticWav() {
    const samples = Buffer.alloc(sampleRate * fixtureMs / 1000 * 2);
    for (const [start, end] of pulses) {
        for (let frame = start * 48; frame < end * 48; frame++) {
            const phase = frame % 48;
            let triangle = 24 - phase;
            if (phase < 12) triangle = phase;
            else if (phase >= 36) triangle = phase - 48;
            const envelope = Math.min(240, frame - start * 48, end * 48 - frame);
            samples.writeInt16LE(Math.trunc(triangle * envelope * 32 / 240), frame * 2);
        }
    }
    const header = Buffer.from('524946460000000057415645666d742010000000010001000000000000000000020010006461746100000000', 'hex');
    header.writeUInt32LE(samples.length + 36, 4);
    header.writeUInt32LE(sampleRate, 24);
    header.writeUInt32LE(sampleRate * 2, 28);
    header.writeUInt32LE(samples.length, 40);
    return Buffer.concat([header, samples]);
}

export function fixturePaths(root) {
    // Receipt validation on Windows must preserve the recorded macOS paths.
    return [posix.join(root, filename), posix.join(root, 'sounds', filename)];
}

export function validateExchange(action, writes, cpr, used) {
    assert.deepEqual(action.writes, writes);
    assert.equal(action.query, cpr);
    assert.ok(Number.isFinite(action.sent) && Number.isFinite(action.fenced) && action.sent <= action.fenced);
    const expected = cpr ? Buffer.from('\x1b[1;1R').toString('hex') : '';
    assert.ok(action.attempt?.completed && action.attempt.fenceRequested && action.attempt.error === null, 'fence did not complete');
    validateInputBytes(action.sample, expected, used);
    const { sample } = action;
    assert.deepEqual(action.attempt, { hex: sample.hex + Buffer.from(sample.barrier).toString('hex'), nonces: sample.nonces,
        fenceRequested: true, completed: true, error: null });
}

function playWindow(control, fixture) {
    assert.ok(Number.isFinite(control.start) && Number.isFinite(control.end) && control.end > control.start, 'missing playback timing');
    assert.deepEqual(control.command, [player, fixture], 'playback used a different file or player');
    assert.ok(control.code === 0 || typeof control.code === 'string');
    return control;
}

function expectPhases(actions, fixture) {
    const { baseline, before, trial, after } = actions;
    assert.ok([baseline.start, baseline.end, trial.end].every(Number.isFinite));
    const windows = [baseline, playWindow(before, fixture), { start: trial.sent, end: trial.end }, playWindow(after, fixture)];
    assert.ok(baseline.end - baseline.start >= baselineMs && trial.end - trial.fenced >= trialMs, 'observation window too short');
    assert.ok(baseline.sent >= baseline.start && baseline.fenced <= baseline.end);
    for (let i = 1; i < windows.length; i++) {
        assert.ok(windows[i].start >= windows[i - 1].end + guardMs, 'overlapping audio phases');
    }
    return windows;
}

// The thresholds and envelope match are fixed before collection. The two bursts
// distinguish the fixture from single notifications in the playback windows.
const quietPeak = 0.0001;
const controlPeak = 0.001;
function readFrames(frames, rate, offset) {
    assert.ok(Array.isArray(frames) && frames.length <= 16384);
    return frames.map(([start, sample, count, peak], index) => {
        assert.ok([start, sample, peak].every(Number.isFinite) && peak >= 0 && peak <= 4
            && Number.isSafeInteger(count) && count > 0, 'invalid tap buffer');
        const end = start + 1000 * count / rate;
        const previous = frames[index - 1];
        const continuous = !previous || (sample === previous[1] + previous[2] && start > previous[0]
            && Math.abs(start - previous[0] - 1000 * previous[2] / rate) <= 2);
        return { start: start + offset, end: end + offset, peak, continuous };
    });
}

function peakOf(frames) {
    return frames.reduce((peak, frame) => Math.max(peak, frame.peak), 0);
}

function heardFixture(frames, control) {
    if (control.code !== 0 || control.end - control.start < fixtureMs) return false;
    const loud = frames.filter(frame => frame.peak >= controlPeak);
    const first = loud[0]?.start;
    if (first === undefined || first < control.start - 20 || first > control.start + 1000) return false;
    const inPulse = offset => pulses.some(([start, end]) => offset >= start - 30 && offset <= end + 30);
    return loud.every(frame => inPulse(frame.start - first))
        && pulses.every(([start, end]) => loud.filter(frame => frame.start >= first + start - 30
            && frame.start <= first + end + 30).reduce((duration, frame) => duration + frame.end - frame.start, 0) >= end - start - 45)
        && frames.every(frame => frame.peak <= quietPeak || inPulse(frame.start - first));
}

export function gradeAudio(actions, fixture, capture) {
    const [baseline, before, trial, after] = expectPhases(actions, fixture);
    if (capture.error) return { outcome: 'inconclusive', reason: 'Audio capture unavailable', diagnostic: capture.error };
    const { ready, finished } = capture;
    assert.equal(ready.type, 'ready');
    assert.equal(finished.type, 'finished');
    assert.ok(ready.exclusive === true && ready.muted === false && ready.stream === 0, 'capture was not an unmuted device tap');
    assert.deepEqual(ready.excludedProcesses, [], 'audio tap excluded processes');
    assert.ok(Number.isSafeInteger(ready.output) && ready.output > 0);
    assert.ok(Number.isSafeInteger(ready.channels) && ready.channels > 0 && ready.channels <= 32);
    assert.ok(Number.isFinite(ready.sampleRate) && ready.sampleRate >= 8000 && ready.sampleRate <= 384000);
    if (ready.output !== ready.systemOutput || ready.output !== finished.output || ready.output !== finished.systemOutput
        || finished.routeChanged !== false || finished.invalid !== false) return { outcome: 'inconclusive', reason: 'Audio route or capture changed' };

    assert.ok([ready.clockOffsetMs, finished.clockOffsetMs].every(offset => Number.isFinite(offset) && offset >= 0));
    if (Math.abs(ready.clockOffsetMs - finished.clockOffsetMs) > 2) return { outcome: 'inconclusive', reason: 'Audio and PTY clocks diverged' };
    const frames = readFrames(finished.frames, ready.sampleRate, ready.clockOffsetMs);
    const select = ({ start, end }) => frames.filter(frame => frame.end > start && frame.start < end);
    const covered = select({ start: baseline.start, end: after.end + guardMs });
    if (!covered.length || covered[0].start > baseline.start || covered.at(-1).end < after.end + guardMs
        || covered.slice(1).some(frame => !frame.continuous)) return { outcome: 'inconclusive', reason: 'Incomplete timed capture' };

    const baselineFrames = select(baseline), trialFrames = select(trial);
    const controlFrames = control => select({ start: control.start - 20, end: control.end + guardMs });
    const controls = { before: heardFixture(controlFrames(before), before), after: heardFixture(controlFrames(after), after) };
    const playbackFrames = new Set([...controlFrames(before), ...controlFrames(after)]);
    const otherPeak = peakOf(covered.filter(frame => !playbackFrames.has(frame)));
    const details = { controls, baselinePeak: peakOf(baselineFrames), trialPeak: peakOf(trialFrames), otherPeak,
        observationAfterFenceMs: trial.end - actions.trial.fenced, sampleRate: ready.sampleRate, channels: ready.channels,
        transport: ready.transport, stream: ready.stream, excludedProcesses: ready.excludedProcesses };
    if (!controls.before || !controls.after) return { outcome: 'inconclusive', reason: 'Both playback controls must be detected', ...details };
    if (otherPeak > quietPeak || details.baselinePeak > quietPeak || details.trialPeak > quietPeak) {
        return { outcome: 'inconclusive', reason: 'Audio above the quiet threshold cannot be attributed', ...details };
    }
    return { outcome: 'unsupported', reason: 'No attributable playback under the tested policy', ...details };
}
