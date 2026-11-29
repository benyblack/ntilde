import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { appendFileSync, existsSync, linkSync, mkdirSync, realpathSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { OwnedCellObserver, screenSnapshot } from './agent-observer.mjs';
import { compileTap, startTap } from './osc-audio-capture.mjs';
import { filename, fixturePaths, gradeAudio, hash, homeAndErase, query, request, scope, syntheticWav, validateExchange } from './osc-audio-contract.mjs';
import { validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';

export { scope };
export const workerFile = 'osc-audio-worker.mjs';
export const prefix = 'audio-';
export const imageOwnership = true;
export const appWorkingDirectory = run => run.scratch;
const stages = ['start', 'baseline', 'before', 'trial', 'after', 'seal'];
const log = 'audio-actions.jsonl';
const captureFile = 'audio-capture.json';
export const receiptFile = 'audio-receipt.json';
const save = (dir, file, bytes) => writeFileSync(join(dir, file), bytes, { mode: 0o600, flag: 'wx' });
const saveJson = (dir, file, value) => save(dir, file, JSON.stringify(value) + '\n');

export function prepareSettings(settings) {
    settings.BellAudioEnabled = true;
    settings.BellVisualEnabled = true;
}

export async function withFixture(run, collect) {
    const [relative, soundResource] = fixturePaths(run.scratch), bytes = syntheticWav();
    save(run.scratch, filename, bytes);
    mkdirSync(dirname(soundResource), { mode: 0o700 });
    linkSync(relative, soundResource);
    save(run.output, filename, bytes);
    run.audioExecutable = compileTap(run.scratch);
    let result, failure;
    try { result = await collect(); }
    catch (error) { failure = { error }; }

    try {
        if (run.audioTap) saveJson(run.output, captureFile, await run.audioTap.stop());
    } catch (error) {
        if (failure) throw new AggregateError([failure.error, error], 'Audio collection and cleanup failed');
        throw error;
    }
    if (failure) throw failure.error;
    return result;
}

function appCwd(pid, budget) {
    const records = execFileSync('/usr/sbin/lsof', ['-a', '-p', String(pid), '-d', 'cwd', '-Fn'],
        { timeout: budget(), encoding: 'utf8', maxBuffer: 8192 }).trimEnd().split('\n');
    assert.ok(records.length === 3 && records[0] === 'p' + pid && records[1] === 'fcwd' && records[2].startsWith('n/'), 'cannot identify App cwd');
    return realpathSync(records[2].slice(1));
}

export class Collection {
    constructor(run) {
        this.run = run;
        this.index = 0;
        this.observer = new OwnedCellObserver({ appData: run.appData, ownerPid: run.app.pid, profileName: run.profileName });
    }
    get restored() { return this.index === stages.length; }

    async observe(message, budget, ownership) {
        const stage = stages[this.index];
        assert.ok(!this.busy && stage && message.kind === prefix + stage);
        this.busy = true;
        try {
            const entry = { stage, ownership };
            switch (stage) {
            case 'start':
            case 'seal':
                entry.screen = await this.observer.capture(budget);
                entry.fixture = message.fixture;
                entry.appCwd = appCwd(this.run.app.pid, budget);
                assert.equal(entry.appCwd, realpathSync(this.run.scratch));
                if (stage === 'start') {
                    this.run.audioTap = startTap(this.run.audioExecutable, this.run.runId);
                    await this.run.audioTap.waitUntilReady();
                } else entry.attempt = message.attempt;
                break;
            case 'baseline':
            case 'trial':
                entry.exchange = { writes: message.writes, query: message.query, sample: message.sample, attempt: message.attempt,
                    start: message.start, sent: message.sent, fenced: message.fenced, end: message.end };
                break;
            default:
                entry.control = { start: message.start, end: message.end, command: message.command, code: message.code };
            }
            entry.paneId = this.observer.paneId;
            appendFileSync(join(this.run.output, log), JSON.stringify(entry) + '\n', { mode: 0o600 });
            this.index++;
            return {};
        } finally { this.busy = false; }
    }
}

function verifyPane(entries, context, settings, proof, wav) {
    const { start, seal } = entries;
    const owner = proof.proofs[0], terminal = owner.privateClipboard;
    assert.deepEqual(context.collectionScope, scope);
    assert.deepEqual(proof.collectionScope, scope);
    assert.match(context.runId, /^[a-f\d]{32}$/);
    assert.match(start.paneId, /^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/);
    assert.ok(proof.completed === true && !proof.cleanupError && !proof.persistentDaemon && proof.proofs.length === 1
        && context.ownerPid === owner.app.pid && typeof terminal.originalTerminalState === 'string'
        && terminal.originalTerminalState === terminal.restoredTerminalState
        && proof.sourceSnapshot.policy === context.sourceSnapshotPolicy
        && Date.parse(seal.ownership.at) <= Date.parse(terminal.restoredAt)
        && Date.parse(terminal.restoredAt) <= Date.parse(proof.cleanedUpAt)
        && Date.parse(proof.cleanedUpAt) <= Date.parse(proof.sourceSnapshot.removedAt), 'pane cleanup did not verify');
    assert.ok(settings.BellAudioEnabled === true && settings.BellVisualEnabled === true && settings.AgentAccessActEnabled === false
        && settings.SessionPersistence === 'Off' && settings.Profiles.length === 1);
    const screen = screenSnapshot(start.screen);
    assert.deepEqual(screenSnapshot(seal.screen), screen, 'pane screen changed');
    for (const entry of Object.values(entries)) {
        assert.equal(entry.paneId, start.paneId);
        validateImageOwnership(entry.ownership, owner, screen);
    }
    assert.deepEqual(wav, syntheticWav(), 'fixture WAV differs');
    const base = settings.Profiles[0].StartingDirectory;
    const paths = fixturePaths(base), fixture = { cwd: base, files: paths.map(path => ({ path, sha256: hash(wav) })) };
    for (const entry of [start, seal]) {
        assert.equal(entry.appCwd, base);
        assert.deepEqual(entry.fixture, fixture);
    }
    return { screen, fixture: paths[0] };
}

export function validateActions(actions, seal) {
    const used = new Set();
    validateExchange(actions.baseline, [], undefined, used);
    validateExchange(actions.trial, [homeAndErase, request], query, used);
    assert.deepEqual(seal, actions.trial.attempt);
}

export function deriveAudio(output) {
    assert.ok(!['failure.json', 'cleanup-failure.json'].some(file => existsSync(join(output, file))), 'failed run cannot be receipted');
    const raw = journal(output, log);
    assert.deepEqual(raw.map(e => e.stage), stages);
    const entries = Object.fromEntries(raw.map(entry => [entry.stage, entry]));
    const context = json(output, 'context.json'), settings = json(output, 'initial-settings.json');
    const proof = json(output, 'ownership-proof.json'), capture = json(output, captureFile);
    const { screen, fixture } = verifyPane(entries, context, settings, proof, read(output, filename));
    const actions = { baseline: entries.baseline.exchange, before: entries.before.control, trial: entries.trial.exchange, after: entries.after.control };
    validateActions(actions, entries.seal.attempt);
    assert.match(capture.executableSha256, /^[a-f\d]{64}$/);
    const effect = gradeAudio(actions, fixture, capture);
    const files = Object.fromEntries([log, captureFile, filename, 'context.json', 'source-snapshot.json', 'initial-settings.json', 'ownership-proof.json']
        .map(file => [file, hash(read(output, file))]));
    assert.equal(files['source-snapshot.json'], context.sourceSnapshotManifestSha256);
    assert.equal(files['initial-settings.json'], context.initialSettingsSha256);
    return { context, screen, actions, capture, effect, receipt: { schemaVersion: 1, runId: context.runId, suiteId: scope.id,
        paneId: entries.start.paneId, fixtureRemoved: true, files } };
}

export function completeReceipt(output, scratch) {
    assert.ok(!existsSync(scratch));
    const { effect, receipt } = deriveAudio(output);
    saveJson(output, receiptFile, receipt);
    return { verdict: effect };
}

export function verifyReceipt(output) {
    const retained = json(output, receiptFile);
    const derived = deriveAudio(output);
    assert.deepEqual(retained, derived.receipt, 'retained audio receipt binding differs');
    return derived;
}
