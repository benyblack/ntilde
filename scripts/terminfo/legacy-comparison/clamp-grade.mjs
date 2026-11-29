import assert from 'node:assert/strict';
import { clampPlan, clampSubject } from './clamp-plan.mjs';
import { validateExchange, validateRunOwner, validateWindow } from './grade.mjs';
import { parseReply, query } from './protocol.mjs';

const bounds = ({ x, y, width, height }) => [x, y, width, height];

export function readClampReply(hex, name) {
    const observed = parseReply(hex);
    const reply = Buffer.from(hex, 'hex').toString('ascii');
    assert.equal(observed.delivered, true, `${name} has no completed DA fence`);
    assert.equal([...reply.matchAll(/\x1b\[\d+;\d+R/g)].length, 1, `${name} needs one CPR`);
    return observed;
}

function readClamp(frame, step, rows, run, read) {
    validateExchange(frame.observation, step.payload + query, run, read, true);
    const observed = readClampReply(frame.observation.reply, step.name);
    assert.deepEqual(observed.cursor, step.cursor, `${step.name} cursor clamp`);
    assert.deepEqual([observed.mode3, observed.mode40], step.modes, `${step.name} mode state`);
    assert.deepEqual(frame.observation.pty, [rows, step.pane], `${step.name} kernel PTY`);
    assert.deepEqual(observed.grid, [rows, step.pane], `${step.name} reported pane size`);
    validateWindow(frame.before, run.owner, false);
    validateWindow(frame.after, run.owner, false);
    assert.deepEqual(bounds(frame.before), bounds(frame.after), `${step.name} pane moved during the exchange`);
    return {
        name: step.name, request: step.payload, cursor: observed.cursor,
        modes: { mode3: observed.mode3, mode40: observed.mode40 },
        reportedPane: observed.grid, pty: frame.observation.pty, nativeWindow: frame.after,
    };
}

function checkResizeActions(frame, previous, step, actions) {
    assert.ok(previous.observation.sequence < frame.observation.sequence, 'Stale clamp readback');
    const windowActions = actions.filter(action =>
        action.start.sequence > previous.observation.sequence && action.start.sequence < frame.observation.sequence);
    if (!step.resize) {
        assert.equal(windowActions.length, 0, `${step.name} has an unexpected native resize`);
        assert.deepEqual(bounds(previous.after), bounds(frame.before), `${step.name} changed the native pane`);
        return;
    }
    assert.ok(windowActions.length > 0, `${step.name} needs a trusted native resize`);
    assert.ok(windowActions.every(action => action.target === step.resize), `${step.name} resize target`);
    assert.deepEqual(bounds(windowActions[0].before), bounds(previous.after), `${step.name} resize start window`);
    assert.deepEqual(bounds(windowActions.at(-1).after), bounds(frame.before), `${step.name} resize end window`);
    assert.equal(Math.sign(frame.after.width - previous.after.width),
        Math.sign(step.resize - previous.observation.pty[1]));
}

function checkActions(run, read) {
    for (const action of run.actions) {
        assert.equal(action.kind, 'resize');
        validateExchange(action.start, query, run, read);
        validateWindow(action.before, run.owner, false);
        validateWindow(action.after, run.owner, false);
        const { steps } = run;
        assert.ok(action.start.sequence < steps.at(-1).observation.sequence, 'Late resize action');
        if (action.start.sequence < steps[0].observation.sequence)
            assert.equal(action.target, 80, 'Unexpected preparation resize target');
    }
}

export function deriveClamp(run, read) {
    assert.equal(run.app, 'ghostty');
    assert.equal(run.subject, clampSubject);
    validateRunOwner(run);
    assert.deepEqual(JSON.parse(read('ready.json')), run.owner.worker);
    assert.deepEqual(run.steps.map(step => step.name), clampPlan.map(step => step.name), 'Incomplete cursor-clamp plan');
    checkActions(run, read);
    const initial = run.steps[0];
    const final = run.steps.at(-1);
    assert.deepEqual(bounds(initial.after), bounds(final.after), 'Original pane bounds were not restored');
    const observations = clampPlan.map((step, index) => {
        const frame = run.steps[index];
        const evidence = readClamp(frame, step, initial.observation.pty[0], run, read);
        if (index > 0) checkResizeActions(frame, run.steps[index - 1], step, run.actions);
        return evidence;
    });
    return {
        outcome: 'supported', runId: run.runId, checkout: run.checkout, identity: run.identity,
        os: run.os, settings: run.settings, query, observations,
    };
}
