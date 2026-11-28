import { appendFileSync, existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { isDeepStrictEqual as same } from 'node:util';
import { OwnedCellObserver, captureRequest, observerEndpoint, screenSnapshot, snapshotHash } from './agent-observer.mjs';
import { charsetsFlagBits, charsetsRow } from './charsets-contracts.mjs';
import { cursorReportQuery, validateCursorReport } from './cursor-report.mjs';
import { pngHash, retainedCapture, totalPixelLimit, validatePixelCapture } from './pixels-capture.mjs';
import { pristineImageBaseline, validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';
import { column, combining, combiningRow, componentColumns, components, da, emoji, emojiRow, family, nonce, planFor,
    prefix, requireRendering as check, scope, sizeDip } from './unicode-rendering-contracts.mjs';

export { prefix, scope };
export const workerFile = 'unicode-rendering-worker.mjs';
export const imageOwnership = true;
const pixelDir = 'unicode-pixels';
const journalFile = 'unicode-frames.jsonl';
export const reportFile = 'unicode-rendering-collection.json';
export const receiptFile = 'unicode-rendering-receipt.json';
const fileFor = index => pixelDir + '/frame-' + String(index).padStart(3, '0') + '.png';
const options = { includeCellDetails: true, includeCursorMode: true, includeOverline: true, includeBufferState: true };

export function prepareSettings(settings) {
    Object.assign(settings, { FontFamily: family, FontSize: sizeDip, EnableLigatures: false, EnableComplexShaping: true });
}

function verifyScene(screen, step) {
    const { wide, continuation, extended, defaultColors } = charsetsFlagBits;
    const text = [], flags = [];
    if (step.scene !== 'blank') {
        const accented = ['accent', 'target'].includes(step.scene);
        text[combiningRow] = ' '.repeat(column) + (accented ? combining.sample : 'e');
        if (accented) flags[combiningRow * screen.cols + column] = extended;
    }
    if (['control', 'target'].includes(step.scene)) {
        const control = step.scene === 'control';
        text[emojiRow] = ' '.repeat(column) + (control ? components.join(' ') : emoji.sample);
        for (const col of control ? componentColumns : [column]) {
            const index = emojiRow * screen.cols + col;
            flags[index] = wide | extended;
            flags[index + 1] = continuation;
        }
    }
    check(screen.lines.every((line, row) => line === (text[row] ?? '')), 'stored scene text differs');
    for (let row = 0; row < screen.rows; row++) {
        check(charsetsRow(screen, row).every((cell, col) => cell.neutral
            && cell.flags === (defaultColors | (flags[row * screen.cols + col] ?? 0))),
        'stored scene cells differ');
    }
}

const rendering = { scope, prefix, nonce, planFor, verifyScene };

function verifyFrame(frame, step, first, runId, contract) {
    const screen = screenSnapshot(frame.screen, false, true, true, true, true);
    const main = ['start', 'finish'].includes(step.stage);
    check(frame.stage === step.stage && frame.paneId === first.paneId && frame.sha256 === snapshotHash(screen)
        && screen.rows === first.screen.rows && screen.cols === first.screen.cols && screen.rows >= 7 && screen.cols >= 55,
    'stage, pane, hash or geometry changed');
    check(screen.bufferState.alternateScreen === !main && !screen.bufferState.insertMode && !screen.bufferState.originMode,
        'unexpected terminal modes');
    validateImageOwnership(frame.ownership, first.ownership, screen);
    const bytes = step.bytes === null ? null : step.bytes + (step.query ? cursorReportQuery : '') + da;
    check(frame.requestBytes === bytes && (bytes === null ? frame.barrier === null : /^\x1b\[\?[\d;]+c$/.test(frame.barrier ?? ''))
        && (step.query || frame.reply === null), 'wrong write or fence');
    if (step.stage === 'start') check(pristineImageBaseline(screen), 'initial main screen was not pristine');
    if (step.stage === 'finish') check(frame.sha256 === first.sha256, 'main screen did not restore');
    if (step.stage === 'bind') check(screen.lines[0] === contract.nonce(runId) && screen.cursorRow === 0
        && screen.cursorCol === contract.nonce(runId).length, 'nonce mismatch');
    if (step.scene) {
        contract.verifyScene(screen, step);
        const { reply } = validateCursorReport(frame);
        check(!screen.cursorVisible && same([screen.cursorRow, screen.cursorCol], step.cursor)
            && reply?.row === screen.cursorRow + 1 && reply.col === screen.cursorCol + 1, 'child CPR or App cursor differs');
    }
}

export class Collection {
    constructor(run, contract = rendering) {
        this.contract = contract;
        const observer = { ...options, appData: run.appData, ownerPid: run.app.pid, profileName: run.profileName,
            nonce: contract.nonce(run.runId), prefix: contract.prefix.slice(0, -1) };
        this.before = new OwnedCellObserver(observer);
        this.after = new OwnedCellObserver(observer);
        this.run = run;
        this.frames = [];
        this.pixelTotal = 0;
        mkdirSync(join(run.output, pixelDir), { mode: 0o700 });
    }

    async capture(frame, index, budget) {
        const endpoint = observerEndpoint(this.run.appData, this.run.app.pid);
        const result = await captureRequest(endpoint, frame.paneId, 0, budget());
        const view = validatePixelCapture(result, frame.screen, 0);
        this.pixelTotal += view.image.width * view.image.height;
        check(this.pixelTotal <= totalPixelLimit, 'pixel budget exhausted');
        const { pngBase64, ...description } = result;
        const file = fileFor(index);
        writeFileSync(join(this.run.output, file), view.bytes, { mode: 0o600, flag: 'wx' });
        return { ...description, file, sha256: pngHash(view.bytes) };
    }

    async observe(request, budget, ownership) {
        const { prefix, planFor } = this.contract;
        const index = this.frames.length, stage = request.kind.slice(prefix.length);
        const step = this.plan?.[index] ?? { stage: 'start', bytes: null, capture: true };
        check(!this.busy && !this.restored && stage === step.stage, 'unexpected or concurrent stage');
        this.busy = true;
        try {
            const operation = ['start', 'bind', 'finish'].includes(stage) ? stage : 'read';
            const { paneId, screen } = await this.before.handle(prefix + operation, budget, request.barrier);
            const frame = { stage, paneId, screen, sha256: snapshotHash(screen), requestBytes: request.requestBytes ?? null,
                barrier: request.barrier ?? null, reply: request.reply ?? null, ownership, pixel: null, afterScreen: null, afterSha256: null };
            try {
                verifyFrame(frame, step, this.frames[0] ?? frame, this.run.runId, this.contract);
                if (step.capture) await this.captureAndBracket(frame, index, budget);
            } catch (error) {
                writeFileSync(join(this.run.output, 'refused-frame.json'), JSON.stringify({ frame, error: error.message }, null, 2) + '\n',
                    { mode: 0o600, flag: 'wx' });
                throw error;
            }
            if (!index) this.plan = planFor(this.run.runId, screen.cursorVisible, screen.cols);
            appendFileSync(join(this.run.output, journalFile), JSON.stringify(frame) + '\n', { mode: 0o600 });
            this.frames.push(frame);
            this.restored = this.before.restored;
            return { cursorVisible: screen.cursorVisible, cols: screen.cols };
        } finally {
            this.busy = false;
        }
    }

    async captureAndBracket(frame, index, budget) {
        frame.pixel = await this.capture(frame, index, budget);
        this.after.paneId ??= frame.paneId;
        frame.afterScreen = await this.after.capture(budget);
        frame.afterSha256 = snapshotHash(frame.afterScreen);
        check(frame.afterSha256 === frame.sha256, 'capture changed the screen');
    }
}

function verifyCleanup(output, context, proof, sources, settings, frames, scope) {
    const first = frames[0], worker = proof.proofs?.[0], raw = worker?.privateClipboard;
    check(settings.FontFamily === family && settings.FontSize === sizeDip && settings.EnableLigatures === false
        && settings.EnableComplexShaping === true && settings.SessionPersistence === 'Off'
        && settings.AllowOsc52ClipboardWrite === false && settings.AgentAccessActEnabled === false,
    'private settings differ');
    check(!['failure.json', 'cleanup-failure.json', 'refused-frame.json'].some(file => existsSync(join(output, file)))
        && same(context.collectionScope, scope) && same(proof.collectionScope, scope) && proof.proofs?.length === 1
        && proof.completed === true && !proof.cleanupError && !proof.persistentDaemon
        && proof.sourceSnapshot?.policy === context.sourceSnapshotPolicy && sources.policy === proof.sourceSnapshot.policy
        && Date.parse(frames.at(-1)?.ownership?.at) <= Date.parse(proof.cleanedUpAt)
        && Date.parse(proof.cleanedUpAt) <= Date.parse(proof.sourceSnapshot.removedAt)
        && worker?.app.pid === context.ownerPid && same(worker.app, first?.ownership.app) && same(worker.worker, first?.ownership.worker)
        && worker.tty === first.ownership.tty && typeof raw?.originalTerminalState === 'string' && raw.originalTerminalState === raw.restoredTerminalState,
    'direct owned fixture or its cleanup did not verify');
}

export function deriveRun(output, contract = rendering) {
    const { scope, planFor } = contract;
    const fields = ['context.json', 'ownership-proof.json', 'source-snapshot.json', 'initial-settings.json', journalFile];
    const [context, proof, sources, settings] = fields.slice(0, 4).map(file => json(output, file));
    const frames = journal(output, journalFile);
    verifyCleanup(output, context, proof, sources, settings, frames, scope);
    const first = frames[0], plan = planFor(context.runId, first.screen.cursorVisible, first.screen.cols), views = {};
    check(plan.length === frames.length, 'incomplete frame plan');
    let pixels = 0;
    for (const [i, frame] of frames.entries()) {
        const step = plan[i];
        verifyFrame(frame, step, first, context.runId, contract);
        if (!step.capture) {
            check(frame.pixel === null && frame.afterScreen === null && frame.afterSha256 === null, 'unexpected capture');
            continue;
        }
        const after = screenSnapshot(frame.afterScreen, false, true, true, true, true);
        check(frame.sha256 === frame.afterSha256 && frame.afterSha256 === snapshotHash(after)
            && frame.pixel?.file === fileFor(i), 'capture changed the screen or path');
        const view = validatePixelCapture(retainedCapture(output, frame, pixelDir), frame.screen, 0);
        pixels += view.image.width * view.image.height;
        check(pixels <= totalPixelLimit, 'pixel budget exhausted');
        views[frame.stage] = view;
        fields.push(frame.pixel.file);
    }
    check(views.start.image.pixels.equals(views.finish.image.pixels), 'main pixels did not restore');
    const files = Object.fromEntries(fields.map(file => [file, pngHash(read(output, file))]));
    check(files['source-snapshot.json'] === context.sourceSnapshotManifestSha256 && files['initial-settings.json'] === context.initialSettingsSha256,
        'source or settings digest changed');
    const report = { runId: context.runId, suite: scope.id, restored: true,
        captures: frames.filter(frame => frame.pixel).map(frame => ({ stage: frame.stage, ...frame.pixel })),
        cursors: frames.filter(frame => frame.reply !== null).map(frame => ({ stage: frame.stage, ...frame.reply })) };
    return { context, frames, views, report, receipt: { schemaVersion: 1, runId: context.runId, suite: scope.id, fixtureRemoved: true, files } };
}

export function completeReceipt(output, scratch, contract = rendering) {
    check(!existsSync(scratch), 'fixture directory remains');
    const { report, receipt } = deriveRun(output, contract);
    for (const [file, value] of [[reportFile, report], [receiptFile, receipt]]) {
        writeFileSync(join(output, file), JSON.stringify(value, null, 2) + '\n', { mode: 0o600, flag: 'wx' });
    }
    return { verdict: { restored: true } };
}
