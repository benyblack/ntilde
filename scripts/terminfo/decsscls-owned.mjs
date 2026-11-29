import assert from 'node:assert/strict';
import { appendFileSync, existsSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { OwnedCellObserver, screenSnapshot } from './agent-observer.mjs';
import { clockMs, expectedLines, finalCursorColumn, gradePresentation, groups, hash, prefix, prepare, readBands, restore, scope, verifyTrialTiming } from './decsscls-contract.mjs';
import { compileWindowObserver, frameDirectory, nativeFile, startWindowObserver } from './decsscls-native.mjs';
import { verifyControl } from './sixel-reports-contracts.mjs';
import { verifyDirectReportCleanup, verifySeal } from './sixel-reports-owned.mjs';
import { pristineImageBaseline, validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';

export { prefix, scope };
export const workerFile = 'decsscls-worker.mjs';
export const imageOwnership = true;
const actionsFile = 'presentation-actions.jsonl';
const nativeJournal = frameDirectory + '/native-frames.jsonl';
export const receiptFile = 'presentation-receipt.json';
const screenOf = screen => screenSnapshot(screen, false, true, true, true, true);
const requirePane = (condition, reason) => assert.ok(condition, reason);

export async function withFixture(run, collect) {
    run.windowObserver = compileWindowObserver(run);
    let value, failure;
    try { value = await collect(); }
    catch (error) { failure = { error }; }
    try { await stopWindow(run); }
    catch (error) {
        if (failure && failure.error !== error) {
            throw new AggregateError([failure.error, error], 'Presentation collection and native observer cleanup failed');
        }
        throw error;
    }
    if (failure) throw failure.error;
    return value;
}

function stopWindow(run) {
    // Interruption can start cleanup while the worker's seal request is still in flight.
    run.windowStop ??= run.windowCapture?.stop();
    return run.windowStop;
}

const stages = ['start', ...groups.flatMap(({ id }) => ['arm:' + id, 'trial:' + id]), 'seal'];
function expectFixture(screen, index, written, initial) {
    assert.deepEqual(screen.lines, expectedLines(initial.rows, index, written), 'fixture lines missing, duplicated or out of order');
    const { cursorRow, cursorCol, cursorVisible, bufferState } = screen;
    assert.ok(screen.rows === initial.rows && screen.cols === initial.cols && cursorRow === initial.rows - 2
        && cursorCol === (written ? finalCursorColumn : 0) && !cursorVisible && bufferState.scrollTop === 1
        && bufferState.scrollBottom === initial.rows - 2 && bufferState.alternateScreen && bufferState.scrollbackLines === 0
        && !bufferState.pendingWrap && !bufferState.originMode && !bufferState.insertMode && bufferState.autoWrap,
    'fixture geometry, cursor or mode changed');
}

function verifySetup(exchange, expected, previous, observed, used) {
    assert.equal(exchange.bytes, expected, 'fixture setup or restoration bytes differ');
    assert.ok(Number.isFinite(exchange.startMs) && Number.isFinite(exchange.fenceMs)
        && previous <= exchange.startMs && exchange.startMs <= exchange.fenceMs && exchange.fenceMs <= observed,
    'setup is outside the parent observation window');
    verifyControl(exchange.sample, used);
}

function verifyStage(entry, stage, stagesSoFar, used) {
    const screen = screenOf(entry.screen), previous = stagesSoFar.at(-1), initial = stagesSoFar[0] ?? entry;
    assert.ok(entry.stage === stage && !entry.error && entry.paneId === initial.paneId && Number.isFinite(entry.atMs)
        && (previous?.atMs ?? 0) < entry.atMs && Date.parse(previous?.ownership.at ?? entry.ownership.at) <= Date.parse(entry.ownership.at),
    'stale, changed or incomplete pane journal');
    validateImageOwnership(entry.ownership, initial.ownership, screen);
    if (stage === 'start') {
        assert.ok(screen.rows >= 15 && screen.cols >= 32 && pristineImageBaseline(screen), 'pane needs a pristine grid with room to retain all 12 scrolled rows');
    } else if (stage === 'seal') {
        verifySetup(entry.restoration, restore(initial.screen.cursorVisible), previous.atMs, entry.atMs, used);
        verifySeal({ attempts: entry.attempt }, entry.restoration);
        assert.deepEqual(screen, initial.screen, 'original pane cells, geometry or modes were not restored');
    } else {
        const index = groups.findIndex(group => stage.endsWith(':' + group.id)), written = stage.startsWith('trial:');
        expectFixture(screen, index, written, initial.screen);
        if (written) {
            verifyTrialTiming(entry.trial, groups[index], previous.atMs, entry.atMs);
            verifyControl(entry.trial.sample, used);
        } else {
            verifySetup(entry.setup, prepare(initial.screen.rows, index), previous.atMs, entry.atMs, used);
        }
    }
}

export class Collection {
    constructor(run) {
        this.run = run;
        this.entries = [];
        this.used = new Set();
        this.observer = new OwnedCellObserver({ appData: run.appData, ownerPid: run.app.pid, profileName: run.profileName,
            includeCellDetails: true, includeCursorMode: true, includeOverline: true, includeBufferState: true });
    }

    get restored() { return this.entries.length === stages.length; }

    async observe(request, budget, ownership) {
        const kind = request.kind.slice(prefix.length);
        const stage = kind + (request.id ? ':' + request.id : '');
        assert.ok(!this.busy && stages[this.entries.length] === stage, 'unexpected presentation stage');
        this.busy = true;
        const entry = { stage, ownership };
        try {
            if (stage === 'start') {
                this.run.windowCapture = startWindowObserver(this.run);
                await this.run.windowCapture.ready();
            }
            entry.screen = await this.observer.capture(budget);
            entry.paneId = this.observer.paneId;
            entry.atMs = clockMs();
            if (kind === 'arm') entry.setup = request.setup;
            if (kind === 'trial') entry.trial = request.trial;
            if (kind === 'seal') Object.assign(entry, { restoration: request.restoration, attempt: request.attempt });
            verifyStage(entry, stage, this.entries, this.used);
            if (kind === 'seal') await stopWindow(this.run);
            this.entries.push(entry);
            return stage === 'start' ? { rows: entry.screen.rows, cursorVisible: entry.screen.cursorVisible } : {};
        } catch (error) {
            entry.error = error.message;
            throw error;
        } finally {
            this.busy = false;
            appendFileSync(join(this.run.output, actionsFile), JSON.stringify(entry) + '\n', { mode: 0o600 });
        }
    }
}

function verifyNativeSession(capture, ownerPid, startMs, sealMs) {
    const [ready, stopped, ...extra] = capture.stdout.trimEnd().split('\n').map(line => JSON.parse(line));
    assert.ok(!extra.length && ready.stage === 'ready' && stopped.stage === 'stopped'
        && /^[a-f\d]{64}$/.test(capture.executableSha256) && capture.exit?.code === 0 && !capture.stderr && !capture.spawnError
        && ready.window.length === 6 && ready.window.every(Number.isSafeInteger) && ready.window[1] === ownerPid
        && ready.window[0] > 0 && ready.window[4] > 0 && ready.window[5] > 0
        && ready.configuredSize.length === 2 && ready.configuredSize.every(value => Number.isSafeInteger(value) && value > 0 && value <= 8192),
    'native capture identity is incomplete');
    assert.deepEqual(stopped.window, ready.window, 'native window moved, resized or changed identity');
    const timeline = [capture.requestedMs, ready.nowMs, capture.readyMs, startMs, sealMs,
        capture.stopRequestedMs, stopped.nowMs, capture.stoppedMs];
    assert.ok(timeline.every((time, index) => Number.isFinite(time) && (!index || time >= timeline[index - 1])),
        'native and PTY clocks do not share the required monotonic timebase');
    assert.ok([ready.clockOffsetMs, stopped.clockOffsetMs].every(Number.isFinite)
        && Math.abs(stopped.clockOffsetMs - ready.clockOffsetMs) < 2, 'native timebase changed during the measurement');
    return { ready, stopped };
}

function verifyFrameClock(record, clockOffsetMs, priorDisplayMs) {
    assert.ok(Number.isFinite(record.displayAbsoluteMs) && Number.isFinite(record.displayMs)
        && Math.abs(record.displayMs - record.displayAbsoluteMs - clockOffsetMs) < 0.01
        && record.displayMs > priorDisplayMs
        && record.displayMs <= record.callbackMs + 5 && record.callbackMs - record.displayMs <= 65,
    'presentation time was stale, nonmonotonic or delayed');
}

function verifyCallbackJournal(records, requestedMs, readyMs, stoppedMs) {
    let startupSuspensionMs = -Infinity, previousMs = requestedMs;
    for (const [index, record] of records.entries()) {
        const startupSuspension = record.status === 3 && record.callbackMs < readyMs;
        assert.ok(record.index === index && (startupSuspension || [0, 1, 4, 5].includes(record.status))
            && Number.isFinite(record.callbackMs) && record.callbackMs >= previousMs
            && record.callbackMs <= stoppedMs, 'native stream was interrupted or lost its callback clock');
        if (record.status !== 0) assert.equal(Object.keys(record).length, 3, 'non-frame sample contains pixels');
        if (startupSuspension) startupSuspensionMs = record.callbackMs;
        previousMs = record.callbackMs;
    }
    return startupSuspensionMs;
}

function readNative(output, context, entries) {
    const capture = json(output, nativeFile);
    const { ready, stopped } = verifyNativeSession(capture, context.ownerPid, entries[0].atMs, entries.at(-1).atMs);
    const records = journal(output, nativeJournal), pngs = [], complete = [];
    assert.ok(records.length === stopped.callbacks && records.length <= 1800 && stopped.images <= 400, 'native journal is incomplete');
    const startupSuspensionMs = verifyCallbackJournal(records, capture.requestedMs, ready.nowMs, stopped.nowMs);
    let geometry, bands;
    for (const record of records) {
        if (record.status !== 0) continue;
        const file = 'frame-' + String(pngs.length).padStart(4, '0') + '.png';
        verifyFrameClock(record, ready.clockOffsetMs, complete.at(-1)?.displayMs ?? capture.requestedMs - 50);
        assert.deepEqual(record.size, ready.configuredSize, 'native frame size changed');
        assert.ok(record.content.length === 4 && record.content.every(Number.isFinite)
            && record.content[2] > 0 && record.content[3] > 0 && record.scale > 0 && record.scale <= 4, 'native content geometry is invalid');
        const current = { rect: record.content, scale: record.scale };
        geometry ??= current;
        assert.deepEqual(current, geometry, 'native content geometry changed');
        const path = frameDirectory + '/' + record.file;
        if (record.file === file) {
            pngs.push(path);
            bands = readBands(read(output, path), record.size);
        } else assert.equal(path, pngs.at(-1), 'unexpected presentation image reference');
        complete.push({ displayMs: record.displayMs, bands });
    }
    assert.ok(complete.length === stopped.frames && pngs.length === stopped.images, 'native frame or image count differs');
    assert.deepEqual(new Set(readdirSync(join(output, frameDirectory))), new Set(['native-frames.jsonl', ...pngs.map(file => file.split('/')[1])]),
        'unaccounted or missing presentation frames');
    const first = complete.findLast(frame => frame.displayMs > startupSuspensionMs && frame.displayMs < entries[1].setup.startMs);
    const last = complete.at(-1);
    assert.ok(first && !first.bands.length && last?.displayMs >= entries.at(-1).restoration.startMs && !last.bands.length,
        'original native fixture area or its restoration was not observed');
    return { complete, pngs, capture: { executableSha256: capture.executableSha256, window: ready.window,
        size: ready.configuredSize, geometry, callbacks: records.length, frames: complete.length } };
}

export function deriveRun(output) {
    const entries = journal(output, actionsFile), context = json(output, 'context.json');
    verifyDirectReportCleanup(output, context, entries, { scope, require: requirePane, allowAct: false });
    assert.ok(/^[a-f\d]{32}$/.test(context.runId), 'invalid run identity');
    assert.equal(entries.length, stages.length, 'incomplete presentation stage journal');
    const used = new Set();
    entries.forEach((entry, index) => verifyStage(entry, stages[index], entries.slice(0, index), used));
    const { complete, pngs, capture } = readNative(output, context, entries);
    const pairs = groups.map((_, index) => ({ arm: entries[2 * index + 1], trial: entries[2 * index + 2].trial }));
    const screen = entries[0].screen;
    const effect = gradePresentation(complete, pairs, screen.rows);
    const files = Object.fromEntries([actionsFile, nativeFile, nativeJournal, ...pngs, 'context.json', 'initial-settings.json',
        'source-snapshot.json', 'ownership-proof.json'].map(file => [file, hash(read(output, file))]));
    assert.equal(files['source-snapshot.json'], context.sourceSnapshotManifestSha256);
    assert.equal(files['initial-settings.json'], context.initialSettingsSha256);
    return { context, screen, capture, effect, receipt: { schemaVersion: 1, suiteId: scope.id, runId: context.runId,
        paneId: entries[0].paneId, fixtureRemoved: true, files } };
}

export function completeReceipt(output, scratch) {
    assert.ok(!existsSync(scratch), 'fixture remains');
    const { effect, receipt } = deriveRun(output);
    writeFileSync(join(output, receiptFile), JSON.stringify(receipt, null, 2) + '\n', { flag: 'wx', mode: 0o600 });
    return { verdict: effect };
}

export function verifyReceipt(output) {
    const derived = deriveRun(output);
    assert.deepEqual(json(output, receiptFile), derived.receipt, 'presentation receipt binding differs');
    return derived;
}
