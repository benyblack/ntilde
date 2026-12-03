#!/usr/bin/env python3
"""Measure Ntilde, Ghostty and iTerm2 on this Mac: throughput, key-to-screen latency, cold start, memory, frame pacing.

Run it under the shared desktop lease, never on its own:

    node scripts/perf/with-desktop-lock.mjs -- python3 -I scripts/perf/run_leaders.py --out <dir> [--sessions 3]

Each app is launched by exec'ing its own binary with its default configuration (Ghostty: --config-default-files=false;
Ntilde: a private NTILDE_APPDATA_ROOT; iTerm2: its default profile), font size 12 for Ghostty and Ntilde to match
iTerm2's default profile, and a private ZDOTDIR whose .zshrc hands the session to term_job.py. Every window is moved to
the built-in 120 Hz display and sized to an exact 120x40 pty grid before anything is timed. Raw results go to --out.
"""
import argparse
import glob
import hashlib
import json
import os
import plistlib
import random
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
COLS, ROWS = 120, 40
FONT_SIZE = 12
# Top-left (CG global points) of the window on the built-in 120 Hz Retina display in this machine's layout.
PLACE = (2600, 830)

JOB_ZSH = r'''zmodload zsh/datetime
if [[ -n "$PERF_COLDSTART" ]]; then
  for i in {1..14}; do printf '\e[48;2;255;0;255m%120s\e[0m\r\n' ''; done
  print -r -- "$EPOCHREALTIME" > "$PERF_CTRL/shell-ready-$$"
  TMOUT=1; TRAPALRM() { [[ -f "$PERF_CTRL/quit" ]] && exit }
  return 0
fi
if mkdir "$PERF_CTRL/main.claimed" 2>/dev/null; then
  /usr/bin/python3 -I "$PERF_SCRIPTS/term_job.py" "$PERF_CTRL"
  exit
fi
print -r -- "$(tty)" > "$PERF_CTRL/tab-$$"
TMOUT=1; TRAPALRM() { [[ -f "$PERF_CTRL/quit" ]] && exit }
'''

ZSHRC = '''PROMPT='%% '
RPROMPT=''
printf '\\e[2 q'
[[ -n "$PERF_JOB" && -f "$PERF_JOB" ]] && source "$PERF_JOB"
'''


def process_table(column="command"):
    """(pid, full command line) for every process, or (pid, executable path) with column="comm"; -ww so nothing is cut
    at the terminal width."""
    rows = []
    r = subprocess.run(["ps", "-axww", "-o", f"pid=,{column}="], capture_output=True, text=True)
    if r.returncode != 0 or not r.stdout.strip():  # a failed scan is never evidence that nothing runs
        raise RuntimeError(f"ps failed ({r.returncode}): {r.stderr.strip()}")
    for line in r.stdout.splitlines():
        pid_text, _, command = line.strip().partition(" ")
        if pid_text.isdigit():
            rows.append((int(pid_text), command.strip()))
    return rows


# The exact app name, then the two-digit session index (and the phase suffix): "ntilde" never matches "ntilde-aot-01".
PHASE_DIRS = {"coldstart": "coldstart/{app}-[0-9][0-9]", "sessions": "sessions/{app}-[0-9][0-9]",
              "metrics": "sessions/{app}-[0-9][0-9]-metrics", "latency": "latency/{app}-[0-9][0-9]",
              "memory": "memory/{app}-[0-9][0-9]"}


def already_collected(out, apps, phases):
    """Session directories this run would create that already exist (an earlier or interrupted run's). Resuming into
    them would fail or append errors for completed sessions, so the run is refused before the checkpoint changes."""
    found = []
    for phase in phases:
        for app in apps:
            pattern = PHASE_DIRS.get(phase)
            if pattern:
                found += [os.path.relpath(p, out) for p in glob.glob(os.path.join(out, pattern.format(app=app)))]
    return sorted(found)


def require_private_dir(path):
    """The output directory holds the shells' control files: create it owner-only, or accept an existing one only when
    this user owns it and no one else can enter it (mode 0700). Callers also set umask 077, so every control directory
    created inside it is owner-only too, whatever the user's umask."""
    if not os.path.exists(path):
        os.makedirs(path, mode=0o700)
    st = os.lstat(path)
    if not os.path.isdir(path) or os.path.islink(path) or st.st_uid != os.getuid() or st.st_mode & 0o077:
        sys.exit(f"--out {path} must be a directory owned by this user and accessible to no one else (chmod 700)")


def ancestors(pid, limit=64):
    """`pid` and its parent chain up to launchd, from `ps`."""
    chain = []
    while pid > 1 and len(chain) < limit:
        chain.append(pid)
        text = subprocess.run(["ps", "-o", "ppid=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
        if not text.isdigit():
            break
        pid = int(text)
    return chain


def same_process(pid, start, alive, start_of=None):
    """Alive and, when the record has a start time, still the process that started then (not a reused pid). A live pid
    whose start time cannot be read counts as the recorded process: only a readable, different start time shows reuse,
    and keeping the lease is the safe error."""
    if not alive(pid):
        return False
    if start is None:
        return True
    actual = (start_of or process_start_epoch)(pid)
    if actual is None:
        return alive(pid)  # unreadable: still running unless it exited meanwhile
    return abs(actual - start) < 2.5


def is_helper(program, pattern):
    """Whether an executable path is a helper of the given name prefix (iTermServer-<version>)."""
    return os.path.basename(program).startswith(pattern)


def runs_executable(command, exe):
    """Whether a command line runs `exe` itself (not one that merely names the path as an argument)."""
    return command == exe or command.startswith(exe + " ")


def process_start_epoch(pid):
    """Start time of `pid` in seconds since the epoch (`ps` reports whole seconds), or None if it is gone."""
    text = subprocess.run(["ps", "-o", "lstart=", "-p", str(pid)], capture_output=True, text=True,
                          env={**os.environ, "LC_ALL": "C"}).stdout.strip()
    if not text:
        return None
    return time.mktime(time.strptime(" ".join(text.split()), "%a %b %d %H:%M:%S %Y"))


ITERM_HELPER_PATTERN = "iTermServer-"
TARGETED_COMMANDS = ("fit", "key", "latency", "frames", "terminate")
MUX_ON_VARIANTS = ("ntilde", "ntilde-aot")  # default SessionPersistence (KeepOnClose); "ntilde-aot-direct" is off
DOTNET_EPOCH_TICKS = 621355968000000000  # .NET ticks (100 ns) at 1970-01-01T00:00:00Z


def is_described_daemon(pid, exe, start_ticks, command=None, start_epoch=None):
    """The identity rule of docs/MODULE_OWNERSHIP.md (Ntilde.Mux.Contracts): the pid runs `<exe> mux serve` and started
    when the descriptor says (its UTC ticks, here within the 1 s resolution of `ps`). A recycled pid fails the start
    time even when it is another daemon of the same build."""
    if command is None:
        command = subprocess.run(["ps", "-ww", "-o", "command=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
    if not (runs_executable(command, exe) and command[len(exe):].split()[:2] == ["mux", "serve"]):
        return False
    if start_epoch is None:
        start_epoch = process_start_epoch(pid)
    if start_epoch is None:
        return False
    return abs(start_epoch - (start_ticks - DOTNET_EPOCH_TICKS) / 1e7) < 1.5


def log(*parts):
    print(time.strftime("%H:%M:%S"), *parts, flush=True)


class Harness:
    def __init__(self, out, termperf, work, ntilde_exe, ntilde_aot_exe=None):
        # Canonical absolute paths: the daemon runs from Environment.ProcessPath (MuxDaemonSpawner), so a relative or
        # symlinked path would never match it, and every identity check compares paths exactly.
        ntilde_exe = os.path.realpath(ntilde_exe) if ntilde_exe else ntilde_exe
        ntilde_aot_exe = os.path.realpath(ntilde_aot_exe) if ntilde_aot_exe else ntilde_aot_exe
        # Absolute: the measured shell can start anywhere (the user's home), and term_job.py opens these paths there.
        self.out, self.termperf, self.work = out, termperf, os.path.abspath(work)
        # The files the measured shells source live in a fresh owner-only directory, never in the (possibly shared,
        # possibly pre-existing) output directory, so no other account can replace what runs in them.
        self.private = tempfile.mkdtemp(prefix="ntilde-perf-shell-")
        self.zdot = os.path.join(self.private, "zdot")
        os.mkdir(self.zdot, 0o700)
        with open(os.path.join(self.zdot, ".zshrc"), "x") as f:
            f.write(ZSHRC)
        self.job = os.path.join(self.private, "job.zsh")
        with open(self.job, "x") as f:
            f.write(JOB_ZSH)
        # One private app-data root per Ntilde variant; "-direct" is the diagnostic variant with the mux daemon off.
        self.ntilde_appdata = {}
        for variant, extra in (("ntilde", {}), ("ntilde-aot", {}), ("ntilde-aot-direct", {"SessionPersistence": "Off"})):
            # In the fresh private directory, never under --out: a reused output tree could hold a symlink to the user's
            # real Ntilde root, and writing settings.json there would overwrite their settings.
            root = os.path.join(self.private, f"{variant}-appdata")
            os.mkdir(root, 0o700)
            with open(os.path.join(root, "settings.json"), "x") as f:
                json.dump({"FontSize": FONT_SIZE, "AutomaticUpdateChecks": False, **extra}, f)
            self.ntilde_appdata[variant] = root
        self.apps = {
            "ghostty": {"exe": "/Applications/Ghostty.app/Contents/MacOS/ghostty",
                        "args": ["--config-default-files=false", f"--window-width={COLS}", f"--window-height={ROWS}",
                                 f"--font-size={FONT_SIZE}"],
                        "bundle": "com.mitchellh.ghostty", "newtab": "cmd+t"},
            "iterm2": {"exe": "/Applications/iTerm.app/Contents/MacOS/iTerm2", "args": [],
                       "bundle": "com.googlecode.iterm2", "newtab": "cmd+t"},
            "ntilde": {"exe": ntilde_exe, "args": [], "bundle": None, "newtab": "cmd+t"},
            # The NativeAOT publish (what releases ship): same commit, same settings, same daemon behaviour.
            "ntilde-aot": {"exe": ntilde_aot_exe, "args": [], "bundle": None, "newtab": "cmd+t"},
            # Diagnostic only, not a default: SessionPersistence "Off" hosts the pty in the App (no mux daemon).
            "ntilde-aot-direct": {"exe": ntilde_aot_exe, "args": [], "bundle": None, "newtab": "cmd+t"},
        }
        self.pids_file = os.environ.get("PERF_LAUNCHED_PIDS_FILE")
        self.preexisting = {}  # helper pids that were running before this harness launched the app (not ours)
        self.identity = {}  # pid -> (executable, earliest, latest start time) of each app this harness launched
        self.fitted = {}  # pid -> "x,y,w,h" of the window fit_grid sized

    # ---- process control -------------------------------------------------------------------------------
    def env(self, name, ctrl, extra=None):
        env = dict(os.environ)
        for key in ("TERM_PROGRAM", "TERM_PROGRAM_VERSION", "TERM_SESSION_ID", "ITERM_SESSION_ID", "GHOSTTY_RESOURCES_DIR"):
            env.pop(key, None)
        # Ntilde reads its diagnostics and overrides from NTILDE_* variables (render or startup metrics, log level, the
        # mux session of a shell running inside Ntilde): none may leak in from the caller, or an ordinary session would
        # run instrumented or attach elsewhere. The phases that want one pass it in `extra`.
        for key in [k for k in env if k.startswith("NTILDE_")]:
            env.pop(key)
        env.update({"ZDOTDIR": self.zdot, "PERF_JOB": self.job, "PERF_CTRL": ctrl, "PERF_SCRIPTS": HERE,
                    "NTILDE_APPDATA_ROOT": self.ntilde_appdata.get(name, self.ntilde_appdata["ntilde"])})
        env.update(extra or {})
        return env

    def record_pid(self, pid, start=None):
        """`<pid> <start epoch>`: the start time lets both cleanup checks tell the process from a later one that reuses
        its pid, so a recycled pid never keeps the lease forever. Read now when not given (the process must be alive)."""
        if self.pids_file:
            start = process_start_epoch(pid) if start is None else start
            with open(self.pids_file, "a") as f:
                f.write(f"{pid} {int(start)}\n" if start is not None else f"{pid}\n")

    def record_intent(self, exe):
        """Written before every launch, so the lease wrapper knows which executables this run may have started even if
        it is interrupted between the spawn and record_pid: without a cleanup acknowledgement it then checks that none
        of them is running before it releases the lease."""
        if self.pids_file:
            with open(self.pids_file, "a") as f:
                f.write(f"launch {exe}\n")

    def remember_app(self, pid, exe, earliest, latest):
        """Record who `pid` is when it is launched: its executable and the window its start time must fall in."""
        self.identity[pid] = (exe, earliest, latest)

    def is_our_app(self, pid):
        """Alive and still the app this harness launched as `pid`: same executable, started within the recorded window.
        Checked before every quit keystroke or signal, so a pid recycled by an unrelated process (the app having exited
        during a stalled run) is treated as already gone and is never typed into or signalled."""
        if not self.alive(pid) or pid not in self.identity:
            return False
        exe, earliest, latest = self.identity[pid]
        command = subprocess.run(["ps", "-ww", "-o", "command=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
        if not runs_executable(command, exe):
            return False
        start = process_start_epoch(pid)
        return start is not None and earliest - 1.5 <= start <= latest + 1.5  # ps reports whole seconds

    @staticmethod
    def alive(pid):
        if os.name != "posix":  # macOS only: on Windows, os.kill(pid, 0) would terminate the process, not probe it
            raise RuntimeError("the perf harness runs on macOS only")
        try:  # reap first: an exited child of this harness is a zombie that still answers kill(pid, 0)
            if os.waitpid(pid, os.WNOHANG)[0] == pid:
                return False
        except ChildProcessError:
            pass
        try:
            os.kill(pid, 0)
            return True
        except ProcessLookupError:
            return False
        except PermissionError:
            return True

    def helper_pids(self, name, pid):
        """App-owned helper processes that host the shells: iTerm2's iTermServer, Ntilde's default `mux serve` daemon
        (SessionPersistence keeps shells in it, so it outlives the window). Ghostty hosts its ptys in-process.
        Ntilde's daemon is found only through the descriptor in this harness's private app-data root, never by
        command line: the user's own daemon (even one from the same executable) lives under another root."""
        if name.startswith("ntilde"):
            daemon = self.ntilde_daemon_pid(name)
            return [daemon] if daemon else []
        if name != "iterm2":
            return []
        # By executable (ps comm), not by a command-line match that any process naming the string would satisfy.
        return [pid for pid, program in process_table("comm")
                if is_helper(program, ITERM_HELPER_PATTERN) and pid not in self.preexisting.get(name, ())]

    def ntilde_daemon_pid(self, name):
        """The daemon serving this variant's private root, from <root>/mux/mux-endpoint.json, if it is alive and still
        runs this variant's executable with `mux serve` (pid-reuse guard)."""
        root = self.ntilde_appdata.get(name, self.ntilde_appdata["ntilde"])
        try:
            with open(os.path.join(root, "mux", "mux-endpoint.json")) as f:
                descriptor = json.load(f)
            daemon = int(descriptor.get("pid") or descriptor.get("Pid") or 0)  # MuxJsonContext writes camelCase
            start_ticks = descriptor.get("startTime")
        except (OSError, ValueError):
            return None
        if daemon <= 1 or not start_ticks:
            return None
        return daemon if is_described_daemon(daemon, self.apps[name]["exe"], start_ticks) else None

    def require_full_scale_payload(self, name):
        """The payload on disk must be the full-scale one the manifest describes (scale 1.0, same size and SHA-256): an
        interrupted smoke regeneration can leave a full-scale manifest beside a smaller file."""
        try:
            with open(os.path.join(self.work, "manifest.json")) as f:
                manifest = json.load(f)
        except (OSError, ValueError) as error:
            raise RuntimeError(f"no workload manifest in {self.work}: {error}")
        entry = manifest.get("files", {}).get(name, {})
        scale = manifest.get("scale")
        if not isinstance(scale, (int, float)) or abs(scale - 1.0) > 1e-9 or not entry:
            raise RuntimeError(f"the clean-memory phase needs the full-scale {name} (manifest scale {manifest.get('scale')})")
        path = os.path.join(self.work, name)
        digest = hashlib.sha256()
        with open(path, "rb") as f:
            for block in iter(lambda: f.read(1 << 20), b""):
                digest.update(block)
        if os.path.getsize(path) != entry.get("bytes") or digest.hexdigest() != entry.get("sha256"):
            raise RuntimeError(f"{path} does not match its full-scale manifest entry; regenerate the workloads")

    def workload_digests(self):
        """{file: sha256} of the workload set, from its manifest; the files on disk must match it. Every file a session
        reads must have an entry: one the manifest omits would be measured without its contents being checked."""
        with open(os.path.join(self.work, "manifest.json")) as f:
            manifest = json.load(f)
        missing = [name for name in CONSUMED_WORKLOADS if name not in manifest.get("files", {})]
        if missing:
            raise RuntimeError(f"{self.work}/manifest.json has no entry for {', '.join(missing)}; regenerate the workloads")
        digests = {}
        for name, entry in manifest.get("files", {}).items():
            digest = hashlib.sha256()
            with open(os.path.join(self.work, name), "rb") as f:
                for block in iter(lambda: f.read(1 << 20), b""):
                    digest.update(block)
            if digest.hexdigest() != entry.get("sha256"):
                raise RuntimeError(f"{name} does not match {self.work}/manifest.json; regenerate the workloads")
            digests[name] = entry["sha256"]
        return digests

    def installed_version(self, name):
        """The bundle version of the app this run launches (CFBundleShortVersionString), or None outside a bundle."""
        exe = self.apps[name]["exe"] or ""
        if "/Contents/MacOS/" not in exe:
            # An unbundled build (Ntilde's JIT or AOT output) has no version: identify it by a digest of the executable
            # and every assembly and native library beside it. For a JIT build the executable is only the apphost; the
            # code is in Ntilde.dll and its siblings, so a rebuilt renderer changes the digest even when the apphost
            # does not.
            try:
                folder = os.path.dirname(exe)
                # Recursively: the native rendering libraries (libSkiaSharp, libHarfBuzzSharp, libAvaloniaNative) load
                # from runtimes/osx*/native/, not from beside the apphost.
                parts = [exe] + sorted(os.path.join(root, n) for root, _, names in os.walk(folder)
                                       for n in names if n.endswith((".dll", ".dylib")))
                digest = hashlib.sha256()
                for path in parts:
                    digest.update(os.path.relpath(path, folder).encode() + b"\0")
                    with open(path, "rb") as f:
                        for block in iter(lambda: f.read(1 << 20), b""):
                            digest.update(block)
                return "build " + digest.hexdigest()[:12]
            except OSError:
                return None
        try:
            with open(exe.split("/Contents/MacOS/")[0] + "/Contents/Info.plist", "rb") as f:
                return plistlib.load(f).get("CFBundleShortVersionString")
        except (OSError, plistlib.InvalidFileException):
            return None

    def require_mux_daemon(self, name, shell_pid):
        """A mux-on variant's numbers count only when the measured shell really runs in this root's verified daemon: a
        local pane falls back to the direct factory when the daemon cannot be reached or its spawn fails
        (docs/MODULE_OWNERSHIP.md, PersistentSessionFactory), which would put direct-mode numbers under the mux-on
        label. So the shell's parent chain must reach the daemon. The explicit direct variant needs none."""
        if name not in MUX_ON_VARIANTS:
            return
        daemon = self.ntilde_daemon_pid(name)
        if not daemon:
            raise RuntimeError(f"{name}: no verified mux daemon in its private root; its shells would run direct")
        if daemon not in ancestors(shell_pid):
            raise RuntimeError(f"{name}: the measured shell (pid {shell_pid}) does not run under the mux daemon {daemon}")

    def other_instances(self, name):
        """Processes of the same app that this harness did not launch. The harness refuses to run beside them, so it can
        never quit, signal or type into the user's own copy."""
        exe = self.apps[name]["exe"]
        # Matched on the executable, so a command that merely names the path as an argument, such as this harness's own,
        # does not count. iTerm2 and Ghostty match from any install location.
        suffix = {"iterm2": "/Contents/MacOS/iTerm2", "ghostty": "/Contents/MacOS/ghostty"}.get(name)
        # The executable comes from `ps -o comm=` (the whole program path, spaces included), never from splitting the
        # command line, so an install path such as "/Applications/Terminal Apps/Ghostty.app" is still recognised.
        return [pid for pid, program in process_table("comm")
                if (program.endswith(suffix) if suffix else program == exe)]

    def require_no_other_instance(self, name):
        others = self.other_instances(name)
        if others:
            raise RuntimeError(f"{name} is already running (pids {others}); close it first, the harness never benchmarks beside "
                               "the user's own instance")

    def note_preexisting_helpers(self, name):
        """Called before each launch, so a helper of the user's own copy of the app is neither measured nor recorded.
        For iTerm2 the baseline also goes into the launched-pids file (`helpers <pattern> <pids>`): if the run is cut off
        before record_helpers, both cleanup checks still treat any newer surviving iTermServer as the benchmark's."""
        self.preexisting.pop(name, None)  # no baseline while taking the baseline: helper_pids must see every helper
        self.preexisting[name] = set(self.helper_pids(name, 0))
        if name == "iterm2" and self.pids_file:
            with open(self.pids_file, "a") as f:
                f.write(f"helpers {ITERM_HELPER_PATTERN} {','.join(map(str, sorted(self.preexisting[name]))) or '-'}\n")

    def record_helpers(self, name, pid):
        """Helpers outlive the app (the mux daemon by design; iTermServer until its shells exit), so they go into the
        lease's launched-pids file too: if one survives the run, the wrapper retains the lease instead of releasing it."""
        for helper in self.helper_pids(name, pid):
            self.record_pid(helper)

    def stop_ntilde_daemon(self, name):
        """The daemon keeps the environment of the launch that started it and would serve the next launch's shells,
        so every Ntilde launch here starts without one (the first-launch path) and the daemon is stopped after.
        Stopped through the app's own `mux kill-server` on this variant's private root, never by signalling a pid: it
        asks the daemon listening on that root's endpoint to shut down, and only a version-mismatched daemon is ever
        terminated, after the CLI re-verifies its identity (`MuxDaemonStop.Terminate`). A stale descriptor whose pid
        was recycled by another daemon, the user's included, is never signalled."""
        root = self.ntilde_appdata.get(name, self.ntilde_appdata["ntilde"])
        if not os.path.exists(os.path.join(root, "mux", "mux-endpoint.json")):
            return
        env = {**os.environ, "NTILDE_APPDATA_ROOT": root}
        r = subprocess.run([self.apps[name]["exe"], "mux", "kill-server"], env=env, capture_output=True, text=True, timeout=60)
        if r.returncode != 0 and "No multiplexer is running" not in r.stderr:
            raise RuntimeError(f"{name}: mux kill-server failed ({r.returncode}): {r.stderr.strip()}")

    def quit(self, name, pid, ctrl):
        self.record_helpers(name, pid)
        open(os.path.join(ctrl, "quit"), "w").close()
        time.sleep(2.5)  # TMOUT=1 shells exit, windows close
        # Quit this pid only: termperf asks that process's own application object to terminate (an Apple Event to it
        # alone; neither a bundle-id quit, which could reach the user's instance, nor a keystroke, which goes to whatever
        # app has focus). An identity-checked SIGTERM is the fallback.
        if self.is_our_app(pid):
            try:
                self.tp("terminate", pid, check=False, timeout=30)
            except subprocess.TimeoutExpired:
                pass
        if self.alive(pid):
            for _ in range(50):
                if not self.is_our_app(pid):
                    break
                time.sleep(0.1)
        if self.is_our_app(pid):
            os.kill(pid, signal.SIGTERM)
        for _ in range(100):
            if not self.is_our_app(pid):
                break
            time.sleep(0.1)
        if self.is_our_app(pid):
            log(f"{name}: still alive after quit, SIGTERM")
            os.kill(pid, signal.SIGTERM)
            time.sleep(3)
        if self.is_our_app(pid):
            log(f"{name}: SIGKILL")
            os.kill(pid, signal.SIGKILL)
            time.sleep(1)
        if name.startswith("ntilde"):
            self.stop_ntilde_daemon(name)
        for helper in self.helper_pids(name, pid):
            for _ in range(50):
                if not self.alive(helper):
                    break
                time.sleep(0.1)

    def stop_launched(self):
        """After a cancellation: a launched app that is still ours (its quit was cut short by the signal) gets SIGTERM,
        then SIGKILL, each only after the identity check."""
        for pid in list(self.identity):
            for sig, polls in ((signal.SIGTERM, 50), (signal.SIGKILL, 10)):
                if not self.is_our_app(pid):
                    break
                os.kill(pid, sig)
                for _ in range(polls):
                    if not self.is_our_app(pid):
                        break
                    time.sleep(0.1)

    def launch(self, name, ctrl, extra_env=None):
        if name.startswith("ntilde"):
            self.stop_ntilde_daemon(name)  # this root's daemon only
        self.require_no_other_instance(name)
        self.note_preexisting_helpers(name)
        app = self.apps[name]
        log_path = os.path.join(ctrl, "app.log")
        self.record_intent(app["exe"])
        earliest = time.time()
        proc = subprocess.Popen([app["exe"], *app["args"]], env=self.env(name, ctrl, extra_env), stdout=open(log_path, "w"),
                                stderr=subprocess.STDOUT, start_new_session=True)
        self.record_pid(proc.pid)  # an unreaped child: its pid cannot be reused before the start time is read
        self.remember_app(proc.pid, app["exe"], earliest, time.time())
        return proc.pid

    # ---- measurement primitives --------------------------------------------------------------------------
    def tp(self, *args, check=True, timeout=600):
        # Every command that focuses, sizes, types into or quits a pid first checks it is still the app this harness
        # launched (executable and start time): a pid reused by another app is never brought forward or sent input.
        if args[0] in TARGETED_COMMANDS and not self.is_our_app(int(args[1])):
            raise RuntimeError(f"termperf {args[0]}: pid {args[1]} is no longer the launched app")
        r = subprocess.run([self.termperf, *map(str, args)], capture_output=True, text=True, timeout=timeout)
        if check and r.returncode != 0:
            raise RuntimeError(f"termperf {args[0]} failed ({r.returncode}): {r.stderr.strip()} {r.stdout.strip()}")
        return r

    def footprint(self, pid):
        r = subprocess.run(["footprint", "-p", str(pid)], capture_output=True, text=True)
        for line in r.stdout.splitlines():
            if "Footprint:" in line:
                value, unit = line.split("Footprint:")[1].split()[:2]
                return float(value) * {"KB": 1 / 1024, "MB": 1, "GB": 1024}[unit]
        return None

    def rss(self, pid):
        r = subprocess.run(["ps", "-o", "rss=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
        return int(r) / 1024 if r else None

    def memory(self, name, pid, samples=3):
        """Median of `samples` readings 1 s apart: footprint (Activity Monitor's "Memory") swings while GPU surfaces
        are released after a resize, so a single reading is not trusted."""
        readings = []
        for i in range(samples):
            if i:
                time.sleep(1.0)
            reading = None
            for _ in range(3):  # footprint occasionally fails to attach; a failed reading is retried, never counted as 0
                reading = self.memory_reading(name, pid)
                if reading is not None:
                    break
                time.sleep(0.5)
            if reading is not None:
                readings.append(reading)
        if not readings:
            raise RuntimeError(f"{name}: footprint unavailable for pid {pid} or a helper")
        return {"readings": readings,
                "totalFootprintMB": statistics.median(r["totalFootprintMB"] for r in readings),
                "totalRssMB": statistics.median(r["totalRssMB"] for r in readings)}

    def memory_reading(self, name, pid):
        """One reading of the app plus its helpers, or None when any footprint or RSS could not be read."""
        reading = {"footprintMB": self.footprint(pid), "rssMB": self.rss(pid), "helpers": []}
        helpers = self.helper_pids(name, pid)
        if name in MUX_ON_VARIANTS and not helpers:  # its verified daemon is part of the total: without it, no reading
            return None
        for helper in helpers:
            reading["helpers"].append({"pid": helper, "footprintMB": self.footprint(helper), "rssMB": self.rss(helper)})
        parts = [reading] + reading["helpers"]
        if any(part["footprintMB"] is None or part["rssMB"] is None for part in parts):
            return None
        reading["totalFootprintMB"] = sum(part["footprintMB"] for part in parts)
        reading["totalRssMB"] = sum(part["rssMB"] for part in parts)
        return reading

    # ---- cold start ------------------------------------------------------------------------------------
    def coldstart(self, name, index):
        ctrl = os.path.join(self.out, "coldstart", f"{name}-{index:02d}")
        os.makedirs(ctrl)
        app = self.apps[name]
        if name.startswith("ntilde"):
            self.stop_ntilde_daemon(name)  # this root's daemon only
        self.require_no_other_instance(name)
        self.note_preexisting_helpers(name)
        extra = {"PERF_COLDSTART": "1"}
        if name.startswith("ntilde"):  # Ntilde's own phase timestamps (docs/performance/startup-measurement.md)
            extra.update({"NTILDE_STARTUP_METRICS": "1", "NTILDE_STARTUP_METRICS_OUT": os.path.join(ctrl, "startup_metrics.jsonl")})
        env = self.env(name, ctrl, extra)
        result_path = os.path.join(ctrl, "coldstart.json")
        # termperf appends the app's pid to PERF_LAUNCHED_PIDS_FILE itself, right after spawning it.
        self.record_intent(app["exe"])
        offset = os.path.getsize(self.pids_file) if self.pids_file and os.path.exists(self.pids_file) else 0
        earliest = time.time()
        result, pids, error = None, [], None
        try:
            r = subprocess.run([self.termperf, "coldstart", result_path, "20", app["exe"], *app["args"]], env=env,
                               capture_output=True, text=True, timeout=60)
            if r.returncode != 0:
                raise RuntimeError(f"coldstart failed: {r.stderr}")
            with open(result_path) as f:
                result = json.load(f)
            if result.get("markerMs") is None:  # no marker: a timeout, or an app that quit (crashed) before drawing it
                pid = int(result["pid"])
                self.remember_app(pid, app["exe"], result["launchWall"] - 1, result["launchWall"] + 3)
                if not self.is_our_app(pid):
                    raise RuntimeError(f"{name}: the app exited before drawing the marker")
            time.sleep(1.0)
            ready = [p for p in os.listdir(ctrl) if p.startswith("shell-ready-")]
            if ready:
                with open(os.path.join(ctrl, ready[0])) as f:
                    result["shellStartedMs"] = (float(f.read().strip()) - result["launchWall"]) * 1000
            if name in MUX_ON_VARIANTS:
                if not ready:
                    raise RuntimeError(f"{name}: no shell-ready file, so the shell's host cannot be checked")
                self.require_mux_daemon(name, int(ready[0][len("shell-ready-"):]))
        except Exception as failure:  # a failed attempt is still an attempt: recorded below once cleanup is verified
            error = repr(failure)
        finally:
            # Whatever failed after the spawn (termperf crashing or timing out included), stop the app it launched:
            # the pid comes from termperf's result, or from the lines it appended to the launched-pids file.
            # Identity comes from the launch, not from cleanup time: termperf's `<pid> <launch epoch>` line (or its
            # result's launchWall), so a pid reused while the capture ran is never taken for the app.
            launched = []
            if self.pids_file and os.path.exists(self.pids_file):
                with open(self.pids_file) as f:
                    f.seek(offset)
                    launched = [(pid, start) for pid, start in parse_launch_record(f.read())[0] if start is not None]
            if result and result.get("pid") and not launched:
                launched = [(int(result["pid"]), result.get("launchWall", earliest))]
            pids = [pid for pid, _ in launched]
            for pid, start in launched:
                self.remember_app(pid, app["exe"], start - 1, start + 3)  # spawned within moments of the token
                self.quit(name, pid, ctrl)
        survivors = [pid for pid in pids if self.is_our_app(pid)]
        if survivors:  # cleanup not verified: stop the run (the lease wrapper then retains the lease)
            raise RuntimeError(f"{name}: launched app {survivors} survived quit; {error or 'no measurement error'}")
        if error:
            return {"app": name, "index": index, "error": error}
        result.update({"app": name, "index": index})
        return result

    # ---- main session ------------------------------------------------------------------------------------
    def command(self, ctrl, state, cmd, timeout=900):
        n = state["n"]
        tmp = os.path.join(ctrl, f".cmd-{n}.json")
        with open(tmp, "w") as f:
            json.dump(cmd, f)
        os.rename(tmp, os.path.join(ctrl, f"cmd-{n}.json"))
        state["n"] += 1
        if cmd["op"] == "exit":
            return None
        res = os.path.join(ctrl, f"res-{n}.json")
        deadline = time.time() + timeout
        while not os.path.exists(res):
            if time.time() > deadline:
                raise TimeoutError(f"no result for {cmd['op']}")
            time.sleep(0.05)
        with open(res) as f:
            result = json.load(f)
        if not result.get("ok"):
            raise RuntimeError(f"{cmd['op']} failed: {result}")
        return result

    def fit_grid(self, name, pid, tty, ctrl, state):
        """Places the window and sizes it to the target grid; raises unless the shell's own tty reports COLS x ROWS.
        termperf fit exits 3 when it cannot converge, and the job's size op returns whatever size it ends at, so both
        are checked: no reading is ever taken from a window of another size."""
        time.sleep(1.5)
        self.record_helpers(name, pid)
        fit = self.tp("fit", pid, tty, COLS, ROWS, *PLACE, check=False)
        size = self.command(ctrl, state, {"op": "size", "cols": COLS, "rows": ROWS, "timeout": 10})
        if fit.returncode != 0 or (size["cols"], size["rows"]) != (COLS, ROWS):
            raise RuntimeError(f"grid is {size['cols']}x{size['rows']} (fit exit {fit.returncode}): {fit.stdout} {fit.stderr}")
        with open(os.path.join(ctrl, "job-ready")) as f:
            self.require_mux_daemon(name, json.load(f)["pid"])  # term_job.py, a child of the measured shell
        placed = json.loads(fit.stdout)
        self.fitted[pid] = f"{placed['x']},{placed['y']},{placed['w']},{placed['h']}"  # later steps act on this window only
        return fit.stdout.strip()

    def wait_file(self, path, timeout=60):
        deadline = time.time() + timeout
        while not os.path.exists(path):
            if time.time() > deadline:
                raise TimeoutError(path)
            time.sleep(0.05)

    def session(self, name, index, throughput_reps, latency_samples, metrics=False):
        ctrl = os.path.join(self.out, "sessions", f"{name}-{index:02d}" + ("-metrics" if metrics else ""))
        os.makedirs(ctrl)
        extra = {}
        if metrics:
            extra = {"NTILDE_RENDER_METRICS": "1", "NTILDE_RENDER_METRICS_OUT": os.path.join(ctrl, "render_metrics.jsonl")}
        pid = self.launch(name, ctrl, extra)
        state = {"n": 0}
        result = {"app": name, "index": index, "pid": pid}
        try:
            self.wait_file(os.path.join(ctrl, "job-ready"), 60)
            with open(os.path.join(ctrl, "job-ready")) as f:
                tty = json.load(f)["tty"]
            result["fit"] = self.fit_grid(name, pid, tty, ctrl, state)
            log(f"{name}#{index}: grid {COLS}x{ROWS} ok, pid {pid}")
            if metrics:
                result["frames"] = self.frame_runs(name, pid, ctrl, state)
                return result
            time.sleep(6)
            result["memIdle"] = self.memory(name, pid)
            self.command(ctrl, state, {"op": "lines", "file": os.path.join(self.work, "lines_100k.txt")})
            time.sleep(6)
            result["mem100k"] = self.memory(name, pid)
            log(f"{name}#{index}: memory idle {result['memIdle']['totalFootprintMB']:.0f} MB, 100k {result['mem100k']['totalFootprintMB']:.0f} MB")
            files = [os.path.join(self.work, f) for f in THROUGHPUT_FILES]
            result["throughput"] = self.command(ctrl, state, {"op": "throughput", "files": files, "reps": throughput_reps},
                                                timeout=3600)["runs"]
            log(f"{name}#{index}: throughput done")
            result["frames"] = self.frame_runs(name, pid, ctrl, state)
            result["latency"] = self.latency(name, pid, ctrl, state, latency_samples)
            result["memTabs"] = self.tabs(name, pid, ctrl)
            log(f"{name}#{index}: 4 tabs {result['memTabs']['totalFootprintMB']:.0f} MB")
        finally:
            try:
                self.command(ctrl, state, {"op": "exit"})
            except Exception:
                pass
            self.quit(name, pid, ctrl)
        return result

    def metrics_session(self, name, index):
        """A render-metrics session; usable only if the app wrote at least one render-metrics record. Ntilde opens no
        writer when its output cannot be created, so a session without one is a failure, not an empty table row."""
        result = self.session(name, index, 0, 0, metrics=True)
        path = os.path.join(self.out, "sessions", f"{name}-{index:02d}-metrics", "render_metrics.jsonl")
        if render_records(path) == 0:  # read after quit: the app has exited and flushed
            raise RuntimeError(f"{name}: the metrics session wrote no render-metrics record to {path}")
        return result

    def latency_session(self, name, index, samples):
        """Key-to-screen latency alone on a fresh launch (the "latency" phase), for re-measuring it without the
        throughput, pacing and memory steps of the main session."""
        ctrl = os.path.join(self.out, "latency", f"{name}-{index:02d}")
        os.makedirs(ctrl)
        pid = self.launch(name, ctrl)
        state = {"n": 0}
        result = {"app": name, "index": index, "pid": pid}
        try:
            self.wait_file(os.path.join(ctrl, "job-ready"), 60)
            with open(os.path.join(ctrl, "job-ready")) as f:
                tty = json.load(f)["tty"]
            result["fit"] = self.fit_grid(name, pid, tty, ctrl, state)
            time.sleep(3)
            result["latency"] = self.latency(name, pid, ctrl, state, samples)
        finally:
            try:
                self.command(ctrl, state, {"op": "exit"})
            except Exception:
                pass
            self.quit(name, pid, ctrl)
        return result

    def memory_session(self, name, index):
        """Clean memory states on a fresh launch: idle; 4 tabs with no output; after 200 MB of output in the first tab.
        (The main session's last reading follows its throughput/latency workloads, so it mixes tab cost with retained
        history; this phase separates the two.)"""
        # "after 200 MB" holds only for the full-scale workloads: refuse a --scale smoke set before launching anything,
        # so no reading of this session is taken under a label it would not deserve.
        self.require_full_scale_payload("ascii_ansi_50m.txt")
        ctrl = os.path.join(self.out, "memory", f"{name}-{index:02d}")
        os.makedirs(ctrl)
        pid = self.launch(name, ctrl)
        state = {"n": 0}
        result = {"app": name, "index": index, "pid": pid}
        try:
            self.wait_file(os.path.join(ctrl, "job-ready"), 60)
            with open(os.path.join(ctrl, "job-ready")) as f:
                tty = json.load(f)["tty"]
            result["fit"] = self.fit_grid(name, pid, tty, ctrl, state)
            time.sleep(6)
            result["idle"] = self.memory(name, pid)
            result["tabs4"] = self.tabs(name, pid, ctrl)
            # The output goes to the first tab's tty whichever tab is in front, so no tab switch is needed.
            files = [os.path.join(self.work, "ascii_ansi_50m.txt")]
            written = self.command(ctrl, state, {"op": "throughput", "files": files, "reps": 4, "pause": 0.2}, timeout=1800)
            result["after200MBBytes"] = sum(run["bytes"] for run in written["runs"])
            time.sleep(6)
            result["after200MB"] = self.memory(name, pid)
            log(f"{name}#{index} memory: idle {result['idle']['totalFootprintMB']:.0f}, 4 tabs {result['tabs4']['totalFootprintMB']:.0f}, "
                f"after 200 MB {result['after200MB']['totalFootprintMB']:.0f}")
        finally:
            try:
                self.command(ctrl, state, {"op": "exit"})
            except Exception:
                pass
            self.quit(name, pid, ctrl)
        return result

    def frame_runs(self, name, pid, ctrl, state):
        runs = {}
        for label, cmd, seconds in (
                ("flood", {"op": "cat", "file": os.path.join(self.work, "vt_scroll_plain.txt")}, 10),
                ("paced", {"op": "paced", "file": os.path.join(self.work, "ascii_ansi_50m.txt"), "lines_per_sec": 2000,
                           "seconds": 6}, 8)):
            go = os.path.join(ctrl, f"go-{label}")
            ready = os.path.join(ctrl, f"ready-{label}")
            cmd = {**cmd, "go": go, "ready": ready}
            out = os.path.join(ctrl, f"frames-{label}.json")
            n = state["n"]
            # Start the payload command first (it blocks on the go file), then the recorder creates the go file.
            tmp = os.path.join(ctrl, f".cmd-{n}.json")
            with open(tmp, "w") as f:
                json.dump(cmd, f)
            os.rename(tmp, os.path.join(ctrl, f"cmd-{n}.json"))
            state["n"] += 1
            # The job says when its preparation (clear, DA1 sync, reading the payload) is done and it waits for the go
            # file, so the recorder's clock starts at the payload, not at an assumed delay.
            self.wait_file(ready, 120)
            self.tp("frames", pid, seconds, go, out, self.fitted[pid])
            res = os.path.join(ctrl, f"res-{n}.json")
            self.wait_file(res, 600)
            with open(res) as f:
                payload = json.load(f)
            if not payload.get("ok"):
                raise RuntimeError(f"{label} payload failed: {payload}")
            with open(out) as f:
                frames = json.load(f)
            runs[label] = {"payload": payload, **frames}
        return runs

    def latency(self, name, pid, ctrl, state, samples):
        stop = os.path.join(ctrl, "stop-echo")
        n = state["n"]
        tmp = os.path.join(ctrl, f".cmd-{n}.json")
        with open(tmp, "w") as f:
            json.dump({"op": "echo", "stop": stop}, f)
        os.rename(tmp, os.path.join(ctrl, f"cmd-{n}.json"))
        state["n"] += 1
        time.sleep(1.5)
        out = os.path.join(ctrl, "latency.json")
        try:
            self.tp("latency", pid, samples, out, self.fitted[pid], timeout=1800)
        finally:
            open(stop, "w").close()
            self.wait_file(os.path.join(ctrl, f"res-{n}.json"), 30)
        with open(out) as f:
            data = json.load(f)
        ms = [s["ms"] for s in data["samples"]]
        median = f"{statistics.median(ms):.1f} ms" if ms else "unavailable (no sample observed)"
        log(f"{name}: latency median {median} over {len(ms)} (missed {data['missed']})")
        return data

    def tabs(self, name, pid, ctrl):
        for i in range(3):
            self.tp("key", pid, self.apps[name]["newtab"])
            time.sleep(2.0)
        deadline = time.time() + 20
        while len([p for p in os.listdir(ctrl) if p.startswith("tab-")]) < 3 and time.time() < deadline:
            time.sleep(0.2)
        count = len([p for p in os.listdir(ctrl) if p.startswith("tab-")])
        if count != 3:
            raise RuntimeError(f"{name}: {count} extra tabs confirmed, not 3; the 4-tab reading would be wrong")
        for marker in [p for p in os.listdir(ctrl) if p.startswith("tab-")]:  # tab-$$: each new tab's shell
            self.require_mux_daemon(name, int(marker[len("tab-"):]))  # a later tab can fall back to direct
        time.sleep(6)
        sample = self.memory(name, pid)
        sample["extraTabs"] = count
        return sample


THROUGHPUT_FILES = ["ascii_ansi_50m.txt", "unicode_cjk_20m.txt", "vt_scroll_plain.txt", "vt_dense_cells.txt",
                    "vt_light_cells.txt", "vt_cursor_motion.txt", "vt_scroll_region.txt"]
# Every workload file a phase reads: the throughput set (which includes the pacing and memory payloads) and the
# scrollback-memory step's lines.
CONSUMED_WORKLOADS = THROUGHPUT_FILES + ["lines_100k.txt"]


def render_records(path):
    """How many lines of a render-metrics file are valid records (JSON with a numeric FrameTimeMs); 0 if it is missing."""
    try:
        with open(path, encoding="utf-8") as f:
            lines = [line for line in f if line.strip()]
    except OSError:
        return 0
    count = 0
    for line in lines:
        try:
            record = json.loads(line)
        except ValueError:
            continue
        count += isinstance(record, dict) and isinstance(record.get("FrameTimeMs"), (int, float))
    return count


class Cancelled(BaseException):
    """SIGTERM or SIGINT: unwinds every session through its `finally` (which quits the app it launched) and main's cleanup.
    A BaseException, so `guarded` (which catches Exception) records it as nothing and lets it through."""


def install_cancellation():
    """The first SIGTERM/SIGINT raises Cancelled; later ones only log, so they cannot interrupt the cleanup it starts.
    A handler, not SIG_IGN: child processes start with default dispositions either way, but an ignored signal would be
    inherited by every tool the cleanup spawns."""
    def again(signum, _frame):
        log(f"{signal.Signals(signum).name} while cancelling: cleanup continues")

    def cancel(signum, _frame):
        for sig in (signal.SIGTERM, signal.SIGINT):
            signal.signal(sig, again)
        raise Cancelled(signal.Signals(signum).name)

    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, cancel)


def guarded(run, name, index):
    """A failed session (e.g. the user took focus during the latency step) is recorded, not fatal."""
    try:
        return run()
    except Exception as error:
        log(f"{name}#{index}: FAILED {error!r}")
        return {"app": name, "index": index, "error": repr(error)}


def carry_lease_marker():
    """Put the lease's worker marker on this process's own command line (re-exec once). Lease recovery
    (scripts/terminfo/desktop-lock.mjs, findMarkedProcesses) scans command lines for it, so a harness still running
    after its wrapper died keeps the lease from being recovered. Returns the marker."""
    marker = os.environ.get("PERF_LEASE_MARKER", "")
    if not marker.startswith("--ntilde-terminfo-"):
        sys.exit("run under scripts/perf/with-desktop-lock.mjs (no lease marker)")
    if marker not in sys.argv[1:]:
        os.execv(sys.executable, [sys.executable, "-I", os.path.abspath(__file__), *sys.argv[1:], marker])
    return marker


def parse_launch_record(text):
    """The launched-pids file: `<pid> [<start epoch>]`, `launch <exe>`, `helpers <pattern> <baseline pids|->`.
    Mirrors lease-release.mjs, which reads the same file."""
    pids, exes, helpers = [], [], []
    for line in text.splitlines():
        parts = line.split()
        if line.startswith("launch "):
            exes.append(line[len("launch "):])
        elif line.startswith("helpers ") and len(parts) == 3:
            helpers.append((parts[1], set() if parts[2] == "-" else {int(p) for p in parts[2].split(",")}))
        elif parts and parts[0].isdigit() and int(parts[0]) > 1 and len(parts) <= 2:
            pids.append((int(parts[0]), float(parts[1]) if len(parts) == 2 else None))
    return pids, exes, helpers


def cleanup_is_complete(pids_file, alive, table, same=same_process, programs=lambda: process_table("comm")):
    """True when every pid the run recorded has exited (a reused pid does not count), no executable it set out to launch
    is running, and no helper newer than its pre-launch baseline survives. `alive`, `table` and `same` are injected so the
    check can be tested without processes."""
    text = ""
    if pids_file and os.path.exists(pids_file):
        with open(pids_file) as f:
            text = f.read()
    pids, exes, helpers = parse_launch_record(text)
    if any(same(pid, start, alive) for pid, start in pids):
        return False
    rows = table()
    if any(runs_executable(command, exe) for _, command in rows for exe in exes):
        return False
    if not helpers:
        return True
    return not any(is_helper(program, pattern) and pid not in baseline
                   for pid, program in programs() for pattern, baseline in helpers)


def merge_versions(results, apps, current):
    """Stamp this run's app versions (`current`: name -> version, None when unidentified) into a checkpoint, or return
    why not. A checkpoint keeps the versions of apps not in this run and never mixes two versions of one app (the tables
    label each app with a single version); an app it already labels must be identified again now, or today's unknown
    build would be filed under the old label."""
    recorded = results.setdefault("versions", {})
    measured = {entry["app"] for value in results.values() if isinstance(value, list) for entry in value}
    installed = {name: version for name, version in current.items() if version}
    unidentified = sorted(name for name in apps if name in recorded and name not in installed)
    if unidentified:
        return f"labels {unidentified} with a version this run cannot identify"
    unverifiable = sorted(name for name in installed if name in measured and name not in recorded)
    if unverifiable:  # existing measurements of these apps carry no version: today's would be stamped onto them
        return f"holds unversioned results for {unverifiable}"
    conflicts = {name: (recorded[name], v) for name, v in installed.items() if recorded.get(name) not in (None, v)}
    if conflicts:
        return f"holds results for other versions {conflicts}"
    recorded.update(installed)
    return None


def main():
    marker = carry_lease_marker()
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True)
    parser.add_argument("--termperf", required=True)
    parser.add_argument("--work", required=True, help="directory written by gen_workloads.py")
    parser.add_argument("--ntilde", default=os.path.join(REPO, "src/Ntilde.App/bin/Release/net10.0/Ntilde"))
    parser.add_argument("--ntilde-aot", default=None, help="NativeAOT publish of the same commit (app name ntilde-aot)")
    parser.add_argument("--apps", default="ntilde,ghostty,iterm2")
    parser.add_argument("--sessions", type=int, default=3)
    parser.add_argument("--reps", type=int, default=5)
    parser.add_argument("--latency-samples", type=int, default=200)
    parser.add_argument("--coldstarts", type=int, default=10)
    parser.add_argument("--phases", default="coldstart,sessions,metrics")
    args, extra = parser.parse_known_args()
    if extra != [marker]:
        parser.error(f"unrecognized arguments: {' '.join(a for a in extra if a != marker)}")
    if not os.environ.get("PERF_DESKTOP_LEASE"):
        sys.exit("run under scripts/perf/with-desktop-lock.mjs")
    os.umask(0o077)  # every directory and file this run creates is owner-only
    require_private_dir(args.out)
    h = Harness(os.path.abspath(args.out), args.termperf, args.work, args.ntilde, args.ntilde_aot)
    apps = args.apps.split(",")
    phases = args.phases.split(",")
    for name in apps:
        h.require_no_other_instance(name)
    results_path = os.path.join(args.out, "results.json")
    results = {"coldstart": [], "sessions": [], "metrics": []}
    if os.path.exists(results_path):
        with open(results_path) as f:
            results = json.load(f)

    # What this run measures. A checkpoint keeps the versions of apps not in this run, and refuses to mix two versions of
    # one app in one results file (the tables label each app with a single version).
    refusal = merge_versions(results, apps, {name: h.installed_version(name) for name in apps})
    if refusal:
        sys.exit(f"{args.out} {refusal}; use a new --out")
    measured = {entry["app"] for value in results.values() if isinstance(value, list) for entry in value}
    # The workload set too: a smoke set and a full-scale set share file names, so results from both must never land in
    # one checkpoint (or one table row).
    workloads = h.workload_digests()
    if results.get("workloads") not in (None, workloads) or (results.get("workloads") is None and measured):
        sys.exit(f"{args.out} holds results for another or an unrecorded workload set; use a new --out")
    results["workloads"] = workloads

    def save():  # a fresh, exclusively created temp file + rename: atomic, and never writes through a planted entry
        fd, tmp = tempfile.mkstemp(prefix=".results-", suffix=".json", dir=args.out)
        with os.fdopen(fd, "w") as f:
            json.dump(results, f, indent=1)
        os.replace(tmp, results_path)

    # The checkpoint itself as well as the directories: a session whose directory was moved away must still not be
    # collected again and counted twice.
    recorded_sessions = sorted({f"{phase}/{entry['app']}" for phase in phases for entry in results.get(phase, [])
                                if entry.get("app") in apps})
    if recorded_sessions:
        sys.exit(f"{args.out} already records {', '.join(recorded_sessions[:6])}; use a new --out")
    collected = already_collected(args.out, apps, phases)
    if collected:
        sys.exit(f"{args.out} already holds {', '.join(collected[:6])}; a run never reuses a session directory, use a new --out")
    usable, cancelled = 0, None
    install_cancellation()
    try:
        usable = run_phases(h, apps, phases, args, results, save)
    except Cancelled as signal_name:
        cancelled = str(signal_name)
        log(f"{cancelled}: cancelled; the sessions quit their apps on the way out")
        h.stop_launched()  # in case the signal cut a quit short
    finally:
        for name in apps:  # leave no daemon of ours behind, whatever failed
            if name.startswith("ntilde"):
                h.stop_ntilde_daemon(name)
        # The wrapper releases the lease on this acknowledgement; without it, it checks independently or retains.
        ack = os.environ.get("PERF_CLEANUP_ACK")
        try:
            complete = bool(ack) and cleanup_is_complete(h.pids_file, Harness.alive, process_table)
        except RuntimeError as error:  # a failed scan: no acknowledgement, so the wrapper checks again or retains
            log(f"cleanup check failed: {error}")
            complete = False
        if complete:
            open(ack, "w").close()
        shutil.rmtree(h.private, ignore_errors=True)
    if cancelled:
        sys.exit(128 + getattr(signal, cancelled))
    if usable == 0:  # every requested session failed: the error records are saved, but this is not a success
        log("no usable measurement was collected")
        sys.exit(1)
    log("done")


def run_phases(h, apps, phases, args, results, save):
    """Runs the requested phases; returns how many measured entries came back without an error."""
    usable = 0

    def keep(kind, entry):
        nonlocal usable
        results.setdefault(kind, []).append(entry)
        usable += "error" not in entry
        save()

    if "coldstart" in phases:
        # One unmeasured launch per app warms the page cache, then round-robin so drift hits every app alike.
        for name in apps:
            h.coldstart(name, 0)
        for i in range(1, args.coldstarts + 1):
            order = apps[:]
            random.Random(i).shuffle(order)
            for name in order:
                r = h.coldstart(name, i)
                log(f"coldstart {name}#{i}: marker {r.get('markerMs')} ms, shell {r.get('shellStartedMs')} ms")
                keep("coldstart", r)
    if "sessions" in phases:
        for i in range(args.sessions):
            for name in apps:
                keep("sessions", guarded(lambda: h.session(name, i, args.reps, args.latency_samples), name, i))
    if "latency" in phases:
        results.setdefault("latency", [])
        for i in range(args.sessions):
            for name in apps:
                keep("latency", guarded(lambda: h.latency_session(name, i, args.latency_samples), name, i))
    if "memory" in phases:
        results.setdefault("memory", [])
        for i in range(args.sessions):
            for name in apps:
                keep("memory", guarded(lambda: h.memory_session(name, i), name, i))
    for name in [a for a in apps if a.startswith("ntilde")] if "metrics" in phases else []:
        for i in range(args.sessions):
            keep("metrics", guarded(lambda: h.metrics_session(name, i), name, i))
    return usable


if __name__ == "__main__":
    main()
