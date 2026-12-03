// node --test scripts/perf/lease-release.test.mjs
import assert from 'node:assert/strict';
import test from 'node:test';
import { createCanceller, parseLaunchRecord, parseLstart, releaseDecision, runsExecutable } from './lease-release.mjs';

const exe = '/Applications/iTerm.app/Contents/MacOS/iTerm2';
const dead = () => false;
const noStart = () => undefined;
const procs = commands => commands.map((command, i) => ({ pid: 1000 + i, command, program: command.split(' ')[0] }));

test('the launched-pids file yields pids and launch intents, deduplicated', () => {
    assert.deepEqual(parseLaunchRecord(`launch ${exe}\n4321 1796309078\n4322\nlaunch ${exe}\n1\nnot a pid\nhelpers iTermServer- 7,8\n`),
        { pids: [{ pid: 4321, start: 1796309078 }, { pid: 4322, start: undefined }], exes: [exe], helpers: [{ pattern: 'iTermServer-', baseline: [7, 8] }] });
    assert.deepEqual(parseLaunchRecord(undefined), { pids: [], exes: [], helpers: [] });
});

test('a command line runs an executable only when the executable is its program, not an argument', () => {
    assert.equal(runsExecutable(exe, exe), true);
    assert.equal(runsExecutable(`${exe} -psn_0`, exe), true);
    assert.equal(runsExecutable(`python3 run_leaders.py --app ${exe}`, exe), false);
    assert.equal(runsExecutable(`${exe}Helper`, exe), false);
});

test('a live recorded pid or a marked survivor keeps the lease, acknowledged or not', () => {
    const record = { pids: [{ pid: 10 }, { pid: 11, start: 500 }], exes: [exe], helpers: [] };
    for (const acknowledged of [true, false]) {
        const base = { record, acknowledged, processes: [], markedSurvivors: [] };
        assert.equal(releaseDecision({ ...base, alive: pid => pid === 11, startOf: () => 501 }).release, false);
        assert.equal(releaseDecision({ ...base, alive: dead, startOf: noStart, markedSurvivors: [99] }).release, false);
    }
});

test('a recorded pid now reused by a process that started at another time does not keep the lease', () => {
    const record = { pids: [{ pid: 11, start: 500 }], exes: [], helpers: [] };
    const decision = releaseDecision({ record, acknowledged: true, alive: () => true, startOf: () => 9000, processes: [], markedSurvivors: [] });
    assert.equal(decision.release, true);
});

test('a live recorded pid whose start time cannot be read keeps the lease', () => {
    const record = { pids: [{ pid: 11, start: 500 }], exes: [], helpers: [] };
    const decision = releaseDecision({ record, acknowledged: true, alive: () => true, startOf: noStart, processes: [], markedSurvivors: [] });
    assert.equal(decision.release, false);
    assert.match(decision.reason, /launched pids still alive: 11/);
});

test('an acknowledged cleanup with nothing alive releases', () => {
    const decision = releaseDecision({ record: { pids: [{ pid: 10 }], exes: [exe], helpers: [] }, acknowledged: true, alive: dead,
        startOf: noStart, processes: [], markedSurvivors: [] });
    assert.equal(decision.release, true);
});

test('without an acknowledgement, an executable the run set out to launch that is still running keeps the lease', () => {
    // The interruption came between the spawn and the pid being recorded: no pid, but the app runs.
    const decision = releaseDecision({ record: { pids: [], exes: [exe], helpers: [] }, acknowledged: false, alive: dead,
        startOf: noStart, processes: procs([`${exe} -psn_0_123`]), markedSurvivors: [] });
    assert.equal(decision.release, false);
    assert.match(decision.reason, /no cleanup acknowledgement/);
});

test('without an acknowledgement, the lease is released only when the independent check finds nothing running', () => {
    const decision = releaseDecision({ record: { pids: [{ pid: 10 }], exes: [exe], helpers: [{ pattern: 'iTermServer-', baseline: [1001] }] },
        acknowledged: false, alive: dead, startOf: noStart, processes: procs(['/usr/bin/top', 'iTermServer-3.7.9 users']), markedSurvivors: [] });
    assert.equal(decision.release, true);
    assert.match(decision.reason, /independent check/);
});

test('without an acknowledgement, a helper newer than its pre-launch baseline keeps the lease', () => {
    const decision = releaseDecision({ record: { pids: [], exes: [], helpers: [{ pattern: 'iTermServer-', baseline: [1000] }] },
        acknowledged: false, alive: dead, startOf: noStart, processes: procs(['iTermServer-3.7.9 users', 'iTermServer-3.7.9 ours']), markedSurvivors: [] });
    assert.equal(decision.release, false);
    assert.match(decision.reason, /helper newer than the baseline runs: 1001/);
});

test('a process that only mentions the helper name in its arguments is not a helper', () => {
    const decision = releaseDecision({ record: { pids: [], exes: [], helpers: [{ pattern: 'iTermServer-', baseline: [] }] },
        acknowledged: false, alive: dead, startOf: noStart, processes: procs(['/usr/bin/grep iTermServer-']), markedSurvivors: [] });
    assert.equal(decision.release, true);
});

test('ps lstart text parses as local time, and anything else as unknown', () => {
    assert.equal(parseLstart('Thu Dec  3 15:44:38 2026'), new Date(2026, 11, 3, 15, 44, 38).getTime() / 1000);
    assert.equal(parseLstart(''), undefined);
    assert.equal(parseLstart('garbage'), undefined);
});

test('cancellation signals the group once, starts its deadline at once, and kills on expiry or a second signal', () => {
    const sent = [], timers = [];
    let alive = true;
    const cancel = createCanceller({ signalGroup: signal => sent.push(signal), groupAlive: () => alive, graceMs: 120000,
        setTimer: (run, ms) => timers.push({ run, ms }) });
    assert.equal(cancel('SIGTERM'), 'signalled');
    assert.deepEqual(sent, ['SIGTERM']);
    assert.deepEqual(timers.map(t => t.ms), [120000]); // armed on the signal, not after the group exits
    timers[0].run(); // the collector ignored SIGTERM: the deadline kills the group
    assert.deepEqual(sent, ['SIGTERM', 'SIGKILL']);
    assert.equal(cancel('SIGINT'), 'killed'); // a second signal does not restart the grace period
    assert.deepEqual(sent, ['SIGTERM', 'SIGKILL', 'SIGKILL']);
    assert.equal(timers.length, 1);
    alive = false;
    const quiet = [], later = [];
    createCanceller({ signalGroup: signal => quiet.push(signal), groupAlive: () => false, graceMs: 1, setTimer: run => later.push(run) })('SIGINT');
    later[0]();
    assert.deepEqual(quiet, ['SIGINT']); // a group that already exited is not killed
});
