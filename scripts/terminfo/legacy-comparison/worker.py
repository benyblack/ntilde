"""Private PTY worker. The desktop owner sends serial, numbered commands."""

import json
import os
from pathlib import Path
import re
import select
import sys
import termios
import time
import tty

DA = re.compile(rb"\x1b\[\?[0-9;]+c")


def publish(directory, name, record):
    path = directory / name
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(record), encoding="utf-8")
    temporary.rename(path)


def exchange(request, query):
    termios.tcflush(0, termios.TCIFLUSH)
    if request:
        pending = memoryview(request)
        while pending:
            pending = pending[os.write(1, pending):]
    reply = b""
    if query:
        deadline = time.monotonic() + 2
        while not DA.search(reply):
            remaining = deadline - time.monotonic()
            if remaining <= 0 or not select.select([0], [], [], remaining)[0]:
                break
            chunk = os.read(0, 4096)
            if not chunk:
                break
            reply += chunk
    return {"written": request.hex(), "reply": reply.hex()}


def run(directory, marker):
    identity = {"runId": marker.removeprefix("--ntilde-terminfo-worker="),
                "pid": os.getpid(), "tty": os.ttyname(0)}
    original = termios.tcgetattr(0)
    tty.setraw(0)
    try:
        publish(directory, "ready.json", identity)
        sequence = 0
        while True:
            command_path = directory / f"command-{sequence}.json"
            if not command_path.is_file():
                time.sleep(0.02)
                continue
            command = json.loads(command_path.read_text(encoding="utf-8"))
            response = exchange(bytes.fromhex(command["written"]), command["query"])
            size = os.get_terminal_size(0)
            response.update(identity, sequence=sequence, pty=[size.lines, size.columns])
            publish(directory, f"reply-{sequence}.json", response)
            sequence += 1
    finally:
        termios.tcsetattr(0, termios.TCSANOW, original)


if __name__ == "__main__":
    run(Path(sys.argv[1]), sys.argv[2])
