import assert from 'node:assert/strict';
import { isDeepStrictEqual as same } from 'node:util';
import { inspectImage } from './pixels.mjs';
import { sha256 } from '../common-core-evidence.mjs';
import { bytes, query, homeClear, deccolm, osc720, decSeed, resetSeed, output, scrollSeed, rightEdge, parseReply } from './protocol.mjs';

const expectedPayloads = {
    'allow-mode': deccolm.allow,
    'allow-restore': deccolm.disallow,
    'clear-control-seed': decSeed,
    'clear-control': homeClear,
    'resize-before': rightEdge(80),
    'resize-wide': rightEdge(132),
    'resize-restore': homeClear,
    'scroll-seed': scrollSeed,
    'scroll-bare-after': osc720.bare,
    'scroll-count-after': osc720.count,
    final: bytes('\x1b[3J\x1b[2J\x1b[H'),
};
for (const trial of ['default', 'allow']) {
    Object.assign(expectedPayloads, {
        [trial + '-seed']: decSeed,
        [trial + '-set']: deccolm.set,
        [trial + '-set-output']: output,
        [trial + '-reset-seed']: resetSeed,
        [trial + '-reset']: deccolm.reset,
        [trial + '-reset-output']: output,
        [trial + '-wide-reset-seed']: resetSeed,
        [trial + '-wide-reset']: deccolm.reset,
        [trial + '-wide-reset-output']: output,
    });
}
const plannedFrames = [
    'initial',
    ...['default', 'allow'].flatMap(trial => [
        trial + '-seed', ...(trial === 'allow' ? ['allow-mode'] : []),
        ...['set', 'set-output', 'reset-seed', 'reset', 'reset-output', 'wide-reset-seed', 'wide-reset', 'wide-reset-output']
            .map(suffix => trial + '-' + suffix),
    ]),
    'allow-restore', 'clear-control-seed', 'clear-control', 'resize-before', 'resize-wide', 'resize-restore',
    'scroll-seed',
    ...['bare', 'count'].flatMap(form => ['before', 'after', 'restore'].map(suffix => `scroll-${form}-${suffix}`)),
    'scroll-wheel-up', 'scroll-wheel-restore', 'final',
];

function validateOwner(run) {
    assert.match(run.runId, /^[\da-f]{32}$/);
    assert.ok(run.preflight.screenCapture && run.preflight.accessibility, 'Desktop preflight incomplete');
    assert.equal(run.owner.worker.runId, run.runId);
    assert.match(run.owner.worker.tty, /^\/dev\/tty[a-zA-Z0-9._-]+$/);
    assert.ok(Number.isSafeInteger(run.owner.worker.pid) && run.owner.worker.pid > 1);
    if (run.app === 'iterm2') assert.ok(run.owner.session, 'iTerm2 session identity missing');
    if (run.subject === 'iterm2-resize-allowed') {
        assert.equal(run.settings.overrides['Disable Window Resizing'], false);
        assert.equal(run.profileRemoved, true);
    }
}

export function validateWindow(window, owner, foreground = true) {
    assert.equal(window.id, owner.id, 'Foreign native window');
    assert.equal(window.pid, owner.pid, 'Foreign native owner');
    assert.equal(typeof window.active, 'boolean');
    if (foreground) assert.equal(window.active, true, 'Native window was inactive');
    assert.ok([window.x, window.y, window.width, window.height].every(Number.isFinite));
    assert.ok(window.width > 0 && window.height > 0);
}

export function validateExchange(raw, expected, run, read, withQuery = expected === query) {
    const { sequence, pid, tty, pty } = raw;
    assert.ok(Number.isSafeInteger(sequence) && sequence >= 0);
    assert.equal(raw.runId, run.runId);
    assert.equal(pid, run.owner.worker.pid);
    assert.equal(tty, run.owner.worker.tty);
    assert.equal(raw.written, expected, 'Request bytes changed');
    assert.match(raw.reply, /^(?:[\da-f]{2})*$/);
    assert.ok(pty.length === 2 && pty.every(n => Number.isSafeInteger(n) && n > 0));
    assert.deepEqual(JSON.parse(read(`reply-${sequence}.json`)), raw);
    assert.deepEqual(JSON.parse(read(`command-${sequence}.json`)), { written: expected, query: withQuery });
}

function validateFrame(step, run, read, priorSequence) {
    const { name, before, captureStart, captureEnd, after, write, observation, image } = step;
    const expected = expectedPayloads[name];
    assert.equal(image, name + '.png');
    for (const window of [before, captureStart, captureEnd, after]) validateWindow(window, run.owner);
    assert.deepEqual(captureEnd, captureStart, 'Window moved during screenshot');
    assert.deepEqual(after, captureEnd, 'Window moved before readback');
    if (expected) {
        assert.equal(write.sequence + 1, observation.sequence, 'Interleaved PTY exchanges');
        assert.ok(write.sequence > priorSequence, 'Stale write');
        validateExchange(write, expected, run, read);
    } else {
        assert.equal(write, null);
        assert.deepEqual(before, captureStart, 'Unrequested window movement');
    }
    assert.ok(observation.sequence > priorSequence, 'Stale observation');
    validateExchange(observation, query, run, read);
    const png = read(image);
    assert.equal(sha256(png), step.sha256, 'Capture digest changed');
    const pixels = inspectImage(png);
    assert.deepEqual(pixels, step.pixels, 'Decoded capture differs from the recorded observation');
    assert.ok(Math.abs(pixels.width - captureStart.width * run.displayScale) <= 2 &&
        Math.abs(pixels.height - captureStart.height * run.displayScale) <= 2,
    'Native image and window geometry disagree');
    return { ...step, ...parseReply(observation.reply), pty: observation.pty, pixels };
}

function validateActions(run, read) {
    for (const action of run.actions) {
        validateWindow(action.before, run.owner);
        validateWindow(action.after, run.owner);
        if (action.kind === 'resize') {
            assert.ok([80, 132].includes(action.target));
            validateExchange(action.start, query, run, read);
        } else {
            assert.equal(action.kind, 'wheel');
            assert.ok([12, -200].includes(action.delta));
            assert.deepEqual(action.before, action.after, 'Window moved during the wheel action');
        }
    }
}

const onGrid = (frame, cols) => Boolean(frame?.delivered && same(frame.pty, frame.grid) && frame.grid[1] === cols);
const captured = (frame) => Boolean(frame?.delivered && frame?.cursor && same(frame.pty, frame.grid));
const width = (frame) => frame?.grid?.[1];
const red = (frame) => frame?.pixels.marks.red;
const yellow = (frame) => frame?.pixels.marks.yellow;
const numbers = (frame) => frame?.pixels.lines.map(line => line.number) ?? [];

function edgeShowsWidth(frame, initialSeed) {
    const left = red(initialSeed)?.[0];
    const edge = frame?.pixels.marks.blue.at(-1);
    if (!left || !edge || !width(frame)) return false;
    const pitch = left.width / 3;
    const expectedStart = (width(frame) - 3) * pitch;
    const expectedEnd = left.x + width(frame) * pitch;
    const swatchSize = Math.round(edge.width / pitch);
    // A block cursor can cover the final cell. The calibrated start of the swatch
    // still witnesses its last-three-columns slot, independently of that cell's color.
    return [2, 3].includes(swatchSize) && Math.abs(edge.x - left.x - expectedStart) <= width(frame) / 2 &&
        Math.abs(frame.pixels.width - expectedEnd) < 80;
}

function controls(frames, actions) {
    const initial = frames.get('initial');
    const final = frames.get('final');
    const clearSeed = frames.get('clear-control-seed');
    const clear = frames.get('clear-control');
    const narrow = frames.get('resize-before');
    const wide = frames.get('resize-wide');
    const restored = frames.get('resize-restore');
    const seed = frames.get('scroll-seed');
    const wheel = frames.get('scroll-wheel-up');
    const wheelRestore = frames.get('scroll-wheel-restore');
    const seedNumbers = numbers(seed);
    const wheelNumbers = numbers(wheel);
    const moved = seedNumbers[0] - wheelNumbers[0];
    const widthControls = actions.filter(action => action.kind === 'resize' &&
        action.start.sequence > (narrow?.observation.sequence ?? Infinity));
    const wheelAction = (frame, delta) => actions.some(action => action.kind === 'wheel' &&
        action.delta === delta && action.beforeSequence === frame?.observation.sequence);
    return {
        initial: initial?.pty ?? null,
        restored: Boolean(onGrid(initial, 80) && onGrid(final, 80) && same(initial.grid, final.grid) &&
            same(initial.cursor, final.cursor) && same(initial.after, final.after) &&
            initial.mode3 === final.mode3 && initial.mode40 === final.mode40 &&
            numbers(final).length === 0 && ['red', 'blue', 'yellow'].every(color => final.pixels.marks[color].length === 0)),
        clear: onGrid(clearSeed, 80) && onGrid(clear, 80) && red(clearSeed)?.length === 2 &&
            red(clear)?.length === 0 && same(clearSeed.cursor, [4, 7]) && same(clear.cursor, [1, 1]),
        resize: onGrid(narrow, 80) && onGrid(wide, 132) && onGrid(restored, 80) &&
            edgeShowsWidth(narrow, clearSeed) && edgeShowsWidth(wide, clearSeed) &&
            wide.pixels.width > narrow.pixels.width && narrow.pixels.width === restored.pixels.width &&
            widthControls.some(action => action.target === 132 && !same(action.before, action.after)) &&
            widthControls.some(action => action.target === 80 && !same(action.before, action.after)),
        scroll: viewportReady(seed, 160) && viewportReady(wheel, 160 - moved) && moved > 0 &&
            same(seedNumbers, numbers(wheelRestore)) && wheelAction(wheel, 12) && wheelAction(wheelRestore, -200),
        wheel: { before: seedNumbers, up: wheelNumbers, restored: numbers(wheelRestore) },
    };
}

function classifySize(before, after, start, target) {
    if (width(before) === target) return 'already at target';
    if (!before || !after) return 'missing width';
    if (width(after) === target &&
        Math.sign(after.pixels.width - before.pixels.width) === Math.sign(target - start)) return 'changed to target';
    if (width(after) === width(before) && same(before.after, after.after)) return 'unchanged';
    return 'grid request and native width differ';
}

function failedChecks(checks) {
    return checks.filter(([ok]) => !ok).map(([, reason]) => reason).join(', ') || null;
}

function observeResize(before, after, printed, start, target, checks) {
    const sized = captured(before) && captured(after) && captured(printed) &&
        width(before) === start && same(printed.grid, after.grid);
    const seeded = red(before)?.length === 2 && same(before.cursor, [4, 7]);
    const painted = yellow(printed)?.length === 1;
    const size = classifySize(before, after, start, target);
    let blocker = failedChecks([
        [checks.restored, 'final restoration'], [checks.resize, 'trusted resize control'],
        [checks.clear, 'clear and home control'], [sized, 'delivery and paired grid reads'],
        [seeded, 'seed and initial cursor'], [painted, 'subsequent output capture'],
    ]);
    let outcome = 'inconclusive';
    if (!blocker) {
        if (size === 'changed to target') outcome = 'supported';
        else if (size === 'unchanged') outcome = 'unsupported';
        else blocker = size;
    }
    return {
        outcome, blocker, size, reportedSize: [before?.grid ?? null, after?.grid ?? null],
        pty: [before?.pty ?? null, after?.pty ?? null],
        cleared: seeded && captured(after) ? red(after).length === 0 : null,
        cursor: [before?.cursor ?? null, after?.cursor ?? null],
        outputPainted: Boolean(painted),
        modes: { mode3: after?.mode3 ?? null, mode40: after?.mode40 ?? null },
    };
}

function viewportReady(frame, end) {
    if (!onGrid(frame, 80)) return false;
    const lines = numbers(frame);
    return lines.length === frame.grid[0] && lines.at(-1) === end &&
        lines.every((number, i) => number === end - lines.length + 1 + i);
}

function observeScroll(frames, form, checks, actions) {
    const before = frames.get(`scroll-${form}-before`);
    const after = frames.get(`scroll-${form}-after`);
    const restore = frames.get(`scroll-${form}-restore`);
    const first = numbers(before);
    const second = numbers(after);
    const restored = numbers(restore);
    const moved = first[0] - second[0];
    let blocker = failedChecks([
        [checks.restored, 'final restoration'], [checks.scroll, 'wheel control'],
        [viewportReady(before, 160), 'start viewport'], [viewportReady(after, 160 - moved), 'after viewport or delivery'],
        [same(first, restored) && actions.some(action => action.kind === 'wheel' &&
            action.delta === -200 && action.beforeSequence === restore?.observation.sequence), 'trial restoration'],
    ]);
    const movedAsRequested = form === 'bare' ? moved > 0 : moved === 7;
    if (!blocker && moved !== 0 && !movedAsRequested) blocker = 'unexpected direction or count';
    const movementOutcome = moved === 0 ? 'unsupported' : 'supported';
    const outcome = blocker ? 'inconclusive' : movementOutcome;
    return { outcome, blocker,
        moved: Number.isFinite(moved) ? moved : null, before: first, after: second, restored };
}

export function validateRunOwner(run) {
    assert.equal(run.error, undefined, 'Selected run contains a capture or launch failure');
    assert.equal(run.cleanup.passed, true);
    assert.equal(run.cleanup.leaseReleased, true);
    validateOwner(run);
}

export function deriveRun(run, read) {
    validateRunOwner(run);
    validateActions(run, read);
    const frames = new Map();
    let previousSequence = -1;
    let previousStage = -1;
    for (const step of run.steps) {
        const stage = plannedFrames.indexOf(step.name);
        assert.ok(stage > previousStage, 'Unexpected, reordered or duplicate capture');
        const frame = validateFrame(step, run, read, previousSequence);
        frames.set(step.name, frame);
        previousSequence = step.observation.sequence;
        previousStage = stage;
    }
    const checks = controls(frames, run.actions);
    const trials = Object.fromEntries(['default', 'allow'].map(trial => {
        const before = frames.get(trial === 'allow' ? 'allow-mode' : 'default-seed');
        const after = frames.get(trial + '-set');
        const set = observeResize(before, after, frames.get(trial + '-set-output'), 80, 132, checks);
        const reset = observeResize(frames.get(trial + '-reset-seed'), frames.get(trial + '-reset'),
            frames.get(trial + '-reset-output'), width(after), 80, checks);
        const wideReset = width(after) === 80 ? observeResize(frames.get(trial + '-wide-reset-seed'),
            frames.get(trial + '-wide-reset'), frames.get(trial + '-wide-reset-output'), 132, 80, checks) : null;
        return [trial, { set, reset, wideReset }];
    }));
    return {
        runId: run.runId, app: run.app, subject: run.subject, checkout: run.checkout,
        os: run.os, displayScale: run.displayScale, identity: run.identity, settings: run.settings,
        controls: checks, deccolmPaneResize: trials,
        osc720: Object.fromEntries(['bare', 'count'].map(form => [form, observeScroll(frames, form, checks, run.actions)])),
    };
}
