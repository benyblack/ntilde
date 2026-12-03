#!/usr/bin/env python3
"""Self-checks for the perf harness helpers that need no desktop: python3 -I scripts/perf/test_perf_helpers.py"""
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import analyze  # noqa: E402
import run_leaders as rl  # noqa: E402

EXE = "/tmp/build/Ntilde"


class DaemonIdentity(unittest.TestCase):
    start_epoch = 1_796_309_078.0
    ticks = int(start_epoch * 1e7) + rl.DOTNET_EPOCH_TICKS

    def test_the_described_daemon_matches(self):
        self.assertTrue(rl.is_described_daemon(1, EXE, self.ticks, command=f"{EXE} mux serve", start_epoch=self.start_epoch))

    def test_a_recycled_pid_running_another_daemon_of_the_same_build_does_not(self):
        self.assertFalse(rl.is_described_daemon(1, EXE, self.ticks, command=f"{EXE} mux serve", start_epoch=self.start_epoch + 30))

    def test_another_program_or_verb_does_not(self):
        for command in (f"{EXE}", f"{EXE} mux kill-server", f"python3 x.py {EXE} mux serve", f"{EXE}2 mux serve"):
            self.assertFalse(rl.is_described_daemon(1, EXE, self.ticks, command=command, start_epoch=self.start_epoch), command)


class CleanupAcknowledgement(unittest.TestCase):
    def write(self, text):
        handle = tempfile.NamedTemporaryFile("w", delete=False, suffix=".pids")
        handle.write(text)
        handle.close()
        self.addCleanup(os.unlink, handle.name)
        return handle.name

    def test_complete_when_every_pid_exited_and_no_launched_executable_runs(self):
        path = self.write(f"launch {EXE}\n100\n")
        self.assertTrue(rl.cleanup_is_complete(path, lambda pid: False, lambda: [(5, f"python3 run.py {EXE}")]))

    def test_incomplete_while_a_pid_lives_or_the_executable_runs(self):
        path = self.write(f"launch {EXE}\n100\n")
        self.assertFalse(rl.cleanup_is_complete(path, lambda pid: pid == 100, lambda: []))
        self.assertFalse(rl.cleanup_is_complete(path, lambda pid: False, lambda: [(7, f"{EXE} mux serve")]))


class MemoryReadings(unittest.TestCase):
    def harness(self, footprints):
        h = rl.Harness.__new__(rl.Harness)
        values = iter(footprints)
        h.footprint = lambda pid: next(values)
        h.rss = lambda pid: 10.0
        h.helper_pids = lambda name, pid: []
        return h

    def test_a_failed_footprint_is_retried_never_counted_as_zero(self):
        h = self.harness([None, 200.0, 210.0, 220.0])
        rl.time.sleep, sleep = (lambda s: None), rl.time.sleep
        try:
            result = h.memory("ghostty", 1)
        finally:
            rl.time.sleep = sleep
        self.assertEqual([r["totalFootprintMB"] for r in result["readings"]], [200.0, 210.0, 220.0])

    def test_no_valid_reading_fails_the_measurement(self):
        h = self.harness([None] * 9)
        rl.time.sleep, sleep = (lambda s: None), rl.time.sleep
        try:
            with self.assertRaises(RuntimeError):
                h.memory("ghostty", 1)
        finally:
            rl.time.sleep = sleep


class Analyze(unittest.TestCase):
    def run_analyze(self, data):
        with tempfile.TemporaryDirectory() as d:
            results, summary = os.path.join(d, "results.json"), os.path.join(d, "summary.json")
            with open(results, "w") as f:
                json.dump(data, f)
            argv, stdout = sys.argv, sys.stdout
            sys.argv = ["analyze.py", summary, results]
            sys.stdout = open(os.devnull, "w")
            try:
                analyze.main()
            finally:
                sys.stdout.close()
                sys.argv, sys.stdout = argv, stdout
            with open(summary) as f:
                return f.read()

    def test_memory_only_input_is_summarised(self):
        reading = {"totalFootprintMB": 100.0, "totalRssMB": 50.0}
        text = self.run_analyze({"memory": [{"app": "ghostty", "index": 0, "idle": reading, "tabs4": reading, "after200MB": reading}]})
        self.assertIn("memoryClean", text)

    def test_a_session_without_gaps_never_puts_nan_in_the_summary(self):
        frames = lambda times: {"payload": {"seconds": 2.0}, "changedFrameMs": times}
        sessions = [{"app": "ghostty", "index": 0, "frames": {"paced": frames([500])}},
                    {"app": "ghostty", "index": 1, "frames": {"paced": frames([200, 220, 260])}}]
        text = self.run_analyze({"sessions": sessions})
        self.assertNotIn("NaN", text)
        self.assertEqual(json.loads(text)["ghostty"]["frames"]["paced"]["worst"], 40)


if __name__ == "__main__":
    unittest.main()
