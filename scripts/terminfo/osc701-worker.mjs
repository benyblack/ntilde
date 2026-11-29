import { readFileSync } from 'node:fs';
import { assertPrivateFile, requestOwner, verifyNtildeOutput } from './ownership.mjs';
import { withOwnedOutput } from './terminal-output.mjs';
import { rawInputCapture } from './input-bytes.mjs';
import { write } from './static-images-collector.mjs';
import { hex, planFor, prefix, requireLocale, restore } from './osc701-contracts.mjs';

async function collect(runId, request) {
    const send = (stage, details) => request(prefix + stage, details);
    await send('start');
    const capture = rawInputCapture(process.stdin, process.stdout);
    let active;
    try {
        for (const step of planFor(runId).slice(1, -1)) {
            active = step;
            const sample = await capture.capture(() => write(process.stdout, Buffer.from(step.write, 'utf8'))); // NOSONAR: ordered PTY writes.
            await send(step.stage, { requestBytes: step.write, sample }); // NOSONAR: the owner verifies each pane snapshot before the next write.
        }
        requireLocale(!capture.failed, 'raw capture failed before seal');
        capture.dispose();
        await send('seal', { attempts: capture.lastAttempt });
    } catch (error) {
        capture.dispose();
        const failures = [error];
        // Restore inside the disposable pane even when the capture can no longer fence.
        await write(process.stdout, restore).catch(failure => failures.push(failure));
        await send('abort', { attempt: capture.lastAttempt, stage: active?.stage,
            requestHex: active ? hex(active.write) : null }).catch(failure => failures.push(failure));
        if (failures.length > 1) throw new AggregateError(failures, 'OSC 701 capture and cleanup failed.');
        throw error;
    } finally { capture.dispose(); }
}

async function run(config) {
    const { tabTty: tty, originalTerminalState: original } = await verifyNtildeOutput(config, process.stdout);
    const request = (kind, details) => requestOwner(config, kind, { ...details, tty });
    try {
        await withOwnedOutput({ tty, original, restoreInput: () => {} }, async () => {
            await request('raw-output');
            await collect(config.runId, request);
        });
        await request('done');
    } catch (error) {
        const message = error instanceof AggregateError ? error.errors.map(failure => failure.message).join('; ') : error.message;
        await request('failed', { error: message }).catch(() => {});
        throw error;
    }
}

try {
    assertPrivateFile(process.argv[2]);
    await run(JSON.parse(readFileSync(process.argv[2], 'utf8')));
} catch (error) {
    console.error(error.message);
    process.exitCode = 1;
}
