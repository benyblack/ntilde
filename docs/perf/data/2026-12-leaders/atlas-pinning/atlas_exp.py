#!/usr/bin/env python3
"""Atlas-pinning experiment: one fresh Ntilde AOT launch per (variant, workload); cat once, read footprint, idle 30 s, read again.
Run under scripts/perf/with-desktop-lock.mjs. Usage: atlas_exp.py <repo> <aot exe> <work dir> <out dir> variant[,variant] workload[,workload]
Needs: an AOT publish with instrumentation.patch applied; the compiled termperf (scripts/perf/termperf.swift) next to
this script; EXP_PURGE_PROBE=1 adds forced frames, a GPU memory dump and PurgeUnlockedResources after the 30 s reading."""
import json, os, re, subprocess, sys, time

repo, exe, work, out = sys.argv[1:5]
variants = sys.argv[5].split(",")
workloads = sys.argv[6].split(",")
sys.path.insert(0, os.path.join(repo, "scripts", "perf"))
import run_leaders as rl  # noqa: E402

VARIANT_ENV = {
    "baseline": {},
    "norowpics": {"NTILDE_EXP_NO_ROWPICTURES": "1"},
    "evictstale": {"NTILDE_EXP_EVICT_STALE": "1"},
    "gpu64": {"NTILDE_EXP_GPU_LIMIT_MB": "64"},
    "evict+gpu64": {"NTILDE_EXP_EVICT_STALE": "1", "NTILDE_EXP_GPU_LIMIT_MB": "64"},
    "norowpics+gpu64": {"NTILDE_EXP_NO_ROWPICTURES": "1", "NTILDE_EXP_GPU_LIMIT_MB": "64"},
}

os.makedirs(out, exist_ok=True)
h = rl.Harness(os.path.abspath(out), os.path.join(os.path.dirname(os.path.abspath(__file__)), "termperf"), work, exe, exe)


def peak(pid):
    r = subprocess.run(["footprint", "-p", str(pid)], capture_output=True, text=True).stdout
    m = re.search(r"Footprint \(peak\):?\s*([\d.]+)\s*(KB|MB|GB)", r, re.I) or re.search(r"peak[^\d]*([\d.]+)\s*(KB|MB|GB)", r, re.I)
    if not m:
        return None
    return float(m.group(1)) * {"KB": 1 / 1024, "MB": 1, "GB": 1024}[m.group(2).upper()]


results = []
for workload in workloads:
    for variant in variants:
        name = "ntilde-aot"
        ctrl = os.path.join(out, f"{variant}-{workload}")
        os.makedirs(ctrl)
        stats = os.path.join(ctrl, "atlas_stats.jsonl")
        extra = {"NTILDE_EXP_ATLAS_STATS": stats, **VARIANT_ENV[variant]}
        pid = h.launch(name, ctrl, extra)
        state = {"n": 0}
        res = {"variant": variant, "workload": workload, "pid": pid}
        try:
            h.wait_file(os.path.join(ctrl, "job-ready"), 60)
            with open(os.path.join(ctrl, "job-ready")) as f:
                tty = json.load(f)["tty"]
            time.sleep(1.5)
            h.tp("fit", pid, tty, rl.COLS, rl.ROWS, *rl.PLACE, check=False)
            size = h.command(ctrl, state, {"op": "size", "cols": rl.COLS, "rows": rl.ROWS, "timeout": 10})
            res["grid"] = [size["cols"], size["rows"]]
            time.sleep(5)
            res["idle"] = h.memory(name, pid)
            cat = h.command(ctrl, state, {"op": "cat", "file": os.path.join(work, workload + ".txt")}, timeout=900)
            res["catSeconds"] = cat["seconds"]
            time.sleep(1)
            res["afterCat"] = h.memory(name, pid)
            res["peakMB"] = peak(pid)
            time.sleep(30)
            res["after30s"] = h.memory(name, pid)
            with open(os.path.join(ctrl, "footprint-after30s.txt"), "w") as f:
                f.write(subprocess.run(["footprint", "-p", str(pid)], capture_output=True, text=True).stdout)
            if os.environ.get("EXP_PURGE_PROBE"):
                open(stats + ".dump", "w").close()
                open(stats + ".purge", "w").close()
                h.command(ctrl, state, {"op": "cat", "file": os.path.join(work, "tiny.txt")}, timeout=60)
                time.sleep(3)
                res["afterPurge"] = h.memory(name, pid)
                rl.log(f"{variant}/{workload}: after PurgeUnlockedResources {res['afterPurge']['readings'][-1]['footprintMB']:.0f} MB, "
                       f"dump present {os.path.exists(stats + '.gpudump.txt')}")
            app = lambda k: res[k]["readings"][-1]["footprintMB"]
            rl.log(f"{variant}/{workload}: app footprint idle {app('idle'):.0f} MB, after cat {app('afterCat'):.0f} MB, "
                   f"+30 s {app('after30s'):.0f} MB, peak {res['peakMB']}, cat {cat['seconds']:.2f} s")
            if os.path.exists(stats):
                with open(stats) as f:
                    lines = f.read().splitlines()
                res["lastStats"] = json.loads(lines[-1]) if lines else None
                rl.log(f"  stats: {lines[-1] if lines else 'none'}")
        except Exception as e:
            res["error"] = repr(e)
            rl.log(f"{variant}/{workload}: FAILED {e!r}")
        finally:
            try:
                h.command(ctrl, state, {"op": "exit"})
            except Exception:
                pass
            h.quit(name, pid, ctrl)
        results.append(res)
        with open(os.path.join(out, "results.json"), "w") as f:
            json.dump(results, f, indent=1)
rl.log("done")
