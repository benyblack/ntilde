import assert from 'node:assert/strict';
import test from 'node:test';
import { mkdtempSync, readFileSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { deriveRun } from './legacy-comparison/grade.mjs';
import { checkPublication, withArchive } from './legacy-comparison/publication.mjs';
import { deccolm, osc720 } from './legacy-comparison/protocol.mjs';
import { writeITermDynamicProfile } from './legacy-comparison/iterm-profile.mjs';

const directory = new URL('../../docs/qa/terminfo/2026-11-29-legacy-comparison/', import.meta.url);

test('recreates the comparison from original application captures and PTY observations', () => {
    const files = checkPublication(name => {
        const text = readFileSync(new URL(name, directory), 'utf8');
        if (name === 'report.md') return text.replaceAll('\r\n', '\n').replaceAll('\n', '\r\n');
        return text;
    });
    const results = JSON.parse(files['report.json']).runs;
    assert.deepEqual(results.map(run => [run.subject, run.controls.resize, run.controls.scroll]), [
        ['ntilde', true, true], ['iterm2', true, true], ['iterm2-resize-allowed', true, true], ['ghostty', true, true],
    ]);
    for (const run of results) {
        const effect = run.subject === 'iterm2-resize-allowed' ? 'supported' : 'unsupported';
        assert.equal(run.deccolm.default.set.outcome, 'unsupported');
        assert.equal(run.deccolm.allow.set.outcome, effect);
        assert.equal((run.deccolm.allow.wideReset ?? run.deccolm.allow.reset).outcome, effect);
        assert.equal(run.osc720.bare.outcome, 'unsupported');
        assert.equal(run.osc720.count.outcome, 'unsupported');
        const changedScreen = run.subject === 'iterm2-resize-allowed' || run.subject === 'ghostty';
        assert.equal(run.deccolm.allow.set.cleared, changedScreen);
        assert.deepEqual(run.deccolm.allow.set.cursor[1], run.subject === 'ghostty' ? [1, 1] : [4, 7]);
        assert.equal(run.deccolm.allow.set.outputPainted, true);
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
        assert.equal(result.deccolm.default.set.outcome, 'inconclusive');
        assert.match(result.deccolm.default.set.blocker, /trusted resize control/);
        assert.equal(result.osc720.count.outcome, 'inconclusive');
        assert.match(result.osc720.count.blocker, /wheel control/);

        raw.steps = raw.steps.filter(step => step.name !== 'final');
        const unrestored = deriveRun(raw, read);
        assert.match(unrestored.deccolm.default.set.blocker, /final restoration/);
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
