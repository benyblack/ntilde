import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { burst, clockMs, groups, hash, holdMs, numberedWrites, prefix, prepare, restore } from './decsscls-contract.mjs';
import { rawInputCapture } from './input-bytes.mjs';
import { assertPrivateFile, requestOwner, verifyNtildeOutput } from './ownership.mjs';
import { write } from './static-images-collector.mjs';
import { withOwnedOutput } from './terminal-output.mjs';

async function runTrial(capture, group) {
    const writes = [];
    const startMs = clockMs();
    const sample = await capture.capture(async () => {
        const commands = group.rate ? numberedWrites : [burst];
        for (const [index, bytes] of commands.entries()) {
            if (index > 0) await delay(Math.max(0, startMs + index * 1000 / group.rate - clockMs())); // NOSONAR: schedule each row against the common start.
            const writeStart = clockMs();
            await write(process.stdout, bytes); // NOSONAR: preserve the order of the PTY writes.
            writes.push({ sha256: hash(bytes), startMs: writeStart, endMs: clockMs() });
        }
    });
    const fenceMs = clockMs();
    // Leave the observer running regardless of the time it took the stream to answer the fence.
    while (clockMs() < writes[0].startMs + holdMs) await delay(10); // NOSONAR: wait through the full presentation window.
    return { writes, sample, fenceMs, endMs: clockMs() };
}

async function collect(send) {
    const capture = rawInputCapture(process.stdin, process.stdout);
    let reset;
    async function fenced(bytes) {
        const startMs = clockMs();
        const sample = await capture.capture(() => write(process.stdout, bytes));
        return { bytes, startMs, fenceMs: clockMs(), sample };
    }
    try {
        const { rows, cursorVisible } = await send('start');
        reset = restore(cursorVisible);
        await delay(200);
        for (const [index, group] of groups.entries()) {
            await send('arm', { id: group.id, setup: await fenced(prepare(rows, index)) }); // NOSONAR: observe the prepared same pane before its trial.
            await delay(150); // NOSONAR: give the native observer a chance to capture the isolated anchor.
            await send('trial', { id: group.id, trial: await runTrial(capture, group) }); // NOSONAR: each trial needs its own ordered fence.
        }
        const restoration = await fenced(reset);
        await delay(220);
        if (capture.failed) throw new Error('Unexpected terminal input while capturing presentation');
        capture.dispose();
        await send('seal', { restoration, attempt: capture.lastAttempt });
    } catch (error) {
        try { if (reset) await write(process.stdout, reset); }
        catch (cleanup) { throw new AggregateError([error, cleanup], 'Presentation trial and terminal reset failed'); }
        throw error;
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
            await collect((stage, details) => owner(prefix + stage, details));
        });
        await owner('done');
    } catch (error) {
        await owner('failed', { error: error.message }).catch(() => {});
        throw error;
    }
}

await main(process.argv[2]);
