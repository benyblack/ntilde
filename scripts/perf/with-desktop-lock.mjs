#!/usr/bin/env node
// Run one command while holding the shared desktop-collection lease (scripts/terminfo/desktop-lock.mjs), so a
// performance collection never overlaps a terminfo GUI collection in another worktree. The lease is waited for
// (NTILDE_DESKTOP_LOCK_WAIT_SECONDS, default 1800 s) and never stolen. The child is expected to quit every app it
// launched; it reports what it launched in $PERF_LAUNCHED_PIDS_FILE and acknowledges a verified cleanup by creating
// $PERF_CLEANUP_ACK. The lease is released only as lease-release.mjs decides; otherwise it is retained for an explicit
// recovery. The child gets the lease's worker marker in $PERF_LEASE_MARKER and must carry it on its command line, so
// recovery (desktop-lock.mjs) refuses while a harness outlives this wrapper.
//
// Usage: node scripts/perf/with-desktop-lock.mjs -- <command> [args...]
import { execFileSync, spawn } from 'node:child_process';
import { mkdtempSync, readFileSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { acquireDesktopLease, findMarkedProcesses } from '../terminfo/desktop-lock.mjs';
import { createCanceller, parseLaunchRecord, parseLstart, releaseDecision } from './lease-release.mjs';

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
const runDir = mkdtempSync(join(tmpdir(), 'ntilde-perf-lease-'));
const pidsFile = join(runDir, 'launched-pids'), ackFile = join(runDir, 'cleanup-complete');
const marker = lease.record.markers.find(value => value.startsWith('--ntilde-terminfo-worker='));
if (!marker) {
    lease.attestCleanup('perf harness: not started (the lease has no worker marker)');
    lease.release();
    console.error('[perf-lock] the lease records no worker marker; nothing was started');
    process.exit(1);
}
lease.noteLaunchAttempt();

const alive = pid => { try { process.kill(pid, 0); return true; } catch (error) { return error.code === 'EPERM'; } };
// The child leads its own process group, so a signal reaches every tool it is running (termperf among them), not just
// the harness: a surviving termperf could otherwise launch an app after the survivor check below.
const signalGroup = (pgid, signal) => { try { process.kill(-pgid, signal); return true; } catch { return false; } };
const groupAlive = pgid => signalGroup(pgid, 0);
// The command runs under a tiny node supervisor whose own command line carries the marker, for any wrapped collector
// (one that does not put the marker on its own command line too): while it lives, lease recovery sees a marked process.
// It shares the command's process group, which the wrapper signals as a whole: it ignores SIGINT/SIGTERM (so it outlives
// the command and keeps the marker visible) and does not forward them, or the command would receive each signal twice.
const supervisor = `const { spawn } = require('node:child_process');
const [, , ...command] = process.argv;
const child = spawn(command[0], command.slice(1), { stdio: 'inherit' });
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => {});
child.on('error', error => { console.error('[perf-lock] could not start ' + command[0] + ': ' + error.message); process.exit(127); });
child.on('exit', (status, signal) => process.exit(status ?? (signal ? 128 : 1)));`;
const child = spawn(process.execPath, ['-e', supervisor, '--', marker, ...command], { stdio: 'inherit', detached: true,
    env: { ...process.env, PERF_LAUNCHED_PIDS_FILE: pidsFile, PERF_CLEANUP_ACK: ackFile, PERF_DESKTOP_LEASE: lease.leaseId,
        PERF_LEASE_MARKER: marker } });
// The harness quits each app it launched on the way out (up to about a minute for one stubborn app); past this, or on a
// second signal, the group is killed and the survivor check below decides about the lease.
const CANCEL_GRACE_MS = 120_000;
const cancel = createCanceller({ signalGroup: signal => child.pid && signalGroup(child.pid, signal),
    groupAlive: () => Boolean(child.pid) && groupAlive(child.pid), graceMs: CANCEL_GRACE_MS });
process.on('SIGINT', () => cancel('SIGINT'));
process.on('SIGTERM', () => cancel('SIGTERM'));
const code = await new Promise(done => {
    child.on('error', error => { console.error(`[perf-lock] could not start ${command[0]}: ${error.message}`); done(127); });
    child.on('exit', (status, signal) => done(status ?? (signal ? 128 : 1)));
});
if (child.pid) {
    // Anything the harness left running in its group (a tool mid-run) is stopped before the launched pids are read.
    if (groupAlive(child.pid)) signalGroup(child.pid, 'SIGTERM');
    for (let i = 0; i < 50 && groupAlive(child.pid); i++) await new Promise(r => setTimeout(r, 100));
    if (groupAlive(child.pid)) signalGroup(child.pid, 'SIGKILL');
    for (let i = 0; i < 50 && groupAlive(child.pid); i++) await new Promise(r => setTimeout(r, 100));
    if (groupAlive(child.pid)) {
        lease.retain('perf harness process group did not exit');
        console.error(`[perf-lock] RETAINED lease ${lease.leaseId}: process group ${child.pid} did not exit`);
        process.exit(code || 1);
    }
}

const record = parseLaunchRecord(existsSync(pidsFile) ? readFileSync(pidsFile, 'utf8') : '');
let decision;
try {
    // The same bounded budget as desktop-lock.mjs's process list: a full untruncated list can pass node's 1 MiB default.
    const ps = args => execFileSync('/bin/ps', args, { encoding: 'utf8', timeout: 5000, maxBuffer: 32 * 1024 * 1024,
        env: { ...process.env, LC_ALL: 'C' }, stdio: ['ignore', 'pipe', 'ignore'] });
    const processes = ps(['-axww', '-o', 'pid=,command=']).split('\n').map(line => /^\s*(\d+)\s+(.*)$/.exec(line))
        .filter(Boolean).map(m => ({ pid: Number(m[1]), command: m[2].trim() }));
    if (processes.length === 0) throw new Error('ps listed no processes');
    const programs = new Map(ps(['-axww', '-o', 'pid=,comm=']).split('\n').map(line => /^\s*(\d+)\s+(.*)$/.exec(line))
        .filter(Boolean).map(m => [Number(m[1]), m[2].trim()]));
    for (const entry of processes) entry.program = programs.get(entry.pid) ?? '';
    const startOf = pid => { try { return parseLstart(ps(['-o', 'lstart=', '-p', String(pid)])); } catch { return undefined; } };
    decision = releaseDecision({ record, acknowledged: existsSync(ackFile), alive, startOf, processes,
        markedSurvivors: findMarkedProcesses(lease.record.markers) });
} catch (error) {
    decision = { release: false, reason: `the survivor check failed: ${error.message}` };
}
if (!decision.release) {
    lease.retain(`perf harness: ${decision.reason}`);
    console.error(`[perf-lock] RETAINED lease ${lease.leaseId}: ${decision.reason}`);
    process.exit(code || 1);
}
lease.attestCleanup(`perf harness: ${decision.reason}`);
lease.release();
console.error(`[perf-lock] released desktop lease ${lease.leaseId} (${decision.reason})`);
process.exit(code);
