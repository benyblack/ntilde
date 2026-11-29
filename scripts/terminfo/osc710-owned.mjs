import { execFileSync } from 'node:child_process';
import { appendFileSync, existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual as same } from 'node:util';
import { captureRequest, observerEndpoint, screenSnapshot, snapshotHash } from './agent-observer.mjs';
import { copyPaneMetadata } from './metadata-state.mjs';
import { pngHash, retainedCapture, totalPixelLimit, validateRenderedCapture } from './pixels-capture.mjs';
import { gridOf, verifyControl } from './sixel-reports-contracts.mjs';
import { Collection as DirectCollection, verifyDirectReportCleanup, verifySeal } from './sixel-reports-owned.mjs';
import { pristineImageBaseline, validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';
import { readOwnedOutputMode } from './terminal-output.mjs';
import { baselineFamily, caseId, effectId, exchangeResult, fontSize, grades, marker, planFor,
    requireFont as check, sameFont, scope, targetFamily } from './osc710-contracts.mjs';

export { prefix, scope } from './osc710-contracts.mjs';
export const workerFile = 'osc710-worker.mjs';
export const imageOwnership = true;
export function prepareSettings(settings) {
    Object.assign(settings, { FontFamily: baselineFamily, FontSize: fontSize, UiScale: 1, EnableLigatures: false });
}

const framesFile = 'osc710-frames.jsonl';
const failedFile = 'osc710-failed-attempts.jsonl';
const pixelDir = 'osc710-pixels';
const settingsScript = fileURLToPath(new URL('./osc710-settings.swift', import.meta.url));
const save = (output, file, value) => writeFileSync(join(output, file), JSON.stringify(value, null, 2) + '\n', { flag: 'wx', mode: 0o600 });
export function withFixture(run, collect) {
    run.fontHelper = join(run.scratch, 'osc710-settings');
    execFileSync('/usr/bin/swiftc', [settingsScript, '-o', run.fontHelper], { timeout: 15000, maxBuffer: 8192 });
    return collect();
}

const pixelPath = index => pixelDir + '/frame-' + String(index).padStart(3, '0') + '.png';

function verifyPane(frame, first, index, output) {
    const screen = screenSnapshot(frame.screen, false, true, true, true, true);
    const { cellGeometry: cell, fontGeometry: geometry, buffer, paneId, presentation } = copyPaneMetadata(frame.metadata);
    check(frame.paneId === first.paneId && frame.paneId === paneId && frame.sha256 === snapshotHash(screen)
        && frame.sha256 === frame.afterSha256 && frame.sha256 === frame.renderAfterSha256
        && same(gridOf(screen), gridOf(buffer)) && cell && geometry && presentation.paneActive && presentation.windowVisible
        && buffer.alternateScreen === screen.bufferState.alternateScreen, 'wrong pane or unstable App state');
    validateImageOwnership(frame.settledOwnership, first.ownership, screen);
    check(Date.parse(frame.ownership.at) <= Date.parse(frame.settledOwnership.at) && frame.pixel?.file === pixelPath(index),
        'render preceded admission or the capture path changed');
    const capture = retainedCapture(output, frame, pixelDir);
    const { details, image } = validateRenderedCapture(capture, screen, 0);
    check(capture.syntheticSelection == null && details.syntheticSelection == null && details.font.sizeDip === geometry.fontSizeDip
        && details.grid.cellWidthDip === cell.cellWidthDip && details.grid.cellHeightDip === cell.cellHeightDip
        && (typeof frame.savedFamily === 'string' && frame.savedFamily.length > 0), 'render facts disagree with the live view or settings');
    return image.width * image.height;
}

function samePane(a, b) {
    return a.sha256 === b.sha256 && same(a.metadata, b.metadata);
}

// A trusted Settings preview may reflow the screen. Its monotonic history
// generation is journaled separately and cannot be reset by restoring the font.
function restoredPane(first, restored) {
    const before = first.metadata.buffer.historyGeneration;
    const { historyGeneration: after, ...result } = restored.metadata.buffer;
    return after >= before && first.sha256 === restored.sha256
        && same(first.metadata, { ...restored.metadata, buffer: { ...result, historyGeneration: before } });
}

function usesFamily(frame, family) {
    const { configuredFamily, primaryFamily } = frame.pixel.renderDetails.font;
    return frame.savedFamily === family && configuredFamily === family && primaryFamily === family;
}

function verifyFixture(frame, step, first, runId, used) {
    if (step.write) {
        check(frame.requestBytes === step.write, 'fixture write changed');
        verifyControl(frame.sample, used);
    }
    if (step.stage === 'start') {
        check(pristineImageBaseline(frame.screen) && usesFamily(frame, baselineFamily), 'prepared main screen or normal font differs');
    }
    if (step.stage === 'bind') {
        check(frame.screen.bufferState.alternateScreen && frame.screen.lines[0] === marker(runId)
            && frame.screen.cursorRow === 2 && frame.screen.cursorCol === 3 && sameFont(frame, first)
            && same(frame.metadata.cellGeometry, first.metadata.cellGeometry), 'alternate-screen marker or prepared font differs');
    }
    if (step.family) {
        check(frame.action?.pid === first.ownership.app.pid && frame.action?.family === step.family,
            'font control was not directed to the owned App');
    }
}

function controlResult(first, finish, changed, restored, exchanges) {
    const selections = changed.action.selections;
    const fontChanged = !changed.action.error && Array.isArray(selections) && selections.length >= 2
        && selections.length <= 17 && selections[0] === baselineFamily && selections.at(-1) === targetFamily
        && usesFamily(changed, targetFamily)
        && changed.pixel.renderDetails.font.primarySha256 !== first.pixel.renderDetails.font.primarySha256;
    const restoredSelection = !restored.action.error && restored.action.selections?.at(-1) === baselineFamily;
    const baselineRestored = restoredSelection && sameFont(first, restored) && restoredPane(first, restored) && usesFamily(restored, baselineFamily);
    const statePreserved = samePane(first, finish) && sameFont(first, finish) && usesFamily(finish, baselineFamily)
        && exchanges.every(row => row.stateUnchanged && row.fontUnchanged);
    return { exchanges, grades: grades(exchanges, { fontChanged, restored: baselineRestored, statePreserved }), statePreserved };
}

export function deriveStages(frames, runId, output) {
    const plan = planFor(runId), first = frames[0], used = new Set(), exchanges = [];
    check(/^[a-f\d]{32}$/.test(runId) && frames.length === plan.length, 'incomplete pane journal');
    const byStage = new Map();
    let lastTime = 0, pixelTotal = 0;
    for (const [index, step] of plan.entries()) {
        const frame = frames[index], previous = frames[index - 1] ?? first;
        const at = Date.parse(frame.ownership.at);
        check(frame.stage === step.stage && !Object.hasOwn(frame, 'error') && lastTime <= at, 'error or out-of-order observation');
        validateImageOwnership(frame.ownership, first.ownership, previous.screen);
        if (step.stage === 'seal') {
            verifySeal(frame, byStage.get('finish'));
            continue;
        }
        pixelTotal += verifyPane(frame, first, index, output);
        check(pixelTotal <= totalPixelLimit, 'render capture budget exceeded');
        lastTime = Date.parse(frame.settledOwnership.at);
        verifyFixture(frame, step, first, runId, used);
        if (step.kind) {
            const bind = byStage.get('bind');
            exchanges.push({ ...exchangeResult(step, frame, used),
                fontUnchanged: sameFont(bind, frame) && frame.savedFamily === bind.savedFamily, stateUnchanged: samePane(bind, frame) });
        }
        byStage.set(step.stage, frame);
    }
    return controlResult(first, byStage.get('finish'), byStage.get('change'), byStage.get('restore'), exchanges);
}

export class Collection extends DirectCollection {
    constructor(run) {
        super(run, { plan: planFor(run.runId), stagePrefix: 'osc710-' });
        mkdirSync(join(run.output, pixelDir), { mode: 0o700 });
        this.pixelTotal = 0;
    }

    applyFont(family, budget, ownership) {
        const pid = ownership.app.pid;
        check(this.run.app.pid === pid && !this.run.stopping && this.run.app.exitCode === null && this.run.app.signalCode === null,
            'private App identity changed');
        const result = execFileSync(this.run.fontHelper, [String(pid), family],
            { encoding: 'utf8', stdio: 'pipe', timeout: Math.min(3500, budget()), maxBuffer: 8192 }).trim();
        const selections = JSON.parse(result);
        check(Array.isArray(selections) && selections.length > 0 && selections.length <= 17 && selections.at(-1) === family,
            'Settings did not acknowledge the selected face');
        return selections;
    }

    async observePane(frame, budget) {
        const { ownership, action } = frame;
        for (;;) {
            const pane = await this.capture(budget, { settling: Boolean(action) });
            const { screen, metadata } = pane;
            const terminalOutput = readOwnedOutputMode(ownership.tty, budget());
            const geometry = new RegExp(String.raw`(?:^|[;\s])${screen.rows} rows;\s+${screen.cols} columns;`);
            Object.assign(frame, pane, { settledOwnership: { ...ownership, at: new Date().toISOString(), terminalOutput },
                savedFamily: json(this.run.appData, 'settings.json').FontFamily });
            if (pane.sha256 === pane.afterSha256 && metadata.cellGeometry?.viewRows === screen.rows
                && metadata.cellGeometry?.viewCols === screen.cols && geometry.test(terminalOutput.description)) break;
            check(action, 'App and PTY grids differ before the font control');
            await delay(Math.min(35, budget())); // NOSONAR: wait for the App and kernel to settle after Settings closes.
        }
        frame.metadata = copyPaneMetadata(frame.metadata);
        const endpoint = observerEndpoint(this.run.appData, this.run.app.pid);
        const { pngBase64, ...description } = await captureRequest(endpoint, frame.paneId, 0, budget());
        const index = this.frames.length;
        const bytes = Buffer.from(pngBase64 ?? '', 'base64');
        frame.pixel = { ...description, file: pixelPath(index), sha256: pngHash(bytes) };
        const view = validateRenderedCapture({ ...description, pngBase64 }, frame.screen, 0);
        check((this.pixelTotal += view.image.width * view.image.height) <= totalPixelLimit, 'render capture budget exceeded');
        writeFileSync(join(this.run.output, frame.pixel.file), bytes, { flag: 'wx', mode: 0o600 });
        frame.renderAfterSha256 = snapshotHash(await this.after.capture(budget));
    }

    async abort(request, budget) {
        this.aborted = true;
        if (this.fontControlAttempted && json(this.run.appData, 'settings.json').FontFamily !== baselineFamily) {
            this.applyFont(baselineFamily, budget, this.frames[0].ownership);
        }
        return {};
    }

    async observeStage(request, budget, ownership, step) {
        const frame = { stage: step.stage, ownership };
        try {
            if (step.stage === 'seal') {
                frame.attempts = request.attempts;
                const result = deriveStages([...this.frames, frame], this.run.runId, this.run.output);
                check(result.grades.restored, 'prepared baseline was not restored');
            } else {
                if (step.request || step.write) Object.assign(frame, { requestBytes: request.requestBytes, sample: request.sample });
                if (step.family) {
                    this.fontControlAttempted = true;
                    frame.action = { pid: ownership.app.pid, family: step.family };
                    try { frame.action.selections = this.applyFont(step.family, budget, ownership); }
                    catch (error) {
                        frame.action.error = error.message;
                        frame.action.trace = String(error.stderr ?? '').slice(0, 4096);
                    }
                }
                await this.observePane(frame, budget);
            }
        } catch (error) {
            frame.error = error.message;
            throw error;
        } finally {
            appendFileSync(join(this.run.output, framesFile), JSON.stringify(frame) + '\n', { mode: 0o600 });
        }
        this.frames.push(frame);
        return {};
    }
}

export function deriveRun(output) {
    const context = json(output, 'context.json'), settings = json(output, 'initial-settings.json');
    const frames = journal(output, framesFile);
    check(!existsSync(join(output, failedFile)) && settings.FontFamily === baselineFamily && settings.FontSize === fontSize
        && settings.UiScale === 1 && settings.EnableLigatures === false, 'failed collection or changed initial settings');
    const worker = verifyDirectReportCleanup(output, context, frames, { scope, require: check, allowAct: false });
    const result = deriveStages(frames, context.runId, output);
    check(result.grades.restored, 'prepared baseline was not restored');
    const report = { caseId, effectId, suite: scope.id, runId: context.runId, paneId: frames[0].paneId, ...result,
        stages: frames.filter(frame => frame.pixel).map(frame => ({
            stage: frame.stage, font: frame.pixel.renderDetails.font, savedFamily: frame.savedFamily,
            historyGeneration: frame.metadata.buffer.historyGeneration, cell: frame.metadata.cellGeometry, window: frame.metadata.fontGeometry, grid: gridOf(frame.screen),
            terminalOutput: frame.settledOwnership.terminalOutput, stateSha256: frame.sha256, action: frame.action ?? null,
        })) };
    const inputs = [framesFile, 'context.json', 'ownership-proof.json', 'source-snapshot.json', 'initial-settings.json',
        ...frames.filter(frame => frame.pixel).map(frame => frame.pixel.file)];
    const files = Object.fromEntries(inputs.map(file => [file, pngHash(read(output, file))]));
    check(files['source-snapshot.json'] === context.sourceSnapshotManifestSha256
        && files['initial-settings.json'] === context.initialSettingsSha256, 'source or initial settings digest differs');
    return { context, frames, report, receipt: { schemaVersion: 1, suite: scope.id, runId: context.runId, fixtureRemoved: true,
        workerPid: worker.worker.pid, files } };
}

export function completeReceipt(output, scratch) {
    check(!existsSync(scratch), 'private fixture remains');
    const { report, receipt } = deriveRun(output);
    save(output, 'osc710-report.json', report);
    save(output, 'osc710-receipt.json', receipt);
    return { verdict: report.grades };
}
