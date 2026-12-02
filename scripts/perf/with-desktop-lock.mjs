#!/usr/bin/env node
// Run one command while holding the shared desktop-collection lease (scripts/terminfo/desktop-lock.mjs), so a
// performance collection never overlaps a terminfo GUI collection in another worktree. The lease is waited for
// (NTILDE_DESKTOP_LOCK_WAIT_SECONDS, default 1800 s) and never stolen. The child is expected to quit every app it
// launched; it reports the PIDs it launched in $PERF_LAUNCHED_PIDS_FILE (one per line) and the lease is released
// only when none of them is still alive, otherwise it is retained for an explicit recovery.
//
// Usage: node scripts/perf/with-desktop-lock.mjs -- <command> [args...]
import { spawn } from 'node:child_process';
import { mkdtempSync, readFileSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { acquireDesktopLease } from '../terminfo/desktop-lock.mjs';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const separator = process.argv.indexOf('--');
const command = separator >= 0 ? process.argv.slice(separator + 1) : [];
if (command.length === 0) {
    console.error('usage: node scripts/perf/with-desktop-lock.mjs -- <command> [args...]');
    process.exit(2);
}

const waitSeconds = Number(process.env.NTILDE_DESKTOP_LOCK_WAIT_SECONDS ?? 1800);
const lease = await acquireDesktopLease({ entrypoint: 'perf-with-desktop-lock', worktree: repo, waitMs: Math.round(waitSeconds * 1000) });
console.error(`[perf-lock] holding desktop lease ${lease.leaseId}`);
const pidsFile = join(mkdtempSync(join(tmpdir(), 'ntilde-perf-lease-')), 'launched-pids');
lease.noteLaunchAttempt();

const alive = pid => { try { process.kill(pid, 0); return true; } catch (error) { return error.code === 'EPERM'; } };
const forward = signal => () => child.kill(signal);
const child = spawn(command[0], command.slice(1), { stdio: 'inherit', env: { ...process.env, PERF_LAUNCHED_PIDS_FILE: pidsFile, PERF_DESKTOP_LEASE: lease.leaseId } });
process.on('SIGINT', forward('SIGINT'));
process.on('SIGTERM', forward('SIGTERM'));
const code = await new Promise(done => child.on('exit', (status, signal) => done(status ?? (signal ? 128 : 1))));

const launched = existsSync(pidsFile)
    ? readFileSync(pidsFile, 'utf8').split('\n').map(Number).filter(pid => Number.isSafeInteger(pid) && pid > 1)
    : [];
const survivors = launched.filter(alive);
if (survivors.length > 0) {
    lease.retain(`perf harness left launched apps running: ${survivors.join(',')}`);
    console.error(`[perf-lock] RETAINED lease ${lease.leaseId}: launched pids still alive ${survivors.join(',')}`);
    process.exit(code || 1);
}
lease.attestCleanup(`perf harness: ${launched.length} launched pids exited`);
lease.release();
console.error(`[perf-lock] released desktop lease ${lease.leaseId}`);
process.exit(code);
