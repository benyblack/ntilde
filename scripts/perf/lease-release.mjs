// When the perf lease wrapper in this directory may release its lease after the perf harness exits. Pure, so it can
// be tested without processes (lease-release.test.mjs).
//
// The harness writes its launched-pids file as lines of two kinds: `launch <exe>` before every launch, and `<pid>`
// once the launched process is known. It writes the cleanup acknowledgement file only after it has checked that every
// recorded pid exited and no executable it set out to launch is running.

/** `{ pids, exes }` from the launched-pids file's text. */
export function parseLaunchRecord(text) {
    const pids = [], exes = [];
    for (const line of (text ?? '').split('\n')) {
        if (line.startsWith('launch ')) exes.push(line.slice('launch '.length));
        else if (/^\d+$/.test(line.trim()) && Number(line) > 1) pids.push(Number(line));
    }
    return { pids, exes: [...new Set(exes)] };
}

/** Whether a command line runs `exe` itself, not one that merely names the path as an argument. */
export const runsExecutable = (command, exe) => command === exe || command.startsWith(exe + ' ');

/**
 * Whether the lease may be released.
 * - Any recorded pid still alive, or any process carrying the lease's markers: retain.
 * - The harness acknowledged its cleanup: release.
 * - No acknowledgement (an interrupted or failed run, possibly between a spawn and its pid being recorded): release
 *   only when the independent check finds none of the executables it set out to launch running; otherwise retain.
 */
export function releaseDecision({ record, acknowledged, alive, commands, markedSurvivors }) {
    const live = record.pids.filter(alive);
    if (live.length) return { release: false, reason: `launched pids still alive: ${live.join(',')}` };
    if (markedSurvivors.length) return { release: false, reason: `processes carrying the lease marker survive: ${markedSurvivors.join(',')}` };
    if (acknowledged) return { release: true, reason: `harness acknowledged cleanup; ${record.pids.length} launched pids exited` };
    const running = record.exes.filter(exe => commands.some(command => runsExecutable(command, exe)));
    if (running.length) return { release: false, reason: `no cleanup acknowledgement, and a launched executable is running: ${running.join(', ')}` };
    return { release: true, reason: `no cleanup acknowledgement; independent check: ${record.pids.length} launched pids exited and none of `
        + `${record.exes.length} launched executables is running` };
}
