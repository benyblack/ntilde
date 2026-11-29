import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { basename, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gunzipSync } from 'node:zlib';
import { sha256, verifiedEvidenceFile } from '../common-core-evidence.mjs';
import { replayDclTermless } from '../dcl-contracts.mjs';
import { validateExchange, validateRunOwner, validateWindow } from './grade.mjs';
import { inspectImage } from './pixels.mjs';
import { deccolm, parseReply, query } from './protocol.mjs';
import { withArchive } from './publication.mjs';
import { clampAndPaint, columnStages, columnSwitchSubject, fence, modeQuery, stageQueries } from './column-switch-plan.mjs';

export const suiteId = 'ntilde-deccolm-width-switch-v1';
export const contractsVersion = 1;
export const caseIds = ['modes.deccolm'];
export const bundleSha256 = 'aa5f2bf9956fb16870b581157e6bac8c5f11242d6eeee7975be1d92b61d5e1f6';
const directory = new URL('../../../docs/qa/terminfo/2026-11-29-deccolm-switching/', import.meta.url);
const bundle = new URL('../2026-11-18-kitty-animation-compose/terminfo-dev-4.0.0.bundle.mjs.gz', directory);
const json = object => JSON.stringify(object, null, 2) + '\n';
const bounds = ({ pid, id, x, y, width, height }) => [pid, id, x, y, width, height];
const decode = hex => Buffer.from(hex, 'hex').toString('ascii');
const da = '\x1b[?62;4;22c';

function checkSources(run, read) {
    const keys = [
        'collect.mjs', 'clamp-plan.mjs', 'column-switch-plan.mjs', 'protocol.mjs', 'pixels.mjs',
        'iterm-profile.mjs', 'worker.py', 'native.swift', 'native-helper', '../pixels-png.mjs',
        '../desktop-lock.mjs', '../common-core-handshake.mjs', '../common-core-poll.mjs', '../common-core-process.mjs',
    ];
    assert.equal(Object.keys(run.sources).length, keys.length);
    for (const key of keys) assert.equal(sha256(read('source-' + basename(key))), run.sources[key]);
}

function checkIdentity(run, read) {
    assert.equal(run.subject, columnSwitchSubject);
    assert.equal(run.app, 'ntilde');
    assert.equal(run.cleanup.launchAttempted, true);
    assert.match(run.checkout, /^[a-f0-9]{40}$/);
    assert.match(run.identity.appRevision, /^[a-f0-9]{40}$/);
    assert.match(run.os, /macOS/);
    for (const field of ['executableSha256', 'assemblySha256', 'vtSha256', 'ptySha256', 'nativePtySha256'])
        assert.match(run.identity[field], /^[a-f0-9]{64}$/);
    const buildStamp = /Build: sha=([a-f0-9]{7,40}) built=/.exec(JSON.parse(read('app-build.json')).build)?.[1];
    assert.ok(buildStamp && run.identity.appRevision.startsWith(buildStamp), 'App build stamp differs');
    assert.deepEqual(JSON.parse(read('ready.json')), run.owner.worker);
    assert.equal(run.settings.privateAppData, true);
    const settings = JSON.parse(read('input-settings.json'));
    assert.equal(settings.SessionPersistence, 'Off');
    assert.deepEqual(settings.Profiles.map(p => [p.Id, p.Type]), [[settings.DefaultProfileId, 0]]);
    for (const [key, value] of Object.entries(run.settings.overrides)) assert.equal(settings[key], value);
    checkSources(run, read);
}

function checkFrame(frame, { name, payload, queries, writeReply }, run, read, sequence) {
    assert.equal(frame.name, name);
    assert.equal(frame.image, name + '.png');
    assert.deepEqual(frame, JSON.parse(read('frame-' + name + '.json')));
    validateWindow(frame.before, run.owner);
    for (const window of [frame.captureStart, frame.captureEnd, frame.after]) validateWindow(window, run.owner, false);
    assert.deepEqual(bounds(frame.captureStart), bounds(frame.captureEnd), 'Window moved during capture');
    assert.deepEqual(bounds(frame.captureEnd), bounds(frame.after), 'Window moved before readback');
    validateExchange(frame.write, payload + fence, run, read, true);
    assert.ok(frame.write.sequence > sequence, 'Stale write');
    assert.equal(frame.observation.sequence, frame.write.sequence + 1, 'Interleaved capture');
    assert.equal(decode(frame.write.reply), writeReply, 'Missing or changed write fence');
    validateExchange(frame.observation, queries, run, read, true);
    const png = read(frame.image);
    assert.equal(sha256(png), frame.sha256);
    const pixels = inspectImage(png);
    assert.deepEqual(pixels, frame.pixels);
    assert.ok(Math.abs(pixels.width - frame.after.width * run.displayScale) <= 2);
    assert.ok(Math.abs(pixels.height - frame.after.height * run.displayScale) <= 2);
    const reply = parseReply(frame.observation.reply);
    assert.ok(reply.delivered);
    assert.deepEqual(reply.grid, frame.observation.pty, 'Character report and kernel PTY disagree');
    assert.deepEqual(reply.grid, frame.write.pty, 'Write-fence and settled PTY disagree');
    return { pixels, reply, sequence: frame.observation.sequence, capture: frame.image };
}

function marginsOf(hex) {
    const text = decode(hex);
    const margin = pattern => pattern.exec(text)?.slice(1).map(Number);
    return { vertical: margin(/\x1bP1\$r(\d+);(\d+)r\x1b\\/),
        horizontal: margin(/\x1bP1\$r(\d+);(\d+)s\x1b\\/),
        leftRightMode: /\x1b\[\?69;([12])\$y/.exec(text)?.[1] };
}

function paintedCols(pixels) {
    const [left, right] = pixels.marks.red.slice(-2);
    assert.ok(left && right && left.top === right.top && right.x > left.x, 'Two pitch calibration strips are required');
    const [bar] = pixels.marks.blue;
    assert.equal(pixels.marks.blue.length, 1, 'Expected one complete blue row');
    assert.ok(bar.x === left.x && bar.top > left.bottom);
    const pitch = (right.x - left.x) / 72;
    const cols = Math.round(bar.width / pitch);
    assert.ok(Math.abs(bar.width - pitch * cols) <= 2 && pixels.width - (bar.x + bar.width) < 64, 'Painted row is clipped');
    return cols;
}

function checkPinned(run, read, sequence) {
    validateExchange(run.pinned.termless, deccolm.set + modeQuery + deccolm.reset + fence, run, read, true);
    validateExchange(run.pinned.terminal, modeQuery + fence, run, read, true);
    assert.equal(run.pinned.termless.sequence, sequence + 1);
    assert.equal(run.pinned.terminal.sequence, sequence + 2);
    for (const item of Object.values(run.pinned)) assert.equal(decode(item.reply), '\x1b[?3;2$y' + da);
    return {
        termless: replayDclTermless(caseIds[0], '\x1b[?3;2$y', 80),
        terminal: { pass: true, note: 'DECRPM mode 3: reset', response: 'reset',
            observation: { outcome: 'supported', evidence: 'query' },
            assertions: [{ kind: 'positive', expected: 'DECRPM mode 3 recognized (set or reset)', observed: 'reset' }] },
    };
}

function checkResizeControls(run, read, observations) {
    const measured = run.resizeChecks;
    assert.ok(Array.isArray(measured) && measured.length >= 5, 'Trusted resize readbacks are missing');
    const starts = new Set();
    for (const control of measured) {
        validateWindow(control.before, run.owner, false);
        validateExchange(control.observation, query, run, read);
        const { sequence, reply, pty } = control.observation;
        assert.ok(!starts.has(sequence), 'Repeated trusted resize readback');
        starts.add(sequence);
        const reported = parseReply(reply);
        assert.ok(reported.delivered);
        assert.deepEqual(reported.grid, pty);
    }
    for (const action of run.actions) {
        assert.equal(action.kind, 'resize');
        validateWindow(action.before, run.owner, false);
        validateWindow(action.after, run.owner, false);
        assert.ok(measured.some(control => control.target === action.target &&
            control.observation.sequence === action.start.sequence), 'Missing action start');
        assert.ok(Math.sign(action.after.width - action.before.width) === Math.sign(action.target - action.start.pty[1]));
    }
    for (const name of ['trusted-wide', 'trusted-restore']) {
        const { pane, sequence } = observations.find(item => item.name === name);
        const previous = observations[observations.findIndex(item => item.name === name) - 1];
        const between = entry => entry > previous.sequence && entry < sequence;
        assert.ok(run.actions.some(action => action.target === pane[1] && between(action.start.sequence)),
            'Trusted native control did not move the window');
        assert.ok(measured.some(control => control.target === pane[1] &&
            between(control.observation.sequence) && control.observation.pty[1] === pane[1]),
        'Trusted window control did not settle');
    }
}

function checkStage(frame, stage, observed, rows, previousMarks) {
    const { name, cols } = stage;
    const { reply, pixels } = observed;
    assert.deepEqual(reply.grid, [rows, cols], name);
    assert.deepEqual(reply.cursor, stage.cursor, name);
    assert.deepEqual([reply.mode3, reply.mode40], stage.modes, name);
    const margins = marginsOf(frame.observation.reply);
    assert.deepEqual(margins, stage.seeded
        ? { vertical: [2, 6], horizontal: [2, 55], leftRightMode: '1' }
        : { vertical: [1, rows], horizontal: [1, cols], leftRightMode: '2' }, name);
    assert.equal(pixels.marks.red.length, stage.seeded ? 2 : 0, name + ' screen seed');
    if (stage.seeded && !name.endsWith('-seed')) assert.deepEqual(pixels.marks.red, previousMarks);
    if (name === 'set' || name === 'reset') {
        assert.equal(frame.after.height, frame.before.height);
        assert.equal(Math.sign(frame.after.width - frame.before.width), name === 'set' ? 1 : -1);
    } else {
        assert.deepEqual(bounds(frame.before), bounds(frame.after));
    }
    assert.equal(pixels.marks.yellow.length, stage.printed ? 1 : 0, name + ' output witness');
    return { name, cursor: reply.cursor, mode3: reply.mode3, mode40: reply.mode40, margins,
        pane: reply.grid, pty: frame.observation.pty, capture: observed.capture };
}

export function deriveColumnSwitch(run, read) {
    validateRunOwner(run);
    checkIdentity(run, read);
    const expected = columnStages.flatMap(stage => stage.geometry ? [stage.name, stage.name + '-geometry'] : [stage.name]);
    assert.deepEqual(run.steps.map(frame => frame.name), expected);
    const frames = new Map(run.steps.map(frame => [frame.name, frame]));
    const rows = frames.get('baseline').observation.pty[0];
    assert.ok(rows >= 10);
    const observations = [];
    let sequence = -1, pinned, previousMarks;
    for (const stage of columnStages) {
        const frame = frames.get(stage.name);
        const { name, cols, payload } = stage;
        const observed = checkFrame(frame, { name, payload, queries: stageQueries, writeReply: da }, run, read, sequence);
        const record = checkStage(frame, stage, observed, rows, previousMarks);
        previousMarks = observed.pixels.marks.red;
        sequence = observed.sequence;
        observations.push(record);
        if (stage.geometry) {
            const key = name + '-geometry';
            const geometry = checkFrame(frames.get(key), { name: key, payload: clampAndPaint, queries: query,
                writeReply: '\x1b[2;' + cols + 'R' + da }, run, read, sequence);
            assert.equal(geometry.sequence, sequence + 2);
            assert.deepEqual(geometry.reply.grid, [rows, cols]);
            record.cursorClamp = Number(/\x1b\[2;(\d+)R/.exec(decode(frames.get(key).write.reply))[1]);
            record.paintedCols = paintedCols(geometry.pixels);
            record.geometryCapture = geometry.capture;
            assert.equal(record.paintedCols, cols, name);
            sequence = geometry.sequence;
        }
        record.sequence = sequence;
        if (name === 'baseline') { pinned = checkPinned(run, read, sequence); sequence += 2; }
    }
    checkResizeControls(run, read, observations);
    return { observations, pinned };
}

export function buildColumnSwitchPublication() {
    assert.equal(sha256(gunzipSync(readFileSync(bundle), { maxOutputLength: 1_000_000 })), bundleSha256);
    const manifest = JSON.parse(readFileSync(new URL('manifest.json', directory)));
    assert.equal(manifest.schemaVersion, 1);
    for (const attempt of manifest.attempts) {
        const file = verifiedEvidenceFile(fileURLToPath(directory), attempt);
        withArchive(file.path, run => assert.deepEqual([run.runId, run.error ?? null], [attempt.runId, attempt.error]));
    }
    const file = verifiedEvidenceFile(fileURLToPath(directory), manifest.evidence);
    return withArchive(file.path, (run, read) => {
        assert.deepEqual([run.runId, run.identity.appRevision, run.checkout],
            [manifest.runId, manifest.appRevision, manifest.scriptsRevision]);
        const { observations, pinned } = deriveColumnSwitch(run, read);
        const measurement = { runId: run.runId, measuredAt: run.measuredAt, os: run.os,
            identity: run.identity, scriptsRevision: run.checkout, sources: run.sources, settings: run.settings };
        const scope = 'Direct-local macOS window: native presentation, CPR cursor clamp and independent kernel PTY.';
        const receipt = { schemaVersion: 1, suiteId, file: manifest.evidence.path, sha256: manifest.evidence.sha256,
            runId: run.runId, cleanup: run.cleanup };
        const summary = { ownedRunId: run.runId, measuredAt: run.measuredAt, appRevision: run.identity.appRevision,
            scriptsRevision: run.checkout, context: { appVersion: run.identity.version, executableSha256: run.identity.executableSha256 }, receipt };
        const report = { suiteId, contractsVersion, scope, measurement, receipt, observations,
            archive: manifest.evidence.path, bundleSha256,
            cases: [{ caseId: caseIds[0], pinned, contractResult: { outcome: 'supported' },
                conclusion: { outcome: 'inconclusive', grading: 'pinned-termless-replayed', evidence: 'cpr-native-window-presentation-kernel-pty-grid' },
                divergence: { kind: 'pinned-inconclusive-effect-supported' } }] };
        return { report, summary };
    });
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const mode = process.argv[2];
    assert.ok(['--check', '--write'].includes(mode));
    const publication = buildColumnSwitchPublication();
    for (const [name, object] of Object.entries(publication)) {
        const path = new URL(name + '.json', directory);
        if (mode === '--write') writeFileSync(path, json(object));
        else assert.equal(readFileSync(path, 'utf8').replaceAll('\r\n', '\n'), json(object));
    }
    console.log('DECCOLM publication verified.');
}
