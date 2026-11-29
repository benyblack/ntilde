import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { lstatSync, readFileSync, realpathSync } from 'node:fs';
import { dirname } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { rawInputCapture } from './input-bytes.mjs';
import { assertPrivateFile, requestOwner, verifyNtildeOutput } from './ownership.mjs';
import { write } from './static-images-collector.mjs';
import { withOwnedOutput } from './terminal-output.mjs';
import { baselineMs, clockMs, fixturePaths, guardMs, hash, homeAndErase, player, query, request, trialMs } from './osc-audio-contract.mjs';

const execute = promisify(execFile);

function fixtureProof(root) {
    const cwd = process.cwd();
    assert.equal(cwd, root);
    return { cwd, files: fixturePaths(root).map(path => {
        const stat = lstatSync(path);
        assert.ok(stat.isFile() && stat.uid === process.getuid() && (stat.mode & 0o777) === 0o600);
        assert.equal(realpathSync(path), path);
        return { path, sha256: hash(readFileSync(path)) };
    }) };
}

async function control(fixture) {
    const start = clockMs();
    let code = 0;
    try { await execute(player, [fixture], { timeout: 3000 }); }
    catch (error) { code = String(error.code ?? error.signal ?? 'unknown'); }
    return { start, end: clockMs(), command: [player, fixture], code };
}

async function exchange(capture, writes, cpr) {
    const sent = clockMs();
    const sample = await capture.capture(async () => {
        for (const bytes of writes) await write(process.stdout, bytes); // NOSONAR: preserve the ordered pinned writes.
        if (cpr) await write(process.stdout, cpr);
    });
    return { writes, query: cpr, sample, attempt: capture.lastAttempt, sent, fenced: clockMs() };
}

async function collect(root, send) {
    const capture = rawInputCapture(process.stdin, process.stdout);
    const [fixture] = fixturePaths(root);
    try {
        await send('start', { fixture: fixtureProof(root) });
        // The tap's ready message precedes its first input callback.
        await delay(guardMs);
        const start = clockMs();
        const baseline = await exchange(capture, []);
        await delay(baselineMs + 25);
        await send('baseline', { ...baseline, start, end: clockMs() });
        await delay(guardMs + 25);
        await send('before', await control(fixture));
        await delay(guardMs + 25);
        const trial = await exchange(capture, [homeAndErase, request], query);
        await delay(trialMs + 25);
        await send('trial', { ...trial, end: clockMs() });
        await delay(guardMs + 25);
        await send('after', await control(fixture));
        await delay(guardMs + 50);
        if (capture.failed) throw new Error('Unexpected terminal input during the audio observation');
        capture.dispose();
        await send('seal', { fixture: fixtureProof(root), attempt: capture.lastAttempt });
    } finally {
        capture.dispose();
    }
}

async function main(path) {
    assertPrivateFile(path);
    const config = JSON.parse(readFileSync(path, 'utf8'));
    const { tabTty: tty, originalTerminalState: original } = await verifyNtildeOutput(config, process.stdout);
    const owner = (kind, details) => requestOwner(config, kind, { ...details, tty });
    try {
        await withOwnedOutput({ tty, original, restoreInput: () => {} }, async () => {
            await owner('raw-output');
            await collect(realpathSync(dirname(path)), (stage, details) => owner('audio-' + stage, details));
        });
        await owner('done');
    } catch (error) {
        await owner('failed', { error: error.message }).catch(() => {});
        throw error;
    }
}

await main(process.argv[2]);
