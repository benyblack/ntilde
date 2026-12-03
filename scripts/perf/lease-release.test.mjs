// node --test scripts/perf/lease-release.test.mjs
import assert from 'node:assert/strict';
import test from 'node:test';
import { parseLaunchRecord, releaseDecision, runsExecutable } from './lease-release.mjs';

const exe = '/Applications/iTerm.app/Contents/MacOS/iTerm2';
const dead = () => false;

test('the launched-pids file yields pids and launch intents, deduplicated', () => {
    assert.deepEqual(parseLaunchRecord(`launch ${exe}\n4321\nlaunch ${exe}\n1\nnot a pid\n`), { pids: [4321], exes: [exe] });
    assert.deepEqual(parseLaunchRecord(undefined), { pids: [], exes: [] });
});

test('a command line runs an executable only when the executable is its program, not an argument', () => {
    assert.equal(runsExecutable(exe, exe), true);
    assert.equal(runsExecutable(`${exe} -psn_0`, exe), true);
    assert.equal(runsExecutable(`python3 run_leaders.py --app ${exe}`, exe), false);
    assert.equal(runsExecutable(`${exe}Helper`, exe), false);
});

test('a live recorded pid or a marked survivor keeps the lease, acknowledged or not', () => {
    const record = { pids: [10, 11], exes: [exe] };
    for (const acknowledged of [true, false]) {
        assert.equal(releaseDecision({ record, acknowledged, alive: pid => pid === 11, commands: [], markedSurvivors: [] }).release, false);
        assert.equal(releaseDecision({ record, acknowledged, alive: dead, commands: [], markedSurvivors: [99] }).release, false);
    }
});

test('an acknowledged cleanup with nothing alive releases', () => {
    const decision = releaseDecision({ record: { pids: [10], exes: [exe] }, acknowledged: true, alive: dead, commands: [], markedSurvivors: [] });
    assert.equal(decision.release, true);
});

test('without an acknowledgement, an executable the run set out to launch that is still running keeps the lease', () => {
    // The interruption came between the spawn and the pid being recorded: no pid, but the app runs.
    const decision = releaseDecision({ record: { pids: [], exes: [exe] }, acknowledged: false, alive: dead,
        commands: [`${exe} -psn_0_123`], markedSurvivors: [] });
    assert.equal(decision.release, false);
    assert.match(decision.reason, /no cleanup acknowledgement/);
});

test('without an acknowledgement, the lease is released only when the independent check finds nothing running', () => {
    const decision = releaseDecision({ record: { pids: [10], exes: [exe] }, acknowledged: false, alive: dead,
        commands: ['/usr/bin/top', `node x.mjs ${exe}`], markedSurvivors: [] });
    assert.equal(decision.release, true);
    assert.match(decision.reason, /independent check/);
});
