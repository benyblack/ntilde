import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { isDeepStrictEqual as same } from 'node:util';
import { screenSnapshot, snapshotHash } from './agent-observer.mjs';
import { copyPaneMetadata } from './metadata-state.mjs';
import { Collection as ReportCollection, verifyDirectReportCleanup, verifySeal } from './sixel-reports-owned.mjs';
import { gridOf, verifyControl } from './sixel-reports-contracts.mjs';
import { pristineImageBaseline, validateImageOwnership } from './static-images.mjs';
import { journal, json, read } from './static-images-receipt.mjs';
import { assemblyFile, deriveVersion, metadataFile, sha256 } from './device-identity-metadata.mjs';
import { marker, planFor, prefix, requireOsc702, scope, title, verifyExchange } from './osc702-contracts.mjs';

export { prepareLaunchEnvironment } from './device-identity-owned.mjs';
export { prefix, scope };
export const workerFile = 'osc702-worker.mjs';
export const imageOwnership = true;
const framesFile = 'osc702-frames.jsonl';
const save = (output, file, value) => writeFileSync(join(output, file), JSON.stringify(value, null, 2) + '\n', { flag: 'wx', mode: 0o600 });

function verifyPane(frame, initial) {
    const screen = screenSnapshot(frame.screen, false, true, true, true, true);
    const metadata = copyPaneMetadata(frame.metadata);
    requireOsc702(frame.paneId === initial.paneId && metadata.paneId === frame.paneId
        && frame.sha256 === snapshotHash(screen) && frame.afterSha256 === frame.sha256
        && metadata.presentation.paneActive && metadata.presentation.windowVisible
        && same(gridOf(screen), gridOf(initial.screen)) && same(gridOf(screen), gridOf(metadata.buffer))
        && metadata.buffer.alternateScreen === screen.bufferState.alternateScreen
        && metadata.buffer.cursorRow === screen.cursorRow && metadata.buffer.cursorCol === screen.cursorCol,
    'App pane, paired snapshot, or buffer metadata differed');
}

function verifyStage(frame, step, initial, previous, runId, used, version) {
    requireOsc702(frame?.stage === step.stage && !Object.hasOwn(frame, 'error'), 'missing, failed, or out-of-order stage');
    validateImageOwnership(frame.ownership, initial.ownership, (previous ?? initial).screen);
    requireOsc702(!previous || Date.parse(previous.ownership.at) <= Date.parse(frame.ownership.at), 'stage time moved backward');
    if (step.stage === 'seal') {
        verifySeal(frame, previous);
        return null;
    }
    verifyPane(frame, initial);
    if (step.write) {
        requireOsc702(frame.requestBytes === step.write, 'fixture bytes changed');
        verifyControl(frame.sample, used);
    }
    const { screen, metadata } = frame;
    switch (step.stage) {
        case 'start':
            requireOsc702(pristineImageBaseline(screen) && !metadata.oscTitle, 'initial pane was not pristine');
            break;
        case 'bind': {
            const text = marker(runId);
            requireOsc702(screen.lines[0] === text && screen.lines.slice(1).every(line => line === '')
                && screen.cellDetails[0].count === text.length && screen.cellDetails[0].fg === 1
                && screen.cellDetails[0].underlineStyle === 1 && screen.bufferState.alternateScreen
                && screen.cursorRow === 2 && screen.cursorCol === 3 && metadata.oscTitle === title(runId)
                && metadata.displayTitle === title(runId) && metadata.displayTitle !== initial.metadata.displayTitle,
            'styled cells, displaced cursor, or title marker missing');
            break;
        }
        case 'finish':
            requireOsc702(frame.sha256 === initial.sha256 && !metadata.oscTitle
                && metadata.displayTitle === initial.metadata.displayTitle, 'original grid or display title was not restored');
            break;
        default:
            requireOsc702(frame.sha256 === previous.sha256 && same(metadata, previous.metadata),
                'query changed cells, cursor, or pane metadata');
    }
    return step.sample ? verifyExchange(step, frame.samples, used, version) : null;
}

export class Collection extends ReportCollection {
    constructor(run) {
        super(run, { plan: planFor(run.runId), stagePrefix: prefix });
        this.version = deriveVersion(read(run.output, assemblyFile), json(run.output, metadataFile)).version;
    }

    async observeStage(request, budget, ownership, step) {
        const frame = { stage: step.stage, ownership };
        try {
            if (step.stage === 'seal') {
                frame.attempts = request.attempts;
                requireOsc702(sha256(readFileSync(join(dirname(this.run.executable), assemblyFile)))
                    === this.run.context.identityVtAssemblySha256, 'sidecar VT assembly changed during collection');
            } else {
                if (step.write) Object.assign(frame, { requestBytes: request.requestBytes, sample: request.sample });
                if (step.sample) frame.samples = request.samples;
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
    const worker = verifyDirectReportCleanup(output, context, frames, { scope, require: requireOsc702, allowAct: false });
    const metadata = deriveVersion(read(output, assemblyFile), json(output, metadataFile));
    requireOsc702(metadata.sha256 === context.identityVtAssemblySha256, 'VT assembly digest differs from the launch context');
    const plan = planFor(context.runId), used = new Set();
    requireOsc702(/^[a-f\d]{32}$/.test(context.runId) && frames.length === plan.length, 'incomplete pane journal');
    const exchanges = plan.map((step, index) =>
        verifyStage(frames[index], step, frames[0], frames[index - 1], context.runId, used, metadata.version)).filter(Boolean);
    const report = { runId: context.runId, suite: scope.id, metadata, exchanges, paneId: frames[0].paneId, tty: worker.tty,
        appPid: worker.app.pid, workerPid: worker.worker.pid, restored: true };
    const inputs = [framesFile, assemblyFile, metadataFile, 'context.json', 'ownership-proof.json', 'source-snapshot.json', 'initial-settings.json'];
    const files = Object.fromEntries(inputs.map(file => [file, sha256(read(output, file))]));
    requireOsc702(files['source-snapshot.json'] === context.sourceSnapshotManifestSha256
        && files['initial-settings.json'] === context.initialSettingsSha256, 'source or initial settings digest differs');
    return { context, frames, report, receipt: { schemaVersion: 1, suite: scope.id, runId: context.runId, fixtureRemoved: true, files } };
}

export function completeReceipt(output, scratch) {
    requireOsc702(!existsSync(scratch), 'fixture remains');
    const { report, receipt } = deriveRun(output);
    save(output, 'osc702-report.json', report);
    save(output, 'osc702-receipt.json', receipt);
    return { verdict: Object.fromEntries(report.exchanges.map(row => [row.stage, row.verdict ?? row.control])) };
}
