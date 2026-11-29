// Disposable local panes, using the Core harness's private launch and PTY handshake pattern.
import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdirSync, existsSync, openSync, closeSync, readFileSync, writeFileSync, unlinkSync } from 'node:fs';
import { homedir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { acquireDesktopLease, desktopLockWaitMs } from '../desktop-lock.mjs';
import { pollCommonCore } from '../common-core-poll.mjs';
import { publishCommonCoreJson } from '../common-core-handshake.mjs';
import { spawnCommonCoreApplication } from '../common-core-process.mjs';
import {
    bytes, query, homeClear, deccolm, osc720, decSeed, resetSeed, output, scrollSeed, rightEdge, parseReply,
} from './protocol.mjs';
import { inspectImage } from './pixels.mjs';
import { clampPlan, clampSubject, peerClampPlan, peerClampSubjects } from './clamp-plan.mjs';
import { clampAndPaint, columnStages, columnSwitchSubject, fence, modeQuery, stageQueries } from './column-switch-plan.mjs';
import { writeITermDynamicProfile } from './iterm-profile.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '../../..');
const [subject, outputArg, native, ntilde, ntildeVersion] = process.argv.slice(2);
const peer = Object.hasOwn(peerClampSubjects, subject) ? peerClampSubjects[subject] : undefined;
const isColumnSwitch = subject === columnSwitchSubject;
const isClampRun = subject === clampSubject || peer !== undefined || isColumnSwitch;
const profile = peer ?? subject;
const app = { [clampSubject]: 'ghostty', [columnSwitchSubject]: 'ntilde', 'iterm2-resize-allowed': 'iterm2' }[profile] ?? profile;
const allowITermResize = profile === 'iterm2-resize-allowed';
const bundles = { iterm2: '/Applications/iTerm.app', ghostty: '/Applications/Ghostty.app' };
if (!['ntilde', 'iterm2', 'ghostty'].includes(app) || !outputArg || !native ||
    (app === 'ntilde' && (!ntilde?.startsWith('/') || !ntildeVersion))) {
    throw new Error('Usage: node collect.mjs <ntilde|iterm2|iterm2-resize-allowed|ghostty|<app>-deccolm-clamp|ntilde-deccolm-switching> <new-output-base> <native-helper> [<Ntilde> <version>]');
}

const run = (command, args, options = {}) => execFileSync(command, args, {
    encoding: 'utf8', timeout: 10000, stdio: ['ignore', 'pipe', 'pipe'], ...options,
}).trim();
const json = (command, args) => JSON.parse(run(command, args));
const pause = (ms) => new Promise((ok) => setTimeout(ok, ms));
const apple = (script) => run('/usr/bin/osascript', ['-e', script], { timeout: 20000 });
const hash = (path) => createHash('sha256').update(readFileSync(path)).digest('hex');
const read = (path) => JSON.parse(readFileSync(path, 'utf8'));
const processCommand = (pid) => {
    try {
        return run('/bin/ps', ['-ww', '-p', String(pid), '-o', 'command=']);
    } catch (error) {
        if (error.status === 1) return '';
        throw error;
    }
};

const lease = await acquireDesktopLease({
    entrypoint: 'legacy-comparison', worktree: root, waitMs: desktopLockWaitMs(),
    markerKinds: app === 'ntilde' ? ['owner', 'worker'] : ['worker'],
});
const runId = lease.leaseId;
const directory = resolve(outputArg, runId);
try {
    mkdirSync(directory, { recursive: true, mode: 0o700 });
} catch (error) {
    lease.release();
    throw error;
}
const write = (name, value) => publishCommonCoreJson(directory, name, value);
const result = { runId, app, subject, steps: [], actions: [] };
if (isColumnSwitch) result.resizeChecks = [];
let attempted = false;
let launch;
let worker;
let pid;
let id;
let session;
let sequence = 0;
let profilePath;

function iTermWindow(action = '') {
    return apple(`tell application "iTerm"
set w to item 1 of (every window whose id is ${id})
set t to current tab of w
set s to current session of t
if (count of tabs of w) is not 1 or (count of sessions of t) is not 1 then error "Pane is no longer alone"
${session ? `if ((id of s as text) & "|" & (tty of s as text)) is not ${JSON.stringify(session)} then error "Pane identity changed"` : ''}
${action}
return (id of s as text) & "|" & (tty of s as text)
end tell`);
}

function iTermSettings() {
    const prefs = join(homedir(), 'Library/Preferences/com.googlecode.iterm2.plist');
    return json('/usr/bin/python3', ['-c', `
import json, plistlib, sys
with open(sys.argv[1], "rb") as handle:
    data = plistlib.load(handle)
profile = next(p for p in data["New Bookmarks"] if p["Guid"] == data["Default Bookmark Guid"])
keys = ("Disable Window Resizing", "Disable Unfocused Window Resizing", "Normal Font", "Non Ascii Font", "Use Non-ASCII Font",
        "Horizontal Spacing", "Vertical Spacing", "Columns", "Rows", "Scrollback Lines",
        "Unlimited Scrollback", "Transparency", "Blinking Cursor", "Terminal Type")
print(json.dumps({key: profile.get(key) for key in keys}))
`, prefs]);
}

async function prepareITermProfile() {
    const defaults = iTermSettings();
    result.settings = { profile: 'current default profile', fields: defaults };
    if (!allowITermResize) return 'default profile';
    const parent = run('/usr/bin/defaults', ['read', 'com.googlecode.iterm2', 'Default Bookmark Guid']);
    const profile = {
        Name: `Legacy QA ${runId}`,
        Guid: randomUUID(),
        'Dynamic Profile Parent GUID': parent,
        'Disable Window Resizing': false,
    };
    const profiles = join(homedir(), 'Library/Application Support/iTerm2/DynamicProfiles');
    profilePath = writeITermDynamicProfile(profiles, runId, profile);
    result.settings = {
        profile: 'disposable dynamic profile inheriting the current default',
        fields: { ...defaults, 'Disable Window Resizing': false },
        overrides: { 'Disable Window Resizing': false },
    };
    // iTerm2 reloads DynamicProfiles asynchronously. The launch and session also
    // verify the explicitly requested profile name before the first PTY write.
    await pause(2000);
    return `profile ${JSON.stringify(profile.Name)}`;
}

function activate(pid) {
    const code = `ObjC.import('AppKit'); const app = $.NSRunningApplication.runningApplicationWithProcessIdentifier(${pid}); app.activateWithOptions(2);`;
    run('/usr/bin/osascript', ['-l', 'JavaScript', '-e', code]);
}

async function waitForReady() {
    const path = join(directory, 'ready.json');
    await pollCommonCore(() => {
        if (launch?.error) throw launch.error;
        if (launch?.proc.exitCode != null) throw new Error('Application exited before its worker started.');
        return existsSync(path);
    }, { timeoutMs: 30000, message: 'No worker appeared in the disposable window.' });
    worker = read(path);
    if (worker.runId !== runId || !/^\/dev\/tty[a-zA-Z0-9._-]+$/.test(worker.tty) ||
        !Number.isSafeInteger(worker.pid) || worker.pid < 1) throw new Error('Invalid worker identity.');
}

function workerStillBound() {
    const command = processCommand(worker.pid);
    if (!command.includes(`--ntilde-terminfo-worker=${runId}`))
        throw new Error('The measured PTY worker changed.');
    const tty = run('/bin/ps', ['-p', String(worker.pid), '-o', 'tty=']);
    const ttySuffix = worker.tty.slice('/dev/tty'.length);
    if (tty !== ttySuffix && `/dev/${tty}` !== worker.tty)
        throw new Error(`The worker is on a different PTY: ${tty}`);
    if (app !== 'iterm2') {
        let ancestor = worker.pid;
        for (let depth = 0; depth < 8 && ancestor > 1; depth++) {
            if (ancestor === pid) return;
            ancestor = Number(run('/bin/ps', ['-p', String(ancestor), '-o', 'ppid=']));
        }
        throw new Error('The worker is not a descendant of the disposable application.');
    }
}

function nativeWindows() {
    return json(native, ['windows', String(pid)]);
}

function ownedWindow() {
    lease.assertHeld();
    workerStillBound();
    if (app === 'iterm2') iTermWindow();
    const windows = nativeWindows();
    const window = windows.find((candidate) => candidate.id === id);
    if ((app !== 'iterm2' && windows.length !== 1) || !window)
        throw new Error('The same owned native window is no longer on-screen.');
    return window;
}

function custody() {
    const window = ownedWindow();
    if (!window.active) throw new Error('The same owned native window is no longer active.');
    return window;
}

async function focusClampPane() {
    lease.assertHeld();
    workerStillBound();
    run(native, ['focus', String(pid), String(id)]);
    await pollCommonCore(() => {
        const windows = nativeWindows();
        return windows.length === 1 && windows[0].id === id && windows[0].active;
    }, { timeoutMs: 8000, message: 'The disposable native window did not become active.' });
}

async function exchange(payload = '', withQuery = true, queries = query) {
    const index = sequence++;
    const path = join(directory, `reply-${index}.json`);
    const written = payload + (withQuery ? queries : '');
    write(`command-${index}.json`, { written, query: withQuery });
    await pollCommonCore(() => existsSync(path), { timeoutMs: 5000, message: `Missing PTY reply ${index}.` });
    const reply = read(path);
    if (reply.sequence !== index || reply.runId !== runId ||
        reply.pid !== worker.pid || reply.tty !== worker.tty ||
        reply.written !== written) throw new Error('The PTY reply belongs to another exchange.');
    return reply;
}

async function frame(name, payload = '', delay = 650, queries = query, fenceWrite = false) {
    const before = custody();
    const writeReply = payload ? await exchange(payload, fenceWrite, fence) : null;
    await pause(delay);
    const readWindow = isColumnSwitch ? ownedWindow : custody;
    const snapshot = ({ active, ...bounds }) => isColumnSwitch ? bounds : { active, ...bounds };
    const captureStart = readWindow();
    const image = `${name}.png`;
    const path = join(directory, image);
    run('/usr/sbin/screencapture', ['-x', '-o', '-l', String(id), path]);
    const captureEnd = readWindow();
    if (JSON.stringify(snapshot(captureStart)) !== JSON.stringify(snapshot(captureEnd)))
        throw new Error('The native window moved during capture.');
    const observation = await exchange('', true, queries);
    const after = readWindow();
    if (JSON.stringify(snapshot(captureEnd)) !== JSON.stringify(snapshot(after)))
        throw new Error('The native window moved between capture and readback.');
    const step = {
        name, write: writeReply, observation, before, captureStart, captureEnd, after,
        image, sha256: hash(path), pixels: inspectImage(readFileSync(path)),
    };
    result.steps.push(step);
    write(`frame-${name}.json`, step);
    console.log(app, name, observation.pty, parseReply(observation.reply).grid,
        step.pixels.lines.slice(0, 2).map(line => line.number));
    return step;
}

async function resizeColumns(target, remaining = 5) {
    const observeWindow = isClampRun ? ownedWindow : custody;
    const window = observeWindow();
    const current = await exchange();
    const vt = parseReply(current.reply);
    if (isColumnSwitch) result.resizeChecks.push({ target, before: window, observation: current });
    if (current.pty[1] === target && vt.grid?.[1] === target) return;
    if (remaining === 0) throw new Error(`Could not obtain exactly ${target} columns with the trusted resize.`);
    if (!vt.cell || !vt.grid) throw new Error('The terminal supplied no cell pitch or grid for native resize.');
    const action = { kind: 'resize', target, start: current, before: window };
    if (app === 'iterm2') {
        iTermWindow(`set columns of s to ${target}`);
    } else {
        const pitch = vt.cell[1] / result.displayScale;
        action.request = [Math.round(window.width + (target - vt.grid[1]) * pitch), window.height];
        if (isClampRun) await focusClampPane();
        run(native, ['resize', String(pid), String(id), ...action.request.map(String)]);
    }
    await pause(900);
    action.after = observeWindow();
    result.actions.push(action);
    // Use the settled result of the previous action when computing any correction.
    await resizeColumns(target, remaining - 1);
}

function wheel(delta) {
    const before = custody();
    run(native, ['wheel', String(pid), String(id), String(delta)]);
    result.actions.push({ kind: 'wheel', delta, before, after: custody(), beforeSequence: sequence });
}

async function measureColumns(trial) {
    await resizeColumns(80);
    await frame(`${trial}-seed`, decSeed);
    if (trial === 'allow') await frame('allow-mode', deccolm.allow);
    const set = await frame(`${trial}-set`, deccolm.set, 1100);
    await frame(`${trial}-set-output`, output);
    await measureColumnReset(trial);
    if (set.observation.pty[1] === 80) {
        // The sequential reset started at 80. Give the reset its own 132-column baseline.
        await resizeColumns(132);
        await measureColumnReset(trial + '-wide');
    }
}

async function measureColumnReset(prefix) {
    await frame(`${prefix}-reset-seed`, resetSeed);
    await frame(`${prefix}-reset`, deccolm.reset, 1100);
    await frame(`${prefix}-reset-output`, output);
}

async function measureScroll(form) {
    await frame(`scroll-${form}-before`);
    await frame(`scroll-${form}-after`, osc720[form]);
    wheel(-200);
    await frame(`scroll-${form}-restore`);
}

async function measureClamp() {
    await exchange(bytes('\x1b]0;Ghostty DECCOLM QA\x07'));
    await resizeColumns(80);
    // Each request and its readback must finish before sending the next write.
    for (const step of clampPlan) {
        if (step.resize) await resizeColumns(step.resize);
        // This observer writes and reads the leased PTY directly. The native
        // census binds the geometry without using foreground-dependent pixels.
        const before = ownedWindow();
        const observation = await exchange(step.payload);
        const after = ownedWindow();
        result.steps.push({ name: step.name, before, after, observation });
        console.log(step.name, 'CPR', parseReply(observation.reply).cursor, 'PTY', observation.pty);
    }
}

function keyITermPane() {
    const window = custody();
    iTermWindow('if id of current window is not id of w then error "The measured window is not key"');
    return window;
}

async function focusPeerMutation() {
    const window = ownedWindow();
    if (!window.active) {
        iTermWindow('activate');
        await pollCommonCore(() => ownedWindow().active, {
            timeoutMs: 8000, message: 'The measured iTerm2 window did not become active.',
        });
    }
}

async function measurePeerClamp() {
    await exchange(bytes('\x1b]0;Legacy DECCOLM QA\x07'));
    await resizeColumns(80);
    // Each protocol write and its readback must finish before the next.
    for (const step of peerClampPlan) {
        if (step.resize) await resizeColumns(step.resize);
        // The denied profile blocks width requests regardless of focus. For
        // the permitted profile, establish the key window before DECCOLM.
        const needsFocus = allowITermResize && step.requestsWidth;
        if (needsFocus) await focusPeerMutation();
        const before = needsFocus ? keyITermPane() : ownedWindow();
        const mutation = step.modeRequest ? await exchange(step.modeRequest) : null;
        const afterMutation = mutation ? ownedWindow() : null;
        if (mutation) await pause(1100);
        const beforeClamp = ownedWindow();
        const observation = await exchange(step.payload);
        const after = ownedWindow();
        result.steps.push({ name: step.name, before, mutation, afterMutation, beforeClamp, observation, after });
        const replies = parseReply(observation.reply);
        console.log(step.name, 'CPR', replies.cursor, 'pane', replies.grid, 'PTY', observation.pty);
    }
}

async function measureColumnSwitchStage(step) {
    if (step.resize) await resizeColumns(step.resize);
    if (!ownedWindow().active) await focusClampPane();
    await frame(step.name, step.payload, 350, stageQueries, true);
    if (step.geometry) {
        if (!ownedWindow().active) await focusClampPane();
        await frame(step.name + '-geometry', clampAndPaint, 350, query, true);
    }
    if (step.name === 'baseline') {
        // Preserve the exact commands requested by the two pinned paths.
        result.pinned = {
            termless: await exchange(deccolm.set + modeQuery + deccolm.reset, true, fence),
            terminal: await exchange(modeQuery, true, fence),
        };
    }
}

async function measureColumnSwitch() {
    await focusClampPane();
    await resizeColumns(80);
    // Native resizing can leave the overlay scrollbar fading over the rightmost cells.
    await pause(1600);
    for (const step of columnStages) {
        await measureColumnSwitchStage(step); // NOSONAR: single pane; each fence must settle before the next write.
    }
}

async function measure() {
    // Observe delivery after the screenshot, so a subsequent query cannot snap the scored viewport.
    await exchange(bytes('\x1b]0;Legacy protocol QA\x07'));
    await resizeColumns(80);
    // Ghostty's command bootstrap can leave the cursor on row 2.
    if (app === 'ghostty') await exchange(homeClear);
    await frame('initial');
    await measureColumns('default');
    await measureColumns('allow');
    await frame('allow-restore', deccolm.disallow);
    await resizeColumns(80);
    await frame('clear-control-seed', decSeed);
    await frame('clear-control', homeClear);
    await frame('resize-before', rightEdge(80));
    await resizeColumns(132);
    await frame('resize-wide', rightEdge(132));
    await resizeColumns(80);
    await frame('resize-restore', homeClear);

    await frame('scroll-seed', scrollSeed);
    await measureScroll('bare');
    await measureScroll('count');
    wheel(12);
    await frame('scroll-wheel-up', '', 1200);
    wheel(-200);
    await frame('scroll-wheel-restore', '', 1200);
    await frame('final', bytes('\x1b[3J' + '\x1b[2J' + '\x1b[H'));
}

function closeITerm() {
    if (!id || !worker) throw new Error('No launch and worker proof for iTerm cleanup.');
    const current = iTermWindow();
    if (!current.endsWith('|' + worker.tty)) throw new Error('Cannot close a foreign iTerm session.');
    const count = apple(`tell application "iTerm"
close (item 1 of (every window whose id is ${id}))
return count of (every window whose id is ${id})
end tell`);
    if (count !== '0') throw new Error('The iTerm window survived cleanup.');
}

async function closeProcess() {
    if (launch?.error && !launch.spawned) return;
    if (!launch?.spawned) throw new Error('No process receipt for the attempted app launch.');
    if (launch.proc.exitCode == null && launch.proc.signalCode == null) {
        if (!processCommand(pid).includes(runId)) throw new Error('The disposable process marker changed.');
        launch.proc.kill('SIGTERM');
    }
    await pollCommonCore(() => !processCommand(pid), { timeoutMs: 5000, message: 'The app process survived cleanup.' });
}

async function closeOwnedPane() {
    if (!attempted) return;
    if (app === 'iterm2') closeITerm();
    else await closeProcess();
    if (worker) await pollCommonCore(() => !processCommand(worker.pid).includes(runId), {
        timeoutMs: 15000, message: 'The disposable worker survived cleanup.',
    });
    await lease.verifyCleanup();
}

function removeITermProfile() {
    if (!profilePath) return;
    unlinkSync(profilePath);
    if (existsSync(profilePath)) throw new Error('The temporary iTerm profile file survived cleanup.');
    result.profileRemoved = true;
}

async function finalizeCleanup() {
    const failures = [];
    try {
        await closeOwnedPane();
    } catch (error) {
        failures.push(String(error));
    }
    try {
        removeITermProfile();
    } catch (error) {
        failures.push(String(error));
    }
    if (failures.length) throw new Error(failures.join('; '));
    lease.release();
}

try {
    const preflight = json(native, ['preflight']);
    result.preflight = preflight;
    if (!preflight.screenCapture || !preflight.accessibility) throw new Error('Desktop capture or accessibility permission is missing.');
    result.displayScale = Number(run('/usr/bin/osascript', ['-l', 'JavaScript', '-e',
        'ObjC.import("AppKit"); $.NSScreen.mainScreen.backingScaleFactor']));
    result.os = run('/usr/bin/sw_vers', []);
    const bundle = bundles[app];
    const plist = bundle && json('/usr/bin/plutil', ['-convert', 'json', '-o', '-', join(bundle, 'Contents/Info.plist')]);
    const executable = bundle
        ? join(bundle, 'Contents/MacOS', plist.CFBundleExecutable)
        : ntilde;
    result.identity = {
        version: plist?.CFBundleShortVersionString ?? ntildeVersion,
        build: plist?.CFBundleVersion ?? ntildeVersion,
        executable: bundle ? executable : 'private Debug/net10.0/Ntilde',
        executableSha256: hash(executable),
    };
    if (app === 'ntilde') result.identity.assemblySha256 = hash(join(dirname(executable), 'Ntilde.dll'));
    result.sources = Object.fromEntries([
        'collect.mjs', 'clamp-plan.mjs', 'protocol.mjs', 'pixels.mjs', 'iterm-profile.mjs', 'worker.py', 'native.swift', 'native-helper',
        '../pixels-png.mjs', '../desktop-lock.mjs', '../common-core-handshake.mjs',
        '../common-core-poll.mjs', '../common-core-process.mjs',
    ].map(file => [file, hash(file === 'native-helper' ? native : join(here, file))]));
    if (isColumnSwitch) {
        result.sources['column-switch-plan.mjs'] = hash(join(here, 'column-switch-plan.mjs'));
        result.identity.executable = 'private Release/net10.0/Ntilde';
        result.identity.nativePtySha256 = hash(join(dirname(executable), 'librusty_pty.dylib'));
        result.identity.vtSha256 = hash(join(dirname(executable), 'Ntilde.VT.dll'));
        result.identity.ptySha256 = hash(join(dirname(executable), 'Ntilde.Pty.dll'));
    }
    if (isColumnSwitch) result.measuredAt = new Date().toISOString();
    result.checkout = run('/usr/bin/git', ['rev-parse', 'HEAD'], { cwd: root });
    const script = join(directory, 'worker.sh');
    const marker = '--ntilde-terminfo-worker=' + runId;
    const quote = (value) => "'" + value.replaceAll("'", String.raw`'\''`) + "'";
    writeFileSync(script, '#!/bin/bash -p\nunset TMUX STY SSH_CONNECTION SSH_TTY\n' +
        `exec /usr/bin/python3 ${quote(join(here, 'worker.py'))} ${quote(directory)} ${marker}\n`, { mode: 0o700 });
    if (app === 'iterm2') {
        const profileSelector = await prepareITermProfile();
        lease.noteLaunchAttempt();
        attempted = true;
        id = Number(apple(`tell application "iTerm"
set prior to id of every window
set w to create window with ${profileSelector} command ${JSON.stringify(script)}
if prior contains id of w then error "Reused existing window"
activate
return id of w
end tell`));
        if (!Number.isSafeInteger(id) || id < 1) throw new Error('No newly owned iTerm window ID.');
        await waitForReady();
        session = iTermWindow(allowITermResize
            ? `if (profile name of s) is not ${JSON.stringify('Legacy QA ' + runId)} then error "Dynamic profile was not selected"`
            : '');
        if (!session.endsWith('|' + worker.tty)) throw new Error('The current iTerm session has a different PTY.');
        pid = Number(run('/usr/bin/pgrep', ['-x', 'iTerm2']));
    } else {
        let args;
        const env = { ...process.env };
        if (app === 'ghostty') {
            const config = join(directory, `ghostty-${runId}`);
            if (!/^[-./_a-zA-Z0-9]+$/.test(script)) throw new Error('Unsafe Ghostty command file path.');
            const settings = [
                'confirm-close-surface = false', 'quit-after-last-window-closed = true',
                'window-save-state = never', 'window-width = 80', 'window-height = 24',
            ];
            writeFileSync(config, `command = ${script}\n` + settings.join('\n') + '\n', { mode: 0o600 });
            args = ['--config-default-files=false', `--config-file=${config}`];
            result.settings = { defaultConfigFiles: false, config: settings };
        } else {
            const data = join(directory, 'appdata');
            mkdirSync(data, { mode: 0o700 });
            const profileId = randomUUID();
            const settings = {
                SessionPersistence: 'Off', ShellExitPolicy: 'Always', PaneClosePolicy: 'Always',
                AutomaticUpdateChecks: false, QuakeModeEnabled: false, CommandAssistEnabled: false,
                CommandAssistShellIntegrationEnabled: false, CommandAssistPowerShellIntegrationEnabled: false,
            };
            result.settings = { privateAppData: true, overrides: settings, profile: 'direct-local worker' };
            const inputSettings = {
                ...settings, DefaultProfileId: profileId,
                Profiles: [{ Id: profileId, Name: 'Legacy QA', Command: script, Arguments: '', Type: 0 }],
            };
            writeFileSync(join(data, 'settings.json'), JSON.stringify(inputSettings), { mode: 0o600 });
            if (isColumnSwitch) write('input-settings.json', inputSettings);
            env.NTILDE_APPDATA_ROOT = data;
            args = [`--ntilde-terminfo-owner=${runId}`];
        }
        const log = openSync(join(directory, 'app.log'), 'wx', 0o600);
        try {
            lease.noteLaunchAttempt();
            attempted = true;
            launch = spawnCommonCoreApplication(executable, args, {
                cwd: dirname(executable), env, stdio: ['ignore', log, log],
            });
        } finally {
            closeSync(log);
        }
        pid = launch.proc.pid;
        await waitForReady();
        activate(pid);
        await pollCommonCore(() => {
            const windows = nativeWindows();
            if (windows.length === 1 && (isClampRun || windows[0].active)) id = windows[0].id;
            return id !== undefined;
        }, { timeoutMs: 8000, message: 'No single active native window for the disposable process.' });
    }
    result.owner = { pid, id, session: session?.split('|')[0], worker };
    console.log(app, 'owned run', directory);
    if (isColumnSwitch) {
        await measureColumnSwitch();
        const buildLog = readFileSync(join(directory, 'appdata/logs/debug.log'), 'utf8');
        const build = buildLog.split('\n').find(line => line.includes(' Build: sha='));
        const appRevision = ntildeVersion.split('+').at(-1);
        const stamp = /Build: sha=([a-f0-9]{7,40}) built=/.exec(build ?? '')?.[1];
        if (!/^[a-f0-9]{40}$/.test(appRevision) || !stamp || !appRevision.startsWith(stamp))
            throw new Error('The App build stamp does not match the supplied App revision.');
        result.identity.appRevision = appRevision;
        write('app-build.json', { build });
    } else if (peer) {
        await measurePeerClamp();
    } else if (isClampRun) {
        await measureClamp();
    } else {
        custody();
        await measure();
    }
    for (const [file, digest] of Object.entries(result.sources)) {
        const source = readFileSync(file === 'native-helper' ? native : join(here, file));
        if (createHash('sha256').update(source).digest('hex') !== digest)
            throw new Error('Measured harness changed during the run: ' + file);
        if (isColumnSwitch) writeFileSync(join(directory, 'source-' + basename(file)), source, { mode: 0o600 });
    }
} catch (error) {
    result.error = String(error);
    process.exitCode = 1;
    console.error(error);
} finally {
    try {
        await finalizeCleanup();
        result.cleanup = { leaseReleased: true, launchAttempted: attempted, passed: true };
    } catch (error) {
        result.cleanup = { leaseReleased: false, launchAttempted: attempted, passed: false, error: String(error) };
        console.error(error);
        process.exitCode = 1;
        try {
            lease.retain(String(error));
        } catch (leaseError) {
            result.cleanup.leaseError = String(leaseError);
            console.error(leaseError);
        }
    }
    write('run.json', result);
    console.log(directory);
}
