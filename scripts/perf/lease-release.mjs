// When the perf lease wrapper in this directory may release its lease after the perf harness exits, and how it cancels
// the harness. Free of real processes, so it can be tested without them (lease-release.test.mjs).
//
// The harness writes its launched-pids file as lines of three kinds (run_leaders.py's parse_launch_record reads the
// same file):
//   `launch <exe>`                    before every launch;
//   `<pid> [<start epoch>]`           once a launched process (app or helper) is known, with its start time when read;
//   `helpers <pattern> <pids|->`      before an iTerm2 launch: the iTermServer pids that already ran (the user's).
// It writes the cleanup acknowledgement file only after its own check found nothing of the run still running.

/** `{ pids: [{ pid, start }], exes, helpers: [{ pattern, baseline }] }` from the launched-pids file's text. */
export function parseLaunchRecord(text) {
    const pids = [], exes = [], helpers = [];
    for (const line of (text ?? '').split('\n')) {
        const parts = line.trim().split(/\s+/);
        if (line.startsWith('launch ')) exes.push(line.slice('launch '.length));
        else if (line.startsWith('helpers ') && parts.length === 3)
            helpers.push({ pattern: parts[1], baseline: parts[2] === '-' ? [] : parts[2].split(',').map(Number) });
        else if (/^\d+$/.test(parts[0]) && Number(parts[0]) > 1 && parts.length <= 2)
            pids.push({ pid: Number(parts[0]), start: parts.length === 2 ? Number(parts[1]) : undefined });
    }
    return { pids, exes: [...new Set(exes)], helpers };
}

/** Whether a command line runs `exe` itself, not one that merely names the path as an argument. */
export const runsExecutable = (command, exe) => command === exe || command.startsWith(exe + ' ');

/** Seconds since the epoch from `ps -o lstart=` output under LC_ALL=C ("Thu Dec  3 15:44:38 2026", local time). */
export function parseLstart(text) {
    const m = /^\w{3}\s+(\w{3})\s+(\d+)\s+(\d\d):(\d\d):(\d\d)\s+(\d{4})$/.exec((text ?? '').trim());
    if (!m) return undefined;
    const month = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'].indexOf(m[1]);
    if (month < 0) return undefined;
    return new Date(Number(m[6]), month, Number(m[2]), Number(m[3]), Number(m[4]), Number(m[5])).getTime() / 1000;
}

/**
 * A recorded pid still names the recorded process: alive and, when a start time was recorded, started then. A live pid
 * whose start time cannot be read is assumed to be the recorded process: only a readable, different start time shows
 * the pid was reused, and keeping the lease is the safe error.
 */
const stillRunning = ({ pid, start }, alive, startOf) => {
    if (!alive(pid)) return false;
    if (start === undefined) return true;
    const actual = startOf(pid);
    if (actual === undefined) return alive(pid); // unreadable: still running unless it exited meanwhile
    return Math.abs(actual - start) < 2.5;
};

/**
 * Whether the lease may be released. `processes` is `[{ pid, command, program }]` for every process (program: the
 * executable path from `ps -o comm=`); `startOf(pid)` its start
 * time in epoch seconds (undefined when gone).
 * - A recorded process still running (a reused pid does not count), or one carrying the lease's markers: retain.
 * - The harness acknowledged its cleanup: release.
 * - No acknowledgement (an interrupted or failed run, possibly between a spawn and its pid being recorded): release
 *   only when the independent check finds none of the executables it set out to launch running and no helper newer
 *   than its pre-launch baseline; otherwise retain.
 */
export function releaseDecision({ record, acknowledged, alive, startOf, processes, markedSurvivors }) {
    const live = record.pids.filter(entry => stillRunning(entry, alive, startOf)).map(entry => entry.pid);
    if (live.length) return { release: false, reason: `launched pids still alive: ${live.join(',')}` };
    if (markedSurvivors.length) return { release: false, reason: `processes carrying the lease marker survive: ${markedSurvivors.join(',')}` };
    if (acknowledged) return { release: true, reason: `harness acknowledged cleanup; ${record.pids.length} launched pids exited` };
    const running = record.exes.filter(exe => processes.some(({ command }) => runsExecutable(command, exe)));
    if (running.length) return { release: false, reason: `no cleanup acknowledgement, and a launched executable is running: ${running.join(', ')}` };
    // Helpers by executable name (ps comm), never by a command line that merely mentions the pattern.
    const helpers = processes.filter(({ pid, program }) => record.helpers.some(({ pattern, baseline }) =>
        (program ?? '').split('/').pop().startsWith(pattern) && !baseline.includes(pid)));
    if (helpers.length) return { release: false, reason: `no cleanup acknowledgement, and a helper newer than the baseline runs: ${helpers.map(h => h.pid).join(',')}` };
    return { release: true, reason: `no cleanup acknowledgement; independent check: ${record.pids.length} launched pids exited and none of `
        + `${record.exes.length} launched executables or new helpers is running` };
}

/**
 * The wrapper's cancellation of the wrapped process group. The first signal goes to the group once (the supervisor does
 * not forward it again, so the harness receives it once and unwinds through its cleanup) and starts the deadline at
 * once: a group still alive `graceMs` later, or a second signal, gets SIGKILL. Waiting for the group to exit therefore
 * cannot hold the lease forever when a collector ignores SIGTERM or stalls in its shutdown. Returns what it did.
 */
export function createCanceller({ signalGroup, groupAlive, graceMs, setTimer = setTimeout }) {
    let cancelling = false;
    return signal => {
        if (cancelling) {
            signalGroup('SIGKILL');
            return 'killed';
        }
        cancelling = true;
        signalGroup(signal);
        setTimer(() => { if (groupAlive()) signalGroup('SIGKILL'); }, graceMs)?.unref?.();
        return 'signalled';
    };
}
