#!/usr/bin/env python3
"""Summarise one or more run_leaders.py result files into Markdown tables (stdout) and summary.json.

Usage: python3 -I scripts/perf/analyze.py [--versions APP=VER,...] OUT_JSON RESULTS.json [RESULTS.json ...]
App labels carry the versions the results record (run_leaders.py writes "versions"); --versions supplies them for older
results that predate that field. Without either, a label names no version.
Later files override earlier ones per app (so an extra ntilde-aot run can be merged in).

Render metrics are read from the harness's own layout, <results dir>/sessions/<app>-NN-metrics/render_metrics.jsonl.
When that is absent, as in the committed docs/perf/data/2026-12-leaders/, the per-app concatenation
<results dir>/<app>-render-metrics.jsonl is read instead.
"""
import json
import os
import statistics
import sys

ORDER = ["ntilde-aot", "ntilde-aot-direct", "ntilde", "ghostty", "iterm2"]
LABEL = {"ntilde-aot": "Ntilde (AOT)", "ntilde-aot-direct": "Ntilde AOT, mux off (diag.)", "ntilde": "Ntilde (JIT build)", "ghostty": "Ghostty", "iterm2": "iTerm2"}


def q(values, p):
    values = sorted(values)
    if not values:
        return float("nan")
    k = (len(values) - 1) * p
    lo, hi = int(k), min(int(k) + 1, len(values) - 1)
    return values[lo] + (values[hi] - values[lo]) * (k - lo)


def stats(values):
    return {"n": len(values), "median": q(values, 0.5), "p25": q(values, 0.25), "p75": q(values, 0.75),
            "p95": q(values, 0.95), "min": min(values) if values else None, "max": max(values) if values else None}


def fmt(s, digits=0):
    f = f"{{:.{digits}f}}"
    return f"{f.format(s['median'])} ({f.format(s['p25'])}–{f.format(s['p75'])})"


def load(paths, legacy_versions=None):
    """Merge result files. Each file's apps get the versions it records, or legacy_versions (--versions) for a file that
    predates that field; one app with two versions across the files is refused, as one label could not name both."""
    merged = {"coldstart": {}, "sessions": {}, "metrics": {}, "memory": {}, "latency": {}, "versions": {}}
    unversioned = set()
    workloads = None
    for path in paths:
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        # Results from different workload sets never share a row, and verified ones never share it with results of
        # unknown provenance (files that predate the field): those are analysed only among themselves.
        mine = data.get("workloads", "unknown")
        if workloads not in (None, mine):
            sys.exit(f"{path}: its workload set ({'unknown' if mine == 'unknown' else 'verified'}) differs from an earlier file's")
        workloads = mine
        present = {entry["app"] for kind in merged if kind != "versions" for entry in data.get(kind, [])}
        for app in sorted(present):
            version = data.get("versions", {}).get(app) or (legacy_versions or {}).get(app)
            if version is None:  # unversioned measurements must not end up under another file's version
                unversioned.add(app)
                if app in merged["versions"]:
                    sys.exit(f"{path}: {app} has no recorded version but another file has {merged['versions'][app]}; pass --versions")
                continue
            if app in unversioned:
                sys.exit(f"{path}: {app} {version} cannot share a label with an earlier unversioned file; pass --versions")
            if merged["versions"].get(app, version) != version:
                sys.exit(f"{path}: {app} {version} conflicts with {merged['versions'][app]} from an earlier file")
            merged["versions"][app] = version
        for kind in [k for k in merged if k != "versions"]:
            per_app = {}
            for entry in data.get(kind, []):
                entry["_base"] = os.path.dirname(os.path.abspath(path))
                per_app.setdefault(entry["app"], []).append(entry)
            merged[kind].update(per_app)
    return merged


# How long run_leaders.py captured each workload when a frames record predates termperf writing "captureMs".
CAPTURE_MS = {"flood": 10000, "paced": 8000}


def frame_stats(run, label):
    """Composited-frame intervals inside the payload window (go file -> payload end), cut at the end of the capture:
    a payload that outlasts the capture is analysed over the overlap only, and marked truncated."""
    payload_ms = run["payload"]["seconds"] * 1000
    capture_ms = run.get("captureMs", CAPTURE_MS[label])
    end_ms = min(payload_ms, capture_ms)
    times = [t for t in run["changedFrameMs"] if 100 <= t <= end_ms - 50]
    gaps = [b - a for a, b in zip(times, times[1:])]
    # Every app tops out at ~60 composited updates/s in this capture even on the 120 Hz panel, so a gap of
    # >= 24 ms is at least one skipped 60 Hz update and >= 50 ms a visible stall.
    # The quiet stretches at the window's edges (before the first update, after the last) are not intervals between
    # updates, but a terminal that stops updating mid-payload shows up only there, so they are reported too.
    edges = [times[0] - 100, end_ms - 50 - times[-1]] if times else [max(end_ms - 150, 0)]
    return {"updatesPerSec": len(times) / max((end_ms - 150) / 1000, 1e-9), "gaps": gaps, "edgeQuietMs": max(edges),
            "skipShare": sum(g >= 24 for g in gaps) / len(gaps) if gaps else float("nan"),
            "stallShare": sum(g >= 50 for g in gaps) / len(gaps) if gaps else float("nan"),
            "maxGap": max(gaps) if gaps else float("nan"), "truncated": payload_ms > capture_ms}


# The shortest analysis window that can show a missed update: at ~60 updates/s, 100 ms should hold about six.
MIN_WINDOW_MS = 100


def usable_ms(run, label):
    """Length of frame_stats' analysis window: the payload (cut at the capture's end) minus its first 100 / last 50 ms."""
    return min(run["payload"]["seconds"] * 1000, run.get("captureMs", CAPTURE_MS[label])) - 150


def too_short_reason(runs, label="flood"):
    """Why a workload has no gaps to analyse. frame_stats keeps the payload window (cut at the capture's end) minus its
    first 100 ms and last 50 ms. When that window is empty, the payload was too short; when it is not, the screen simply
    did not update twice inside it, which is a finding (a frozen display), not a short payload."""
    usable = max(min(run["payload"]["seconds"] * 1000, run.get("captureMs", CAPTURE_MS[label])) - 150 for run in runs)
    if 0 < usable < MIN_WINDOW_MS:
        return f"analysis window only {usable:.0f} ms: too short to tell a missed update"
    if usable > 0:
        inside = max(sum(1 for t in run["changedFrameMs"]
                         if 100 <= t <= min(run["payload"]["seconds"] * 1000, run.get("captureMs", CAPTURE_MS[label])) - 50)
                     for run in runs)
        return f"{inside} screen update(s) inside the {usable:.0f} ms analysis window: the display did not keep updating"
    longest = max(run["payload"]["seconds"] * 1000 for run in runs)
    updates = max(sum(1 for t in run["changedFrameMs"] if t <= run["payload"]["seconds"] * 1000) for run in runs)
    if updates >= 2:
        return (f"payload too short for the analysis window (at most {longest:.0f} ms, {updates} screen updates; "
                "the first 100 ms and last 50 ms are excluded)")
    return "fewer than two screen updates during the payload"


def same_file(a, b):
    """By file identity, not path text: a case-insensitive volume or a hard link can make two paths one file."""
    return os.path.realpath(a) == os.path.realpath(b) or (os.path.exists(a) and os.path.exists(b) and os.path.samefile(a, b))


def refuse_input(out_json, inputs):
    """Stop before anything is read further or written when the output is one of the inputs (results or metrics)."""
    if any(same_file(out_json, path) for path in inputs):
        sys.exit(f"{out_json} is also an input; refusing to overwrite results")


def main():
    argv = sys.argv[1:]
    versions = {}
    if argv[:1] == ["--versions"]:
        versions = dict(item.split("=", 1) for item in argv[1].split(",") if item)
        argv = argv[2:]
    if len(argv) < 2:  # "analyze.py results.json" would otherwise write {} over the results
        sys.exit("usage: analyze.py [--versions APP=VER,...] OUT_JSON RESULTS.json [RESULTS.json ...]")
    out_json, paths = argv[0], argv[1:]
    refuse_input(out_json, paths)
    data = load(paths, versions)
    for app, version in data["versions"].items():
        if app in LABEL and version:
            LABEL[app] = f"{LABEL[app]} {version}"
    apps = [a for a in ORDER if any(a in data[kind] for kind in ("sessions", "coldstart", "memory", "metrics", "latency"))]
    summary = {}
    lines = []

    # Throughput
    files = []
    for app in apps:
        for s in data["sessions"].get(app, []):
            for r in s.get("throughput", []):
                if r["file"] not in files:
                    files.append(r["file"])
    lines.append("### Throughput (MB/s, median (IQR); higher is better)\n")
    lines.append("| Workload | " + " | ".join(LABEL[a] for a in apps) + " |")
    lines.append("|---|" + "---|" * len(apps))
    for f in files:
        row = [f]
        for app in apps:
            rates = [r["bytes"] / r["seconds"] / 1e6 for s in data["sessions"].get(app, []) for r in s.get("throughput", []) if r["file"] == f]
            st = stats(rates) if rates else None
            summary.setdefault(app, {}).setdefault("throughput", {})[f] = {**st, "raw": rates} if st else None
            row.append(fmt(st, 1) if st else "–")
        lines.append("| " + " | ".join(row) + " |")

    # Latency
    lines.append("\n### Key-to-screen latency (ms; injection → composited frame)\n")
    lines.append("| App | samples | median | p25–p75 | p95 | max | missed |")
    lines.append("|---|---|---|---|---|---|---|")
    for app in apps:
        ms = [x["ms"] for s in data["sessions"].get(app, []) for x in s.get("latency", {}).get("samples", [])]
        missed = sum(s.get("latency", {}).get("missed", 0) for s in data["sessions"].get(app, []))
        if not ms:
            if missed:  # every key missed: show it, never drop the app
                summary.setdefault(app, {})["latency"] = {"n": 0, "missed": missed}
                lines.append(f"| {LABEL[app]} | 0 | – | – | – | – | {missed} |")
            continue
        st = stats(ms)
        summary.setdefault(app, {})["latency"] = {**st, "missed": missed}
        lines.append(f"| {LABEL[app]} | {st['n']} | {st['median']:.1f} | {st['p25']:.1f}–{st['p75']:.1f} | {st['p95']:.1f} | {st['max']:.1f} | {missed} |")

    # Latency phase (fresh launch per session; origin taken after the focus check, right before the key-down)
    if data["latency"]:
        lines.append("\n### Key-to-screen latency, latency phase (ms; origin right before the key-down is posted)\n")
        lines.append("| App | samples | median | p25–p75 | p95 | max | missed | same keys, old origin: median | samples with a changed frame during the check |")
        lines.append("|---|---|---|---|---|---|---|---|---|")
        for app in apps:
            runs = [s for s in data["latency"].get(app, []) if "latency" in s]
            samples = [x for s in runs for x in s["latency"]["samples"]]
            if not samples:
                missed = sum(s["latency"].get("missed", 0) for s in runs)
                if missed:  # every key missed: show it, never drop the app
                    summary.setdefault(app, {})["latencyPhase"] = {"n": 0, "missed": missed, "sessions": len(runs)}
                    lines.append(f"| {LABEL[app]} | 0 | – | – | – | – | {missed} | – | – |")
                continue
            st = stats([x["ms"] for x in samples])
            old = [x["oldMs"] for x in samples if "oldMs" in x]
            in_check = sum(1 for x in samples if x.get("framesInCheck", 0) > 0)
            check = [x["checkMs"] for x in samples if "checkMs" in x]
            missed = sum(s["latency"].get("missed", 0) for s in runs)
            summary.setdefault(app, {})["latencyPhase"] = {**st, "missed": missed, "oldOrigin": stats(old) if old else None,
                                                            "checkMs": stats(check) if check else None,
                                                            "samplesWithFrameInCheck": in_check, "sessions": len(runs)}
            old_cell = f"{statistics.median(old):.1f}" if old else "–"
            lines.append(f"| {LABEL[app]} | {st['n']} | {st['median']:.1f} | {st['p25']:.1f}–{st['p75']:.1f} | {st['p95']:.1f} | "
                         f"{st['max']:.1f} | {missed} | {old_cell} | {in_check} |")

    # Cold start
    lines.append("\n### Cold start (ms from exec to first output visible)\n")
    lines.append("| App | marker seen / launches | marker on screen: median (IQR), seen launches only | min–max | shell started: median |")
    lines.append("|---|---|---|---|---|")
    for app in apps:
        attempted = data["coldstart"].get(app, [])
        runs = [r for r in attempted if r.get("markerMs") is not None]
        if not attempted:
            continue
        if not runs:  # every launch timed out before the marker: say so rather than dropping the app
            shell = [r["shellStartedMs"] for r in attempted if r.get("shellStartedMs") is not None]
            summary.setdefault(app, {})["coldstart"] = {"n": 0, "attempted": len(attempted),
                                                        "shellMedian": statistics.median(shell) if shell else None}
            lines.append(f"| {LABEL[app]} | 0 / {len(attempted)} | – | – | {f'{statistics.median(shell):.0f}' if shell else '–'} |")
            continue
        st = stats([r["markerMs"] for r in runs])
        # The shell's own start is independent of whether the marker was seen: taken from every attempt that has it.
        shell = [r["shellStartedMs"] for r in attempted if r.get("shellStartedMs") is not None]
        summary.setdefault(app, {})["coldstart"] = {**st, "shellMedian": statistics.median(shell) if shell else None,
                                                     "raw": [r["markerMs"] for r in runs], "attempted": len(attempted)}
        shell_cell = f"{statistics.median(shell):.0f}" if shell else "–"
        lines.append(f"| {LABEL[app]} | {st['n']} / {len(attempted)} | {fmt(st)} | {st['min']:.0f}–{st['max']:.0f} | {shell_cell} |")

    # Memory
    lines.append("\n### Memory during the main session (MB, physical footprint incl. pty-host helper; median over sessions (min–max))\n")
    lines.append("| App | after start | after 100k lines | end of session (+3 tabs, after the session's output) | extra tabs opened | output before the end reading (median) |")
    lines.append("|---|---|---|---|---|")
    for app in apps:
        sess = [s for s in data["sessions"].get(app, []) if "memIdle" in s]
        if not sess:
            continue
        cells = []
        for key in ("memIdle", "mem100k", "memTabs"):
            vals = [s[key]["totalFootprintMB"] for s in sess if key in s]
            summary.setdefault(app, {})[key] = {"values": vals,
                                                "rss": [s[key]["totalRssMB"] for s in sess if key in s]}
            cells.append(f"{statistics.median(vals):.0f} ({min(vals):.0f}–{max(vals):.0f})" if vals else "–")
        tabs = [s["memTabs"].get("extraTabs") for s in sess if "memTabs" in s]
        # The volume comes from the session's own byte counts (throughput runs plus pacing payloads), not a fixed
        # label, so a smoke run or one with fewer repetitions is not shown as the full benchmark.
        volume = [sum(r["bytes"] for r in s.get("throughput", [])) + sum(f["payload"].get("bytes", 0) for f in s.get("frames", {}).values())
                  for s in sess if "memTabs" in s]
        volume_cell = f"{statistics.median(volume) / 1e9:.2f} GB" if volume else "–"
        lines.append(f"| {LABEL[app]} | " + " | ".join(cells) + f" | {tabs} | {volume_cell} |")

    # Clean memory phase (fresh launch per state set)
    if data["memory"]:
        lines.append("\n### Memory, clean states (MB, physical footprint incl. pty-host helper; median (min–max) of fresh launches)\n")
        lines.append("| App | idle | 4 tabs, no output | after 200 MB of output in one tab, then a scrollback clear |")
        lines.append("|---|---|---|---|")
        for app in apps:
            sess = [s for s in data["memory"].get(app, []) if "idle" in s]
            if not sess:
                continue
            cells = []
            for key in ("idle", "tabs4", "after200MB"):
                vals = [s[key]["totalFootprintMB"] for s in sess if key in s]
                summary.setdefault(app, {}).setdefault("memoryClean", {})[key] = vals
                cells.append(f"{statistics.median(vals):.0f} ({min(vals):.0f}–{max(vals):.0f})" if vals else "–")
            lines.append(f"| {LABEL[app]} | " + " | ".join(cells) + " |")

    # Frame pacing (screen capture)
    lines.append("\n### Frame pacing under output (screen capture of the window; the display's maximum refresh rate per row)\n")
    lines.append("| App | workload | display max Hz | screen updates/s (median) | interval median / p95 (ms) | gaps ≥ 24 ms | gaps ≥ 50 ms | worst gap (ms) | longest quiet at the window's edges (ms) |")
    lines.append("|---|---|---|---|---|---|---|---|---|")
    for app in apps:
        for label in ("paced", "flood"):
            captured = [s["frames"][label] for s in data["sessions"].get(app, []) if label in s.get("frames", {})]
            if not captured:
                continue
            # A run whose analysis window is shorter than MIN_WINDOW_MS cannot show a missed update: its few intervals
            # would still move the pooled rates, so only runs with a full window are pooled.
            runs_here = [run for run in captured if usable_ms(run, label) >= MIN_WINDOW_MS]
            fs = [frame_stats(run, label) for run in runs_here]
            gaps = [g for f in fs for g in f["gaps"]]
            short = len(captured) - len(runs_here)
            rates = sorted({r.get("refreshHz") for r in runs_here or captured if r.get("refreshHz")})
            hz = "/".join(f"{r:g}" for r in rates) + (" (mixed)" if len(rates) > 1 else "") if rates else "?"
            if not gaps:
                reason = too_short_reason(runs_here or captured, label)
                # Kept in the JSON too, with the interval statistics unavailable (null): a workload that froze in every
                # session (or was too short in all of them) must not look like one that was never run.
                frozen = sum(1 for f in fs if not f["gaps"])
                summary.setdefault(app, {}).setdefault("frames", {})[label] = {
                    "updatesPerSec": statistics.median(f["updatesPerSec"] for f in fs) if fs else None,
                    "gapMedian": None, "gapP95": None, "skipShare": None, "stallShare": None, "worst": None, "nGaps": 0,
                    "frozenSessions": frozen, "shortSessions": short,
                    "truncatedSessions": sum(f["truncated"] for f in fs), "refreshHz": rates,
                    "windowMs": max(0.0, max(usable_ms(run, label) for run in captured)), "reason": reason}
                lines.append(f"| {LABEL[app]} | {label} | {hz} | {reason} | | | | | |")
                continue
            ups = statistics.median(f["updatesPerSec"] for f in fs)
            skip = sum(g >= 24 for g in gaps) / len(gaps) if gaps else float("nan")
            stall = sum(g >= 50 for g in gaps) / len(gaps) if gaps else float("nan")
            worst = max(gaps)  # per-session maxGap is NaN for a session with no gaps; never let NaN reach the JSON
            summary.setdefault(app, {}).setdefault("frames", {})[label] = {"updatesPerSec": ups, "gapMedian": q(gaps, 0.5),
                                                                            "gapP95": q(gaps, 0.95), "skipShare": skip,
                                                                            "stallShare": stall, "worst": worst, "nGaps": len(gaps)}
            edge = max(f["edgeQuietMs"] for f in fs)
            truncated = sum(f["truncated"] for f in fs)
            frozen = sum(1 for f, run in zip(fs, runs_here) if not f["gaps"] and usable_ms(run, label) >= MIN_WINDOW_MS)
            summary[app]["frames"][label]["frozenSessions"] = frozen
            summary[app]["frames"][label]["truncatedSessions"] = truncated
            shown = label + (f" (capture shorter than the payload in {truncated} session(s); overlap only)" if truncated else "")
            shown += f" ({frozen} session(s) froze: under two updates in the analysis window)" if frozen else ""
            shown += f" ({short} session(s) left out: analysis window under {MIN_WINDOW_MS} ms)" if short else ""
            summary[app]["frames"][label]["shortSessions"] = short
            summary[app]["frames"][label]["refreshHz"] = rates
            lines.append(f"| {LABEL[app]} | {shown} | {hz} | {ups:.0f} | {q(gaps, 0.5):.1f} / {q(gaps, 0.95):.1f} | {skip * 100:.1f}% | {stall * 100:.1f}% | {worst:.0f} | {edge:.0f} |")

    # Ntilde render metrics
    for app in [a for a in apps if a.startswith("ntilde")]:
        ft, sources = [], []
        runs = [s for s in data["metrics"].get(app, []) if "error" not in s]
        for s in runs:
            path = os.path.join(s["_base"], "sessions", f"{app}-{s['index']:02d}-metrics", "render_metrics.jsonl")
            if os.path.exists(path):
                refuse_input(out_json, [path])
                with open(path, encoding="utf-8") as f:
                    ft += [json.loads(l)["FrameTimeMs"] for l in f if l.strip()]
                sources.append(path)
        if not sources:  # the committed, flattened layout: one file per app beside the results
            for base in sorted({s["_base"] for s in runs}):
                path = os.path.join(base, f"{app}-render-metrics.jsonl")
                if os.path.exists(path):
                    refuse_input(out_json, [path])
                    with open(path, encoding="utf-8") as f:
                        ft += [json.loads(l)["FrameTimeMs"] for l in f if l.strip()]
                    sources.append(os.path.basename(path))
        if ft:
            st = stats(ft)
            summary.setdefault(app, {})["renderFrameTimeMs"] = {**st, "over8ms": sum(t > 8.33 for t in ft) / len(ft),
                                                                "over16ms": sum(t > 16.7 for t in ft) / len(ft)}
            source = f", from {', '.join(sources)}" if all(os.sep not in x for x in sources) else ""
            lines.append(f"\n{LABEL[app]} render metrics (FrameTimeMs, {st['n']} frames over the whole metrics session, startup included{source}): "
                         f"median {st['median']:.2f}, p95 {st['p95']:.2f}, max {st['max']:.1f} ms; "
                         f"{summary[app]['renderFrameTimeMs']['over8ms'] * 100:.1f}% over 8.3 ms, "
                         f"{summary[app]['renderFrameTimeMs']['over16ms'] * 100:.1f}% over 16.7 ms")

    # Failed sessions: a partial collection must not read as a complete one.
    failures = [(kind, app, entry.get("index"), entry["error"]) for kind, per_app in data.items() if kind != "versions"
                for app, entries in per_app.items() for entry in entries if "error" in entry]
    if failures:
        lines.append("\n### Failed sessions (not in any table above)\n")
        lines.append("| Phase | App | session | error |")
        lines.append("|---|---|---|---|")
        for kind, app, index, error in failures:
            summary.setdefault(app, {}).setdefault("failures", []).append({"phase": kind, "index": index, "error": error})
            lines.append(f"| {kind} | {LABEL.get(app, app)} | {index} | {error[:160].replace('|', '/')} |")

    with open(out_json, "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=1)
    # The tables hold non-ASCII (→, –, ≥): write UTF-8 whatever the console's code page (Windows CP1252, ASCII locales).
    text = "\n".join(lines) + "\n"
    if hasattr(sys.stdout, "buffer"):
        sys.stdout.flush()
        sys.stdout.buffer.write(text.encode("utf-8"))
        sys.stdout.buffer.flush()
    else:
        sys.stdout.write(text)


if __name__ == "__main__":
    main()
