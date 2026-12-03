#!/usr/bin/env python3
"""Generate the deterministic terminal-throughput workloads used by scripts/perf/run_leaders.py.

Every file is produced from a fixed seed, so two runs of this script write byte-identical files (the
runner records their SHA-256). The vtebench-style payloads are original re-implementations of the
*kinds* of load vtebench exercises (dense attribute churn, cursor motion, region scrolling); they are
not vtebench's own scripts, so nothing third-party is installed or executed.

Usage: python3 -I scripts/perf/gen_workloads.py OUT_DIR [--cols 120] [--rows 40] [--scale 1.0]
"""
import argparse
import hashlib
import json
import os
import random
import sys

MIB = 1024 * 1024

WORDS = ("build compile link test pass fail warn error info debug request response cache hit miss "
         "worker thread queue flush render frame parse token buffer socket retry timeout connect "
         "module package resolve fetch upload commit merge branch deploy container image volume").split()


def ascii_ansi(rng, size):
    """Log-like ASCII with SGR colour: 16-colour levels, 256-colour and truecolour spans, bold, resets."""
    levels = [("\x1b[32mINFO\x1b[0m", 6), ("\x1b[33;1mWARN\x1b[0m", 2), ("\x1b[31;1mERROR\x1b[0m", 1),
              ("\x1b[36mDEBUG\x1b[0m", 3)]
    population = [lvl for lvl, weight in levels for _ in range(weight)]
    out, total, n = [], 0, 0
    while total < size:
        n += 1
        parts = [f"\x1b[90m2026-12-02T10:{n // 60000 % 60:02d}:{n // 1000 % 60:02d}.{n % 1000:03d}Z\x1b[0m",
                 rng.choice(population), f"\x1b[38;5;{rng.randrange(16, 232)}m[{rng.choice(WORDS)}]\x1b[0m"]
        for _ in range(rng.randrange(4, 22)):
            word = rng.choice(WORDS)
            roll = rng.random()
            if roll < 0.08:
                word = f"\x1b[38;2;{rng.randrange(256)};{rng.randrange(256)};{rng.randrange(256)}m{word}\x1b[39m"
            elif roll < 0.12:
                word = f"\x1b[1m{word}\x1b[22m"
            elif roll < 0.15:
                word = f"\x1b[4m{word}\x1b[24m"
            parts.append(word)
        line = " ".join(parts) + "\r\n"
        out.append(line)
        total += len(line)
    return "".join(out).encode("ascii")


def unicode_cjk(rng, size):
    """Dense wide text: CJK ideographs, kana, Hangul, emoji (some with VS16/ZWJ), combining marks, box drawing."""
    cjk = [chr(c) for c in range(0x4E00, 0x4E00 + 2000)]
    kana = [chr(c) for c in range(0x3041, 0x3097)] + [chr(c) for c in range(0x30A1, 0x30FB)]
    hangul = [chr(c) for c in range(0xAC00, 0xAC00 + 800)]
    emoji = ["\U0001F600", "\U0001F680", "\U0001F44D\U0001F3FD", "❤️", "\U0001F468‍\U0001F4BB",
             "\U0001F1F8\U0001F1EA", "✅", "\U0001F525"]
    combining = ["é", "ä", "ñ", "ộ"]
    box = list("─│┌┐└┘├┤┬┴┼═║╔╗╚╝")
    out, total = [], 0
    while total < size:
        cells, parts = 0, []
        while cells < 110:
            roll = rng.random()
            if roll < 0.55:
                parts.append(rng.choice(cjk)); cells += 2
            elif roll < 0.70:
                parts.append(rng.choice(kana)); cells += 2
            elif roll < 0.82:
                parts.append(rng.choice(hangul)); cells += 2
            elif roll < 0.88:
                parts.append(rng.choice(emoji)); cells += 2
            elif roll < 0.94:
                parts.append(rng.choice(combining)); cells += 1
            else:
                parts.append(rng.choice(box)); cells += 1
        line = "".join(parts) + "\r\n"
        data = line.encode("utf-8")
        out.append(data)
        total += len(data)
    return b"".join(out)


def scroll_plain(size):
    """Short plain lines: pure scrolling cost (the `yes`/build-log case)."""
    out, total, n = [], 0, 0
    while total < size:
        line = f"line {n:08d} the quick brown fox jumps over the lazy dog\r\n".encode("ascii")
        out.append(line)
        total += len(line)
        n += 1
    return b"".join(out)


def dense_cells(rng, size, cols, rows):
    """Full-screen redraws where every cell changes fg/bg (256-colour) and attributes: worst-case attribute churn."""
    attrs = ["1", "3", "4", "7", "22;23;24;27"]
    frames, total, f = [], 0, 0
    while total < size:
        buf = ["\x1b[H"]
        for r in range(rows):
            buf.append(f"\x1b[{r + 1};1H")
            for c in range(cols):
                buf.append(f"\x1b[38;5;{(r * cols + c + f) % 256};48;5;{(r + c * 3 + f) % 256};{attrs[(c + f) % 5]}m"
                           f"{chr(0x21 + (r + c + f) % 94)}")
        buf.append("\x1b[0m")
        frame = "".join(buf).encode("ascii")
        frames.append(frame)
        total += len(frame)
        f += 1
    return b"".join(frames)


def light_cells(size, cols, rows):
    """Full-screen redraws of plain characters, no attributes."""
    frames, total, f = [], 0, 0
    while total < size:
        buf = ["\x1b[H"]
        for r in range(rows):
            buf.append(f"\x1b[{r + 1};1H")
            buf.append("".join(chr(0x21 + (r + c + f) % 94) for c in range(cols)))
        frame = "".join(buf).encode("ascii")
        frames.append(frame)
        total += len(frame)
        f += 1
    return b"".join(frames)


def cursor_motion(rng, size, cols, rows):
    """Random absolute cursor moves each followed by a short write (TUI repaint pattern)."""
    out, total = [], 0
    while total < size:
        chunk = f"\x1b[{rng.randrange(1, rows + 1)};{rng.randrange(1, cols - 6)}H{rng.choice(WORDS)[:6]}".encode("ascii")
        out.append(chunk)
        total += len(chunk)
    return b"".join(out)


def scroll_region(size, rows):
    """Scrolling inside a bottom DECSTBM region (status-line TUIs, pagers): region scroll + reset at the end."""
    out = [f"\x1b[{rows // 4};{rows}r\x1b[{rows};1H".encode("ascii")]
    total, n = 0, 0
    while total < size:
        line = f"\r\nregion {n:08d} lorem ipsum dolor sit amet consectetur".encode("ascii")
        out.append(line)
        total += len(line)
        n += 1
    out.append(b"\x1b[r\x1b[H\x1b[2J")
    return b"".join(out)


def require_private_dir(path):
    """Create the output directory owner-only, or accept an existing one only when this user owns it, it is no symlink
    and no one else can write to it (a predictable /tmp path left by another account is refused)."""
    if not os.path.lexists(path):
        os.makedirs(path, mode=0o700)
    st = os.lstat(path)
    if os.path.islink(path) or not os.path.isdir(path) or st.st_uid != os.getuid() or st.st_mode & 0o022:
        sys.exit(f"{path} must be a directory owned by this user and writable by no one else")


def open_private(path, mode):
    """Open for writing without following a symlink planted at `path` (O_NOFOLLOW), owner-only for a new file."""
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
    return os.fdopen(fd, mode)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("out")
    parser.add_argument("--cols", type=int, default=120)
    parser.add_argument("--rows", type=int, default=40)
    parser.add_argument("--scale", type=float, default=1.0, help="multiply every size (smoke runs use 0.05)")
    args = parser.parse_args()
    require_private_dir(args.out)
    s = args.scale
    specs = {
        "ascii_ansi_50m.txt": lambda: ascii_ansi(random.Random(1), int(50 * MIB * s)),
        "unicode_cjk_20m.txt": lambda: unicode_cjk(random.Random(2), int(20 * MIB * s)),
        "vt_scroll_plain.txt": lambda: scroll_plain(int(20 * MIB * s)),
        "vt_dense_cells.txt": lambda: dense_cells(random.Random(3), int(20 * MIB * s), args.cols, args.rows),
        "vt_light_cells.txt": lambda: light_cells(int(20 * MIB * s), args.cols, args.rows),
        "vt_cursor_motion.txt": lambda: cursor_motion(random.Random(4), int(10 * MIB * s), args.cols, args.rows),
        "vt_scroll_region.txt": lambda: scroll_region(int(20 * MIB * s), args.rows),
        "lines_100k.txt": lambda: scroll_plain_lines(100_000),
    }
    manifest = {}
    for name, make in specs.items():
        data = make()
        with open_private(os.path.join(args.out, name), "wb") as handle:
            handle.write(data)
        manifest[name] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        print(f"{name}: {len(data)} bytes")
    with open_private(os.path.join(args.out, "manifest.json"), "w") as handle:
        json.dump({"cols": args.cols, "rows": args.rows, "scale": s, "files": manifest}, handle, indent=2)


def scroll_plain_lines(count):
    """Exactly `count` 100-column lines, for the scrollback-memory step."""
    body = "abcdefghij" * 9
    return "".join(f"{n:09d} {body}\r\n" for n in range(count)).encode("ascii")


if __name__ == "__main__":
    main()
