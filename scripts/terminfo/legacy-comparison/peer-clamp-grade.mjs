import assert from 'node:assert/strict';
import { isDeepStrictEqual } from 'node:util';
import { peerClampPlan, peerClampSubjects } from './clamp-plan.mjs';
import { readClampReply } from './clamp-grade.mjs';
import { validateExchange, validateRunOwner, validateWindow } from './grade.mjs';
import { query } from './protocol.mjs';

const bounds = ({ x, y, width, height }) => [x, y, width, height];

function checkProfile(run) {
    const profile = peerClampSubjects[run.subject];
    assert.ok(Object.hasOwn(peerClampSubjects, run.subject), 'Unknown peer clamp profile');
    if (profile === 'ntilde') {
        assert.equal(run.app, 'ntilde');
        assert.equal(run.settings.privateAppData, true);
    } else {
        assert.equal(run.app, 'iterm2');
        const permitResize = profile === 'iterm2-resize-allowed';
        assert.equal(run.settings.fields['Disable Window Resizing'], !permitResize);
        if (permitResize) assert.equal(run.profileRemoved, true);
    }
    return profile;
}

function checkMutation(frame, step, run, read) {
    if (!step.modeRequest) {
        assert.equal(frame.mutation, null);
        assert.equal(frame.afterMutation, null);
        assert.deepEqual(bounds(frame.before), bounds(frame.beforeClamp), 'Pane moved before the cursor write');
        return;
    }
    validateExchange(frame.mutation, step.modeRequest + query, run, read, true);
    assert.equal(frame.mutation.sequence + 1, frame.observation.sequence, 'Interleaved cursor request');
    readClampReply(frame.mutation.reply, step.name);
    validateWindow(frame.afterMutation, run.owner, false);
}

function projectStep(frame, step, rows, run, read) {
    checkMutation(frame, step, run, read);
    validateExchange(frame.observation, step.payload + query, run, read, true);
    const observed = readClampReply(frame.observation.reply, step.name);
    assert.ok(observed.grid?.[0] === rows && observed.grid[1] > 0, 'Missing pane geometry or changed row count');
    assert.deepEqual(observed.grid, frame.observation.pty, 'Settled pane and PTY dimensions disagree');
    validateWindow(frame.before, run.owner, run.subject === 'iterm2-resize-allowed-deccolm-clamp' && step.requestsWidth);
    validateWindow(frame.beforeClamp, run.owner, false);
    validateWindow(frame.after, run.owner, false);
    const row = ['prepared', 'final'].includes(step.name) ? 1 : 2;
    assert.equal(observed.cursor?.[0], row, `${step.name} cursor row`);
    assert.deepEqual(bounds(frame.beforeClamp), bounds(frame.after), 'Pane moved during the cursor readback');
    return {
        name: step.name, modeRequest: step.modeRequest, request: step.payload,
        cursor: observed.cursor, modes: { mode3: observed.mode3, mode40: observed.mode40 },
        reportedPane: observed.grid, pty: frame.observation.pty, nativeWindow: frame.after,
        activeAfterModeFence: frame.afterMutation?.active ?? null,
    };
}

function checkBoundary(previous, frame, step, actions) {
    const priorSequence = previous.observation.sequence;
    const firstSequence = (frame.mutation ?? frame.observation).sequence;
    assert.ok(priorSequence < firstSequence, 'Stale or reordered cursor exchange');
    const planned = actions.filter(action =>
        action.start.sequence > priorSequence && action.start.sequence < firstSequence);
    if (planned.length === 0) {
        if (step.resize) assert.equal(previous.observation.pty[1], step.resize, 'Missing native resize');
        assert.deepEqual(bounds(previous.after), bounds(frame.before), 'Unplanned native window change');
        return;
    }
    assert.ok(step.resize && planned.every(action => action.target === step.resize), 'Unexpected native resize');
    assert.deepEqual(bounds(planned[0].before), bounds(previous.after), 'Native resize start bounds differ');
    assert.deepEqual(bounds(planned.at(-1).after), bounds(frame.before), 'Native resize end bounds differ');
    assert.equal(Math.sign(frame.before.width - previous.after.width),
        Math.sign(step.resize - previous.observation.pty[1]), 'Native resize moved in the wrong direction');
}

function checkActions(run, read) {
    for (const action of run.actions) {
        assert.equal(action.kind, 'resize');
        validateExchange(action.start, query, run, read);
        validateWindow(action.before, run.owner, false);
        validateWindow(action.after, run.owner, false);
        assert.ok(action.start.sequence < run.steps.at(-1).observation.sequence, 'Late resize action');
        if (action.start.sequence < run.steps[0].observation.sequence)
            assert.equal(action.target, 80, 'Unexpected preparation resize');
    }
}

const controls = [
    ['prepared', 1, 1, 80],
    ['in-range', 2, 73, 80],
    ['baseline-clamp', 2, 80, 80],
    ['disabled-set', 2, 80, 80],
    ['native-wide', 2, 132, 132],
    ['native-restored', 2, 80, 80],
    ['final', 1, 1, 80],
];

function gradeWidth(observations, profile) {
    const steps = new Map(observations.map(step => [step.name, step]));
    for (const [name, row, column, pane] of controls) {
        assert.deepEqual(steps.get(name).cursor, [row, column], `${name} cursor control`);
        assert.equal(steps.get(name).reportedPane[1], pane, `${name} native dimension control`);
    }
    const column = name => steps.get(name).cursor[1];
    const cycle = ['enable', 'set', 'reset'].map(column);
    const wideReset = ['wide-enable', 'wide-reset'].map(column);
    if (isDeepStrictEqual(cycle, [80, 132, 80]) && isDeepStrictEqual(wideReset, [132, 80]))
        return { outcome: 'supported', blocker: null };
    if (isDeepStrictEqual(cycle, [80, 80, 80]) && isDeepStrictEqual(wideReset, [132, 132])) {
        const settledInForeground = ['set', 'reset', 'wide-reset'].map(name => steps.get(name))
            .every(({ activeAfterModeFence, nativeWindow }) => activeAfterModeFence && nativeWindow.active);
        if (profile === 'iterm2-resize-allowed' && !settledInForeground)
            return { outcome: 'inconclusive', blocker: 'The permitted iTerm2 window lost foreground during settling' };
        return { outcome: 'unsupported', blocker: null };
    }
    return { outcome: 'inconclusive', blocker: `Unexpected internal columns ${cycle.join('→')}, wide reset ${wideReset.join('→')}` };
}

export function derivePeerClamp(run, read) {
    validateRunOwner(run);
    const profile = checkProfile(run);
    assert.deepEqual(JSON.parse(read('ready.json')), run.owner.worker);
    assert.deepEqual(run.steps.map(step => step.name), peerClampPlan.map(step => step.name), 'Incomplete peer clamp plan');
    checkActions(run, read);
    const initial = run.steps[0];
    assert.deepEqual(bounds(initial.after), bounds(run.steps.at(-1).after), 'Prepared native bounds were not restored');
    const observations = peerClampPlan.map((step, index) => {
        const frame = run.steps[index];
        if (index > 0) checkBoundary(run.steps[index - 1], frame, step, run.actions);
        return projectStep(frame, step, initial.observation.pty[0], run, read);
    });
    assert.deepEqual(observations[0].modes, observations.at(-1).modes, 'Prepared mode state was not restored');
    return {
        ...gradeWidth(observations, profile), profile, runId: run.runId, checkout: run.checkout, identity: run.identity,
        os: run.os, settings: run.settings, query, observations,
    };
}
