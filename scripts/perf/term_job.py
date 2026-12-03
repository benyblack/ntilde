#!/usr/bin/env python3
"""Runs *inside* the terminal under test and executes commands the orchestrator drops into a control directory.

The orchestrator (run_leaders.py) writes CTRL/cmd-<n>.json; this process executes it against its own tty and
writes CTRL/res-<n>.json. Every timed output step ends with a DA1 round trip ("ESC [ c"): a terminal answers it
only after it has parsed every byte written before it, so the measured time covers consumption of the whole
payload by the terminal, not just the kernel accepting it into the pty buffer. (Where a separate process hosts the
pty and parses first, such as Ntilde's mux daemon, that process answers, so the time is its ingestion, not the window's.)

Usage (from the job's shell): python3 -I term_job.py CTRL_DIR
"""
import json
import os
import select
import subprocess
import sys
import termios
import time
import tty

CTRL = sys.argv[1]
IN, OUT = sys.stdin.fileno(), sys.stdout.fileno()


def write_all(data):
    view = memoryview(data)
    while view:
        n = os.write(OUT, view)
        view = view[n:]


def sync(timeout=300.0):
    """DA1 round trip; requires cbreak mode. Returns seconds spent waiting for the reply."""
    t0 = time.perf_counter()
    write_all(b"\x1b[c")
    buf = b""
    deadline = t0 + timeout
    while True:
        left = deadline - time.perf_counter()
        if left <= 0:
            raise TimeoutError("no DA1 reply")
        ready, _, _ = select.select([IN], [], [], left)
        if ready:
            buf += os.read(IN, 4096)
            if b"\x1b[?" in buf and buf.rstrip().endswith(b"c"):
                return time.perf_counter() - t0


class Cbreak:
    def __enter__(self):
        self.saved = termios.tcgetattr(IN)
        tty.setcbreak(IN)
        termios.tcflush(IN, termios.TCIFLUSH)

    def __exit__(self, *exc):
        termios.tcsetattr(IN, termios.TCSAFLUSH, self.saved)


def clear():
    write_all(b"\x1b[0m\x1b[r\x1b[H\x1b[2J\x1b[3J")


def size():
    rows, cols = os.get_terminal_size(OUT).lines, os.get_terminal_size(OUT).columns
    return cols, rows


def wait_go(path, timeout=120, ready=None):
    """Signals readiness (when asked) and waits for the recorder's go file."""
    if ready:
        open(ready, "w").close()
    deadline = time.time() + timeout
    while not os.path.exists(path):
        if time.time() > deadline:
            raise TimeoutError("go file never appeared: " + path)
        time.sleep(0.005)


def op_size(cmd):
    deadline = time.time() + cmd.get("timeout", 60)
    while size() != (cmd["cols"], cmd["rows"]) and time.time() < deadline:
        time.sleep(0.05)
    return {"cols": size()[0], "rows": size()[1], "tty": os.ttyname(OUT)}


def op_throughput(cmd):
    runs = []
    with Cbreak():
        for rep in range(cmd["reps"]):
            for path in cmd["files"]:
                clear()
                sync()
                t0 = time.perf_counter()
                subprocess.run(["/bin/cat", path], stdout=OUT, check=True)
                t_cat = time.perf_counter()
                sync()
                t1 = time.perf_counter()
                runs.append({"rep": rep, "file": os.path.basename(path), "bytes": os.path.getsize(path),
                             "seconds": t1 - t0, "cat_seconds": t_cat - t0})
                time.sleep(cmd.get("pause", 0.5))
        clear()
        sync()
    return {"runs": runs}


def op_cat(cmd):
    """One payload, optionally started by a go file (so a frame recorder can start first)."""
    with Cbreak():
        clear()
        sync()
        if cmd.get("go"):
            wait_go(cmd["go"], ready=cmd.get("ready"))
        t0 = time.perf_counter()
        subprocess.run(["/bin/cat", cmd["file"]], stdout=OUT, check=True)
        sync()
        return {"seconds": time.perf_counter() - t0, "bytes": os.path.getsize(cmd["file"])}


def op_paced(cmd):
    """Write a file at a fixed line rate (a fast build log): lines_per_sec, for at most `seconds`."""
    with open(cmd["file"], "rb") as handle:
        lines = handle.read().splitlines(keepends=True)
    rate, seconds = cmd["lines_per_sec"], cmd["seconds"]
    tick = 0.002
    per_tick = max(1, round(rate * tick))
    with Cbreak():
        clear()
        sync()
        if cmd.get("go"):
            wait_go(cmd["go"], ready=cmd.get("ready"))
        start = time.perf_counter()
        i, next_t = 0, start
        while time.perf_counter() - start < seconds and i < len(lines):
            write_all(b"".join(lines[i:i + per_tick]))
            i += per_tick
            next_t += tick
            delay = next_t - time.perf_counter()
            if delay > 0:
                time.sleep(delay)
        sync()
        return {"lines": i, "seconds": time.perf_counter() - start}


def op_echo(cmd):
    """Canonical mode with kernel echo (like `cat > /dev/null`): typed keys are echoed by the tty driver, so the
    measured key-to-photon path has no shell or line editor in it. Ends when the stop file appears."""
    clear()
    write_all(b"\x1b[2 q")
    termios.tcflush(IN, termios.TCIFLUSH)
    while not os.path.exists(cmd["stop"]):
        ready, _, _ = select.select([IN], [], [], 0.05)
        if ready:
            os.read(IN, 4096)
    clear()
    return {"ok": True}


def op_lines(cmd):
    with Cbreak():
        t0 = time.perf_counter()
        subprocess.run(["/bin/cat", cmd["file"]], stdout=OUT, check=True)
        sync()
        return {"seconds": time.perf_counter() - t0}


OPS = {"size": op_size, "throughput": op_throughput, "cat": op_cat, "paced": op_paced, "echo": op_echo,
       "lines": op_lines, "clear": lambda cmd: (clear(), {"ok": True})[1]}


def main():
    write_all(b"\x1b[2 q")
    with open(os.path.join(CTRL, ".job-ready"), "w") as handle:
        json.dump({"pid": os.getpid(), "tty": os.ttyname(OUT), "cols": size()[0], "rows": size()[1]}, handle)
    os.rename(os.path.join(CTRL, ".job-ready"), os.path.join(CTRL, "job-ready"))  # readers never see a partial file
    n = 0
    while True:
        path = os.path.join(CTRL, f"cmd-{n}.json")
        if not os.path.exists(path):
            time.sleep(0.02)
            continue
        with open(path) as handle:
            cmd = json.load(handle)
        if cmd["op"] == "exit":
            return
        try:
            result = {"ok": True, **OPS[cmd["op"]](cmd)}
        except Exception as error:  # report, never hang the orchestrator
            result = {"ok": False, "error": repr(error)}
        tmp = os.path.join(CTRL, f".res-{n}.json")
        with open(tmp, "w") as handle:
            json.dump(result, handle)
        os.rename(tmp, os.path.join(CTRL, f"res-{n}.json"))
        n += 1


if __name__ == "__main__":
    main()
