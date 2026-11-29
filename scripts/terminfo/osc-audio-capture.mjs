import { execFileSync, spawn } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { hash } from './osc-audio-contract.mjs';

const usage = '<?xml version="1.0" encoding="UTF-8"?>'
    + '<plist version="1.0"><dict><key>CFBundleIdentifier</key><string>dev.ntilde.qa.osc440</string>'
    + '<key>NSAudioCaptureUsageDescription</key><string>Measure synthetic playback for Ntilde OSC 440 QA.</string></dict></plist>';

export function compileTap(scratch) {
    const source = fileURLToPath(new URL('./osc-audio-tap.m', import.meta.url));
    const executable = join(scratch, 'audio-tap'), plist = join(scratch, 'tap-info.plist');
    writeFileSync(plist, usage, { mode: 0o600, flag: 'wx' });
    execFileSync('/usr/bin/xcrun', ['clang', '-fobjc-arc', '-O2', '-Wall', '-Wextra', '-Werror', '-Wno-unused-parameter',
        '-framework', 'Foundation', '-framework', 'CoreAudio', '-Xlinker', '-sectcreate', '-Xlinker', '__TEXT',
        '-Xlinker', '__info_plist', '-Xlinker', plist, source, '-o', executable], { timeout: 20000 });
    return { executable, executableSha256: hash(readFileSync(executable)) };
}

export function startTap({ executable, executableSha256 }, runId) {
    const child = spawn(executable, ['--ntilde-terminfo-worker=' + runId], { stdio: ['pipe', 'pipe', 'pipe'] });
    const messages = [];
    let stderr = '', diagnostic;
    child.stdin.on('error', () => {}); // The native side can exit before readiness.
    child.stderr.setEncoding('utf8').on('data', data => { stderr = (stderr + data).slice(0, 2048); });
    const lines = createInterface({ input: child.stdout, crlfDelay: Infinity });
    const ready = new Promise(resolve => {
        lines.on('line', line => {
            if (messages.length >= 2 || line.length > 2_000_000) {
                diagnostic = 'Unexpected tap output length';
                child.kill();
                return;
            }
            try { messages.push(JSON.parse(line)); }
            catch { diagnostic = 'Malformed tap output'; child.kill(); }
            resolve();
        });
        child.once('error', error => { diagnostic = 'Tap launch failed (' + error.code + ')'; resolve(); });
        child.once('close', resolve);
    });
    const closed = new Promise(resolve => child.once('close', (code, signal) => resolve({ code, signal })));
    return {
        async waitUntilReady() {
            await Promise.race([ready, delay(4000, undefined, { ref: false })]);
            if (!messages.length && child.exitCode === null && child.signalCode === null && !diagnostic) {
                diagnostic = 'Tap readiness timed out';
                child.stdin.end('\n');
            }
        },
        async stop() {
            child.stdin.end('\n');
            const result = await Promise.race([closed, delay(3000, null, { ref: false })]);
            if (!result) {
                child.kill('SIGKILL');
                if (!await Promise.race([closed, delay(2000, null, { ref: false })])) throw new Error('Owned audio tap survived cleanup');
            }
            const [readyMessage, finished] = messages;
            const error = diagnostic || (result?.code !== 0 && (stderr.trim() || 'Tap exited (' + (result?.code ?? result?.signal ?? 'timeout') + ')'))
                || (messages.length !== 2 && 'Tap did not return a complete capture');
            return { executableSha256, ...(error ? { error, ready: readyMessage ?? null } : { ready: readyMessage, finished }) };
        },
    };
}
