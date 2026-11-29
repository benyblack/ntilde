import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { clockMs, hash } from './decsscls-contract.mjs';

export const frameDirectory = 'presentation';
export const nativeFile = 'native-capture.json';
const source = fileURLToPath(new URL('./decsscls-window.swift', import.meta.url));

export function compileWindowObserver(run) {
    const binary = join(run.scratch, 'presentation-observer');
    execFileSync('/usr/bin/xcrun', ['swiftc', '-swift-version', '6', '-warnings-as-errors', '-parse-as-library', '-O', source, '-o', binary],
        { timeout: 20000 });
    return { binary, executableSha256: hash(readFileSync(binary)) };
}

export function startWindowObserver(run) {
    const directory = join(run.output, frameDirectory);
    mkdirSync(directory, { mode: 0o700 });
    const { binary, executableSha256 } = run.windowObserver;
    const requestedMs = clockMs();
    const child = spawn(binary, [String(run.app.pid), directory, '--ntilde-terminfo-worker=' + run.runId], { stdio: ['pipe', 'pipe', 'pipe'] });
    let stdout = '', stderr = '', readyMs, spawnError;
    let ready;
    const readyPromise = new Promise(resolve => { ready = resolve; });
    child.stdout.setEncoding('utf8').on('data', data => {
        stdout += data;
        if (stdout.length > 4096) child.kill('SIGKILL');
        if (!readyMs && stdout.includes('\n')) { readyMs = clockMs(); ready(true); }
    });
    child.stderr.setEncoding('utf8').on('data', data => { stderr = (stderr + data).slice(0, 2048); });
    child.stdin.on('error', () => {});
    child.once('error', error => { spawnError = error.message; ready(false); });
    const closed = new Promise(resolve => child.once('close', (code, signal) => { ready(false); resolve({ code, signal }); }));
    return {
        async ready() {
            assert.ok(await Promise.race([readyPromise, delay(3200, false, { ref: false })]),
                stderr.trim() || spawnError || 'Native frame stream is unavailable or did not become ready');
        },
        async stop() {
            const stopRequestedMs = clockMs();
            child.stdin.end('\n');
            const exit = await Promise.race([closed, delay(3000, null, { ref: false })]);
            if (!exit) {
                child.kill('SIGKILL');
                assert.ok(await Promise.race([closed, delay(2000, null, { ref: false })]), 'Native frame stream survived cleanup');
            }
            const stoppedMs = clockMs();
            const data = { executableSha256, requestedMs, readyMs: readyMs ?? null, stopRequestedMs, stoppedMs,
                exit, stdout, stderr, spawnError: spawnError ?? null };
            writeFileSync(join(run.output, nativeFile), JSON.stringify(data) + '\n', { flag: 'wx', mode: 0o600 });
            assert.ok(exit?.code === 0 && !stderr && !spawnError, stderr.trim() || spawnError || 'Native frame stream did not exit cleanly');
        },
    };
}
