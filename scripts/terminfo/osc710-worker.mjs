import { appendFileSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { assertPrivateFile, requestOwner, verifyNtildeOutput } from './ownership.mjs';
import { withOwnedOutput } from './terminal-output.mjs';
import { rawInputCapture } from './input-bytes.mjs';
import { write } from './static-images-collector.mjs';
import { leave } from './sixel-reports-contracts.mjs';
import { planFor, prefix, requireFont } from './osc710-contracts.mjs';

async function run(config) {
    const { tabTty: tty, originalTerminalState: original } = await verifyNtildeOutput(config, process.stdout);
    const request = (kind, details) => requestOwner(config, kind, { ...details, tty });
    try {
        await withOwnedOutput({ tty, original, restoreInput: () => {} }, async () => {
            await request('raw-output');
            await request(prefix + 'start');
            const capture = rawInputCapture(process.stdin, process.stdout);
            let step;
            try {
                for (step of planFor(config.runId).slice(1, -1)) {
                    const requestBytes = step.request ?? step.write;
                    const sample = requestBytes ? await capture.capture(() => write(process.stdout, requestBytes)) : null; // NOSONAR: serial PTY exchange.
                    await request(prefix + step.stage, { requestBytes, sample }); // NOSONAR: owner must verify each stage.
                }
                requireFont(!capture.failed, 'unexpected input after the final exchange');
                capture.dispose();
                await request(prefix + 'seal', { attempts: capture.lastAttempt });
            } catch (error) {
                appendFileSync(join(config.output, 'osc710-failed-attempts.jsonl'), JSON.stringify({
                    stage: step?.stage, requestHex: Buffer.from(step?.request ?? step?.write ?? '', 'ascii').toString('hex'),
                    capture: capture.lastAttempt, error: error.message,
                }) + '\n', { mode: 0o600 });
                capture.dispose();
                const failures = [error];
                await request(prefix + 'abort').catch(cause => failures.push(cause));
                await write(process.stdout, leave).catch(cause => failures.push(cause));
                if (failures.length > 1) throw new AggregateError(failures, 'OSC 710 measurement and restoration failed.');
                throw error;
            } finally { capture.dispose(); }
        });
        await request('done');
    } catch (error) {
        const message = error instanceof AggregateError ? error.errors.map(cause => cause.message).join('; ') : error.message;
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
