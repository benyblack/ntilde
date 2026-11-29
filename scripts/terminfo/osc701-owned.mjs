import { execFileSync } from 'node:child_process';
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { isDeepStrictEqual as same } from 'node:util';
import { screenSnapshot, snapshotHash } from './agent-observer.mjs';
import { copyPaneMetadata } from './metadata-state.mjs';
import { Collection as ReportCollection, verifyDirectReportCleanup, verifySeal } from './sixel-reports-owned.mjs';
import { gridOf, sameScale } from './sixel-reports-contracts.mjs';
import { pristineImageBaseline, validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';
import { assemblyFile, deriveVersion, metadataFile, sha256 } from './device-identity-metadata.mjs';
import { alternate, gradeSetter, hex, marker, planFor, prefix, requireLocale, scope,
    specimen, utf8, verifyControlRows, verifyExchange, verifyLocaleControls, verifyWrite } from './osc701-contracts.mjs';

export { prepareLaunchEnvironment } from './device-identity-owned.mjs';
export { prefix, scope };
export const workerFile = 'osc701-worker.mjs';
export const imageOwnership = true;
const framesFile = 'osc701-frames.jsonl';
const save = (output, file, value) => writeFileSync(join(output, file), JSON.stringify(value, null, 2) + '\n', { flag: 'wx', mode: 0o600 });

function localeControls() {
    const input = Buffer.from(specimen);
    return [utf8, alternate].map(locale => {
        const options = { env: { LC_ALL: locale }, timeout: 1000, maxBuffer: 1024 };
        const charmap = execFileSync('/usr/bin/locale', ['charmap'], options);
        const output = execFileSync('/usr/bin/iconv', ['-f', charmap.toString('ascii').trim(), '-t', 'UTF-8'], { ...options, input });
        return { locale, inputHex: hex(specimen), charmapHex: charmap.toString('hex'), outputHex: output.toString('hex') };
    });
}

function verifyPane(frame, initial) {
    const screen = screenSnapshot(frame.screen, false, true, true, true, true);
    const metadata = copyPaneMetadata(frame.metadata);
    requireLocale(frame.paneId === initial.paneId && metadata.paneId === frame.paneId
        && frame.sha256 === snapshotHash(screen) && frame.afterSha256 === frame.sha256
        && metadata.presentation.paneActive && metadata.presentation.windowVisible
        && same(gridOf(screen), gridOf(initial.screen)) && same(gridOf(screen), gridOf(metadata.buffer))
        && metadata.cellGeometry && sameScale(metadata.cellGeometry, initial.metadata.cellGeometry)
        && metadata.buffer.alternateScreen === screen.bufferState.alternateScreen
        && metadata.buffer.cursorRow === screen.cursorRow && metadata.buffer.cursorCol === screen.cursorCol,
    'App pane, paired snapshot, or buffer metadata differed');
}

const specimens = new Map([
    ['alternate-control', [1, 'L', '\u00c3\u00a9']],
    ['before-setter', [2, 'B']],
    ['after-setter', [3, 'A']],
    ['after-restore', [4, 'R']],
]);

function verifyScreen(frame, stage, initial, previous, runId) {
    const { screen, metadata } = frame;
    requireLocale(metadata.oscTitle === initial.metadata.oscTitle && metadata.displayTitle === initial.metadata.displayTitle,
        'pane title changed');
    switch (stage) {
        case 'start':
            requireLocale(pristineImageBaseline(screen) && screen.rows >= 5, 'initial pane was not pristine or large enough');
            verifyLocaleControls(frame.localeControls);
            return null;
        case 'bind': {
            const text = marker(runId);
            requireLocale(screen.lines[0] === text && screen.lines.slice(1).every(line => line === '')
                && screen.bufferState.alternateScreen && screen.cursorRow === 0 && screen.cursorCol === text.length,
            'alternate screen and pane marker are missing');
            return null;
        }
        case 'control-reset':
        case 'finish': {
            // RIS clears history and advances its monotonic generation. The
            // empty history and all other pane state must still match exactly.
            const historyGeneration = metadata.buffer.historyGeneration;
            const expected = { ...initial.metadata, buffer: { ...initial.metadata.buffer, historyGeneration } };
            const priorGeneration = previous.metadata.buffer.historyGeneration;
            const generationMatches = stage === 'control-reset' ? historyGeneration > priorGeneration : historyGeneration === priorGeneration;
            requireLocale(frame.sha256 === initial.sha256 && same(metadata, expected) && generationMatches,
                'original pane state or history generation did not restore as expected');
            return null;
        }
        default:
            break;
    }
    requireLocale(metadata.buffer.historyGeneration === previous.metadata.buffer.historyGeneration,
        'history generation changed outside the reset control');
    if (!specimens.has(stage)) {
        requireLocale(frame.sha256 === previous.sha256 && same(metadata, previous.metadata), 'request changed existing pane state');
        return null;
    }
    const [row, label, expected] = specimens.get(stage);
    requireLocale(same(screen.bufferState, previous.screen.bufferState) && same(screen.history, previous.screen.history)
        && same(screen.cellDetails, previous.screen.cellDetails)
        && screen.lines.every((line, index) => index === row || line === previous.screen.lines[index]),
    'specimen changed previously observed cells or buffer state');
    return verifyControlRows(screen.lines, { row: screen.cursorRow, col: screen.cursorCol }, row, label, expected);
}

function verifyStage(frame, step, initial, previous, runId, used, version) {
    requireLocale(frame?.stage === step.stage && !Object.hasOwn(frame, 'error'), 'missing, failed, or out-of-order stage');
    validateImageOwnership(frame.ownership, initial.ownership, (previous ?? initial).screen);
    requireLocale(!previous || Date.parse(previous.ownership.at) <= Date.parse(frame.ownership.at), 'stage time moved backward');
    if (step.stage === 'seal') {
        verifySeal(frame, previous);
        return {};
    }
    verifyPane(frame, initial);
    const decoded = verifyScreen(frame, step.stage, initial, previous, runId);
    if (step.exchange) return { exchange: verifyExchange(step, frame, used, version) };
    if (step.write) verifyWrite(step, frame, used);
    return { decoded };
}

export class Collection extends ReportCollection {
    constructor(run) {
        super(run, { plan: planFor(run.runId), stagePrefix: prefix });
        this.version = deriveVersion(read(run.output, assemblyFile), json(run.output, metadataFile)).version;
    }

    async abort(request, budget) {
        save(this.run.output, 'osc701-abort.json', {
            stage: request.stage, requestHex: request.requestHex, attempt: request.attempt,
            outcome: request.attempt?.error === 'Generated input capture timed out.' ? 'timeout' : 'aborted',
        });
        return super.abort(request, budget);
    }

    async observeStage(request, budget, ownership, step) {
        const frame = { stage: step.stage, ownership };
        try {
            if (step.stage === 'seal') {
                frame.attempts = request.attempts;
                requireLocale(sha256(readFileSync(join(dirname(this.run.executable), assemblyFile)))
                    === this.run.context.identityVtAssemblySha256, 'sidecar VT assembly changed during collection');
            } else {
                if (step.stage === 'start') frame.localeControls = localeControls();
                if (step.write) Object.assign(frame, { requestBytes: request.requestBytes, sample: request.sample });
                Object.assign(frame, await this.capture(budget));
            }
            verifyStage(frame, step, this.frames[0] ?? frame, this.frames.at(-1), this.run.runId, this.used, this.version);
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
    const context = json(output, 'context.json'), frames = journal(output, framesFile);
    requireLocale(!existsSync(join(output, 'osc701-abort.json')), 'aborted collection');
    const worker = verifyDirectReportCleanup(output, context, frames, { scope, require: requireLocale, allowAct: false });
    const metadata = deriveVersion(read(output, assemblyFile), json(output, metadataFile));
    requireLocale(metadata.sha256 === context.identityVtAssemblySha256, 'VT assembly digest differs from the launch context');
    const plan = planFor(context.runId), used = new Set();
    requireLocale(/^[a-f\d]{32}$/.test(context.runId) && frames.length === plan.length, 'incomplete pane journal');
    const stages = new Map(plan.map((step, index) => [step.stage,
        verifyStage(frames[index], step, frames[0], frames[index - 1], context.runId, used, metadata.version)]));
    const exchanges = [...stages.values()].flatMap(stage => stage.exchange ? [stage.exchange] : []);
    const explicit = stages.get('explicit').exchange, terminal = stages.get('pinned-terminal').exchange;
    const explicitOutcome = explicit.kind === 'locale-reply' ? 'supported' : 'unsupported';
    const query = explicit.replyHex === terminal.replyHex ? explicitOutcome : 'inconclusive';
    const decoding = { specimenHex: hex(specimen), before: stages.get('before-setter').decoded,
        after: stages.get('after-setter').decoded, restored: stages.get('after-restore').decoded,
        alternateCells: stages.get('alternate-control').decoded, localeControls: frames[0].localeControls,
        historyGeneration: { initial: frames[0].metadata.buffer.historyGeneration,
            afterControlReset: frames.find(frame => frame.stage === 'control-reset').metadata.buffer.historyGeneration,
            final: frames.find(frame => frame.stage === 'finish').metadata.buffer.historyGeneration } };
    const setter = gradeSetter(decoding, stages.get('setter').exchange);
    const report = { runId: context.runId, suite: scope.id, metadata, exchanges, query, setter, decoding,
        paneId: frames[0].paneId, tty: worker.tty, appPid: worker.app.pid, workerPid: worker.worker.pid, restored: true };
    const inputs = [framesFile, assemblyFile, metadataFile, 'context.json', 'ownership-proof.json', 'source-snapshot.json', 'initial-settings.json'];
    const files = Object.fromEntries(inputs.map(file => [file, sha256(read(output, file))]));
    requireLocale(files['source-snapshot.json'] === context.sourceSnapshotManifestSha256
        && files['initial-settings.json'] === context.initialSettingsSha256, 'source or initial settings digest differs');
    return { context, frames, report, receipt: { schemaVersion: 1, suite: scope.id, runId: context.runId, fixtureRemoved: true, files } };
}

export function completeReceipt(output, scratch) {
    requireLocale(!existsSync(scratch), 'fixture remains');
    const { report, receipt } = deriveRun(output);
    save(output, 'osc701-report.json', report);
    save(output, 'osc701-receipt.json', receipt);
    return { verdict: { query: report.query, setter: report.setter.outcome } };
}
