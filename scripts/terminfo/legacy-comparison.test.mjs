import assert from 'node:assert/strict';
import test from 'node:test';
import { mkdtempSync, readFileSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { deriveRun } from './legacy-comparison/grade.mjs';
import { deriveClamp } from './legacy-comparison/clamp-grade.mjs';
import { clampPlan, peerClampPlan } from './legacy-comparison/clamp-plan.mjs';
import { derivePeerClamp } from './legacy-comparison/peer-clamp-grade.mjs';
import { checkPublication, withArchive } from './legacy-comparison/publication.mjs';
import { deccolm, osc720 } from './legacy-comparison/protocol.mjs';
import { writeITermDynamicProfile } from './legacy-comparison/iterm-profile.mjs';

const directory = new URL('../../docs/qa/terminfo/2026-11-29-legacy-comparison/', import.meta.url);

function tuple(retest, name) {
    const step = retest.observations.find(observation => observation.name === name);
    return [step.cursor[1], step.reportedPane[1], step.pty[1]];
}

test('the peer collection fences the same DECCOLM and cursor writes in the same order', () => {
    assert.deepEqual(peerClampPlan.map(step => [step.name, step.modeRequest + step.payload, step.resize]),
        clampPlan.map(step => [step.name, step.payload, step.resize]));
});

test('recreates the comparison from original application captures and PTY observations', () => {
    const files = checkPublication(name => {
        const text = readFileSync(new URL(name, directory), 'utf8');
        if (name === 'report.md') return text.replaceAll('\r\n', '\n').replaceAll('\n', '\r\n');
        return text;
    });
    const report = JSON.parse(files['report.json']);
    const results = report.runs;
    const retest = report.ghosttyDeccolmInternalGrid;
    assert.equal(retest.outcome, 'supported');
    assert.deepEqual(tuple(retest, 'disabled-set'), [80, 80, 80]);
    assert.deepEqual(tuple(retest, 'set'), [132, 80, 80]);
    assert.deepEqual(tuple(retest, 'reset'), [80, 80, 80]);
    assert.deepEqual(tuple(retest, 'native-wide'), [132, 132, 132]);
    assert.deepEqual(tuple(retest, 'wide-reset'), [80, 132, 132]);
    assert.deepEqual(report.peerDeccolmInternalGrid.map(sample => [
        sample.profile, sample.outcome, tuple(sample, 'disabled-set'), tuple(sample, 'set'),
        tuple(sample, 'reset'), tuple(sample, 'wide-reset'),
    ]), [
        ['ntilde', 'unsupported', [80, 80, 80], [80, 80, 80], [80, 80, 80], [132, 132, 132]],
        ['iterm2', 'unsupported', [80, 80, 80], [80, 80, 80], [80, 80, 80], [132, 132, 132]],
        ['iterm2-resize-allowed', 'supported', [80, 80, 80], [132, 132, 132], [80, 80, 80], [80, 80, 80]],
    ]);
    assert.equal(retest.observations.find(step => step.name === 'set').request, '1b5b3f33681b5b323b35303048');
    assert.deepEqual(results.map(run => [run.subject, run.controls.resize, run.controls.scroll]), [
        ['ntilde', true, true], ['iterm2', true, true], ['iterm2-resize-allowed', true, true], ['ghostty', true, true],
    ]);
    for (const run of results) {
        const effect = run.subject === 'iterm2-resize-allowed' ? 'supported' : 'unsupported';
        assert.equal(run.deccolmPaneResize.default.set.outcome, 'unsupported');
        assert.equal(run.deccolmPaneResize.allow.set.outcome, effect);
        assert.equal((run.deccolmPaneResize.allow.wideReset ?? run.deccolmPaneResize.allow.reset).outcome, effect);
        assert.equal(run.osc720.bare.outcome, 'unsupported');
        assert.equal(run.osc720.count.outcome, 'unsupported');
        const changedScreen = run.subject === 'iterm2-resize-allowed' || run.subject === 'ghostty';
        assert.equal(run.deccolmPaneResize.allow.set.cleared, changedScreen);
        assert.deepEqual(run.deccolmPaneResize.allow.set.cursor[1], run.subject === 'ghostty' ? [1, 1] : [4, 7]);
        assert.equal(run.deccolmPaneResize.allow.set.outputPainted, true);
    }
});

test('the DECCOLM and OSC 720 writes match the independent byte literals', () => {
    assert.deepEqual(deccolm, { allow: '1b5b3f343068', set: '1b5b3f3368', reset: '1b5b3f336c', disallow: '1b5b3f34306c' });
    assert.deepEqual(osc720, { bare: '1b5d37323007', count: '1b5d3732303b371b5c' });
});

test('rejects cross-pane screenshots, different request bytes and changed PNGs', () => {
    withArchive(fileURLToPath(new URL('ntilde.zip', directory)), (raw, read) => {
        const differentPane = structuredClone(raw);
        differentPane.steps[0].captureEnd.id += 1;
        assert.throws(() => deriveRun(differentPane, read), /Foreign native window/);
        const differentRequest = structuredClone(raw);
        differentRequest.steps.find(step => step.name === 'default-set').write.written = deccolm.reset;
        assert.throws(() => deriveRun(differentRequest, read), /Request bytes changed/);
        assert.throws(() => deriveRun(raw, path => path === 'initial.png' ? Buffer.from('other') : read(path)),
            /Capture digest changed/);
    });
});

test('an absent positive control or an unrestored pane cannot qualify a negative result', () => {
    withArchive(fileURLToPath(new URL('ntilde.zip', directory)), (raw, read) => {
        raw.steps = raw.steps.filter(step => step.name !== 'resize-wide' && step.name !== 'scroll-wheel-up');
        const result = deriveRun(raw, read);
        assert.equal(result.deccolmPaneResize.default.set.outcome, 'inconclusive');
        assert.match(result.deccolmPaneResize.default.set.blocker, /trusted resize control/);
        assert.equal(result.osc720.count.outcome, 'inconclusive');
        assert.match(result.osc720.count.blocker, /wheel control/);

        raw.steps = raw.steps.filter(step => step.name !== 'final');
        const unrestored = deriveRun(raw, read);
        assert.match(unrestored.deccolmPaneResize.default.set.blocker, /final restoration/);
        assert.match(unrestored.osc720.count.blocker, /final restoration/);
    });
});

test('the permission profile can be provisioned in a fresh iTerm2 directory', () => {
    const root = mkdtempSync(join(tmpdir(), 'legacy-profile-'));
    try {
        const directory = join(root, 'iTerm2', 'DynamicProfiles');
        const profile = { Name: 'Disposable QA', 'Disable Window Resizing': false };
        const path = writeITermDynamicProfile(directory, 'test', profile);
        assert.deepEqual(JSON.parse(readFileSync(path, 'utf8')), { Profiles: [profile] });
        assert.throws(() => writeITermDynamicProfile(directory, 'test', { Name: 'other' }), { code: 'EEXIST' });
        if (process.platform !== 'win32') {
            assert.equal(statSync(directory).mode & 0o077, 0);
            assert.equal(statSync(path).mode & 0o077, 0);
        }
    } finally {
        rmSync(root, { recursive: true, force: true });
    }
});

test('a pane-width reply cannot substitute for the internal cursor clamp', () => {
    withArchive(fileURLToPath(new URL('ghostty-deccolm-clamp.zip', directory)), (raw, read) => {
        const { observation } = raw.steps.find(step => step.name === 'set');
        const reply = Buffer.from(observation.reply, 'hex').toString('ascii');
        observation.reply = Buffer.from(reply.replace('\x1b[2;132R', '\x1b[2;80R'), 'ascii').toString('hex');
        const replaced = path => path === `reply-${observation.sequence}.json`
            ? JSON.stringify(observation) : read(path);
        assert.throws(() => deriveClamp(raw, replaced), /set cursor clamp/);
    });
});

test('the permitted iTerm2 width request requires a verified foreground pane', () => {
    const archive = new URL('iterm2-resize-allowed-deccolm-clamp.zip', directory);
    withArchive(fileURLToPath(archive), (raw, read) => {
        raw.steps.find(step => step.name === 'set').before.active = false;
        assert.throws(() => derivePeerClamp(raw, read), /Native window was inactive/);
    });
});
