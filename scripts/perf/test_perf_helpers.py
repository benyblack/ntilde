#!/usr/bin/env python3
"""Self-checks for the perf harness helpers that need no desktop: python3 -I scripts/perf/test_perf_helpers.py"""
import io
import json
import os
import shutil
import sys
import time
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import analyze  # noqa: E402
import gen_workloads  # noqa: E402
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


@unittest.skipUnless(os.name == "posix" and shutil.which("ps"), "needs ps")
class LaunchedAppIdentity(unittest.TestCase):
    """is_our_app against a real process (this one): a pid is ours only while it runs the recorded executable and
    started inside the recorded window, so a recycled pid is never quit or signalled."""

    def setUp(self):
        self.h = rl.Harness.__new__(rl.Harness)
        self.h.identity = {}
        command = rl.subprocess.run(["ps", "-ww", "-o", "command=", "-p", str(os.getpid())], capture_output=True, text=True).stdout
        self.exe = command.split()[0]
        self.start = rl.process_start_epoch(os.getpid())

    def test_the_recorded_process_is_ours(self):
        self.h.remember_app(os.getpid(), self.exe, self.start, self.start)
        self.assertTrue(self.h.is_our_app(os.getpid()))

    def test_a_pid_that_started_outside_the_launch_window_is_not(self):
        self.h.remember_app(os.getpid(), self.exe, self.start - 600, self.start - 300)
        self.assertFalse(self.h.is_our_app(os.getpid()))

    def test_a_pid_running_another_executable_or_never_recorded_is_not(self):
        self.h.remember_app(os.getpid(), "/Applications/iTerm.app/Contents/MacOS/iTerm2", self.start, self.start)
        self.assertFalse(self.h.is_our_app(os.getpid()))
        self.assertFalse(self.h.is_our_app(1))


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

    def test_a_recorded_pid_now_reused_by_another_process_does_not_keep_the_lease(self):
        path = self.write("100 1796309078\n")
        reused = lambda pid, start, alive: alive(pid) and start == 1796309999  # the live 100 started at another time
        self.assertTrue(rl.cleanup_is_complete(path, lambda pid: True, lambda: [], same=reused))
        same = lambda pid, start, alive: alive(pid) and start == 1796309078
        self.assertFalse(rl.cleanup_is_complete(path, lambda pid: True, lambda: [], same=same))

    def test_a_helper_newer_than_the_pre_launch_baseline_keeps_it_incomplete(self):
        path = self.write("helpers iTermServer- 40,41\nlaunch /Applications/iTerm.app/Contents/MacOS/iTerm2\n")
        users = lambda: [(40, "/Applications/iTerm.app/Contents/MacOS/iTermServer-3.7.9"), (41, "iTermServer-3.7.9")]  # noqa: E731
        self.assertTrue(rl.cleanup_is_complete(path, lambda pid: False, lambda: [], programs=users))
        ours = lambda: users() + [(77, "/Applications/iTerm.app/Contents/MacOS/iTermServer-3.7.9")]  # noqa: E731
        self.assertFalse(rl.cleanup_is_complete(path, lambda pid: False, lambda: [], programs=ours))
        mentions = lambda: users() + [(78, "/usr/bin/grep")]  # an argument naming iTermServer- is not a helper  # noqa: E731
        self.assertTrue(rl.cleanup_is_complete(path, lambda pid: False, lambda: [], programs=mentions))

    def test_a_live_pid_whose_start_time_cannot_be_read_still_counts_as_running(self):
        self.assertTrue(rl.same_process(100, 1796309078, lambda pid: True, start_of=lambda pid: None))
        self.assertFalse(rl.same_process(100, 1796309078, lambda pid: True, start_of=lambda pid: 1796309999))
        self.assertTrue(rl.same_process(100, 1796309078, lambda pid: True, start_of=lambda pid: 1796309079))

    def test_the_record_parses_pids_with_and_without_start_tokens(self):
        pids, exes, helpers = rl.parse_launch_record(f"launch {EXE}\n100 1796309078\n101\nhelpers iTermServer- -\n1\n")
        self.assertEqual(pids, [(100, 1796309078.0), (101, None)])
        self.assertEqual(exes, [EXE])
        self.assertEqual(helpers, [("iTermServer-", set())])


@unittest.skipUnless(os.name == "posix", "needs POSIX permissions")
class OutputDirectory(unittest.TestCase):
    def test_an_output_directory_others_can_write_is_refused(self):
        with tempfile.TemporaryDirectory() as d:
            os.chmod(d, 0o777)
            with self.assertRaises(SystemExit):
                rl.require_private_dir(d)
            os.chmod(d, 0o755)  # readable by others: they could enter the control directories
            with self.assertRaises(SystemExit):
                rl.require_private_dir(d)
            os.chmod(d, 0o700)
            rl.require_private_dir(d)
            fresh = os.path.join(d, "new")
            rl.require_private_dir(fresh)
            self.assertEqual(os.stat(fresh).st_mode & 0o777, 0o700)

    def test_the_shell_setup_lives_outside_the_output_directory(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness(out, "termperf", "work", EXE, EXE)
            self.addCleanup(rl.shutil.rmtree, h.private, True)
            self.assertFalse(h.zdot.startswith(out))
            self.assertEqual(os.stat(h.private).st_mode & 0o777, 0o700)


@unittest.skipUnless(os.name == "posix", "needs POSIX permissions and O_NOFOLLOW")
class WorkloadDirectory(unittest.TestCase):
    def test_a_planted_symlink_is_never_followed(self):
        with tempfile.TemporaryDirectory() as d:
            target, link = os.path.join(d, "victim"), os.path.join(d, "ascii_ansi_50m.txt")
            with open(target, "w") as f:
                f.write("keep")
            os.symlink(target, link)
            with self.assertRaises(OSError):
                gen_workloads.open_private(link, "wb")
            with open(target) as f:
                self.assertEqual(f.read(), "keep")

    def test_a_shared_directory_is_refused(self):
        with tempfile.TemporaryDirectory() as d:
            os.chmod(d, 0o777)
            with self.assertRaises(SystemExit):
                gen_workloads.require_private_dir(d)
            os.chmod(d, 0o700)


class MemoryPhaseScale(unittest.TestCase):
    def test_a_scaled_down_workload_set_is_refused_before_any_launch(self):
        with tempfile.TemporaryDirectory() as d:
            with open(os.path.join(d, "manifest.json"), "w") as f:
                json.dump({"scale": 0.05}, f)
            h = rl.Harness.__new__(rl.Harness)
            h.work, h.out = d, d
            h.launch = lambda *a, **k: self.fail("launched")
            with self.assertRaises(RuntimeError):
                h.memory_session("ghostty", 0)


class ResumeAndAppData(unittest.TestCase):
    def test_a_run_that_would_reuse_a_session_directory_is_refused(self):
        with tempfile.TemporaryDirectory() as out:
            os.makedirs(os.path.join(out, "sessions", "ghostty-00"))
            os.makedirs(os.path.join(out, "sessions", "ghostty-00-metrics"))
            self.assertEqual(rl.already_collected(out, ["ghostty"], ["sessions"]), [os.path.join("sessions", "ghostty-00")])
            self.assertEqual(rl.already_collected(out, ["iterm2"], ["sessions", "latency"]), [])
            os.makedirs(os.path.join(out, "coldstart", "ntilde-aot-01"))
            self.assertEqual(rl.already_collected(out, ["ntilde"], ["coldstart"]), [])  # another variant's directory

    def test_app_data_roots_live_in_the_private_directory(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness(out, "termperf", "work", EXE, EXE)
            self.addCleanup(rl.shutil.rmtree, h.private, True)
            self.assertTrue(all(root.startswith(h.private) for root in h.ntilde_appdata.values()))
            self.assertEqual(os.listdir(out), [])


class InheritedEnvironment(unittest.TestCase):
    def test_no_ntilde_variable_leaks_in_from_the_caller(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness(out, "termperf", "work", EXE, EXE)
            self.addCleanup(rl.shutil.rmtree, h.private, True)
            saved = dict(os.environ)
            self.addCleanup(lambda: (os.environ.clear(), os.environ.update(saved)))
            os.environ.update({"NTILDE_RENDER_METRICS": "1", "NTILDE_RENDER_METRICS_OUT": "/tmp/x", "NTILDE_MUX_SESSION": "s"})
            env = h.env("ntilde", out)
            self.assertEqual([k for k in env if k.startswith("NTILDE_")], ["NTILDE_APPDATA_ROOT"])
            metrics = h.env("ntilde", out, {"NTILDE_RENDER_METRICS": "1"})
            self.assertEqual(metrics["NTILDE_RENDER_METRICS"], "1")  # a phase that asks for it still gets it


@unittest.skipUnless(os.name == "posix", "the harness runs on macOS only")
class ColdStartEarlyExit(unittest.TestCase):
    def test_an_app_that_exits_before_drawing_the_marker_is_a_failed_attempt(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness(out, "termperf", "work", EXE, EXE)
            self.addCleanup(rl.shutil.rmtree, h.private, True)
            import subprocess
            gone = subprocess.Popen(["true"])
            gone.wait()  # reaped: its pid names no process
            fake = os.path.join(h.private, "termperf")
            with open(fake, "w") as f:
                f.write(f"#!/bin/sh\necho '{{\"pid\": {gone.pid}, \"launchWall\": '$(date +%s)'}}' > \"$2\"\n")
            os.chmod(fake, 0o700)
            h.termperf, h.pids_file = fake, None
            h.require_no_other_instance = h.note_preexisting_helpers = lambda name: None
            h.quit = lambda name, pid, ctrl: None
            result = h.coldstart("ghostty", 1)
            self.assertIn("exited before drawing the marker", result["error"])


class WorkloadManifestCoverage(unittest.TestCase):
    def test_a_manifest_that_omits_a_consumed_workload_is_refused(self):
        with tempfile.TemporaryDirectory() as d:
            import hashlib
            files = {}
            for name in rl.CONSUMED_WORKLOADS:
                with open(os.path.join(d, name), "wb") as f:
                    f.write(name.encode())
                files[name] = {"bytes": len(name), "sha256": hashlib.sha256(name.encode()).hexdigest()}
            h = rl.Harness.__new__(rl.Harness)
            h.work = d
            with open(os.path.join(d, "manifest.json"), "w") as f:
                json.dump({"scale": 1.0, "files": files}, f)
            self.assertEqual(set(h.workload_digests()), set(rl.CONSUMED_WORKLOADS))
            del files["lines_100k.txt"]  # still on disk, but no longer described
            with open(os.path.join(d, "manifest.json"), "w") as f:
                json.dump({"scale": 1.0, "files": files}, f)
            with self.assertRaisesRegex(RuntimeError, "no entry for lines_100k.txt"):
                h.workload_digests()


class CheckpointVersions(unittest.TestCase):
    def test_an_app_the_checkpoint_labels_must_be_identified_again(self):
        results = {"versions": {"ghostty": "1.4.0"}, "sessions": [{"app": "ghostty", "index": 0}]}
        self.assertIn("cannot identify", rl.merge_versions(results, ["ghostty"], {"ghostty": None}))
        self.assertIn("other versions", rl.merge_versions(results, ["ghostty"], {"ghostty": "1.5.0"}))
        self.assertIsNone(rl.merge_versions(results, ["ghostty", "iterm2"], {"ghostty": "1.4.0", "iterm2": "3.7.9"}))
        self.assertEqual(results["versions"], {"ghostty": "1.4.0", "iterm2": "3.7.9"})

    def test_a_new_checkpoint_accepts_an_unidentified_app(self):
        results = {}
        self.assertIsNone(rl.merge_versions(results, ["ntilde"], {"ntilde": None}))
        self.assertEqual(results["versions"], {})


class MetricsRecords(unittest.TestCase):
    def test_only_valid_records_count(self):
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "render_metrics.jsonl")
            self.assertEqual(rl.render_records(path), 0)  # missing: the app opened no writer
            with open(path, "w") as f:
                f.write("\n{truncated\n[]\n{\"FrameTimeMs\": \"4\"}\n")
            self.assertEqual(rl.render_records(path), 0)
            with open(path, "a") as f:
                f.write('{"FrameTimeMs": 4.2}\n')
            self.assertEqual(rl.render_records(path), 1)

    def test_a_metrics_session_without_records_is_a_failure(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness.__new__(rl.Harness)
            h.out = out
            h.session = lambda name, index, reps, samples, metrics: {"app": name, "index": index}
            with self.assertRaisesRegex(RuntimeError, "no render-metrics record"):
                h.metrics_session("ntilde", 0)
            folder = os.path.join(out, "sessions", "ntilde-00-metrics")
            os.makedirs(folder)
            with open(os.path.join(folder, "render_metrics.jsonl"), "w") as f:
                f.write('{"FrameTimeMs": 4.2}\n')
            self.assertEqual(h.metrics_session("ntilde", 0), {"app": "ntilde", "index": 0})


@unittest.skipUnless(os.name == "posix", "the harness runs on macOS only")
class Cancellation(unittest.TestCase):
    def setUp(self):
        import signal
        saved = {sig: signal.getsignal(sig) for sig in (signal.SIGTERM, signal.SIGINT)}
        self.addCleanup(lambda: [signal.signal(sig, handler) for sig, handler in saved.items()])

    def test_sigterm_unwinds_a_session_through_quit_and_is_not_recorded_as_a_failure(self):
        import signal
        rl.install_cancellation()
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness.__new__(rl.Harness)
            h.out, quits = out, []
            h.launch = lambda name, ctrl, extra: 4242
            h.wait_file = lambda path, timeout: os.kill(os.getpid(), signal.SIGTERM)  # cancelled mid-session
            h.command = lambda ctrl, state, cmd: None
            h.quit = lambda name, pid, ctrl: quits.append(pid) or os.kill(os.getpid(), signal.SIGTERM)  # a second one
            with self.assertRaises(rl.Cancelled):
                rl.guarded(lambda: h.session("ghostty", 0, 1, 1), "ghostty", 0)
            self.assertEqual(quits, [4242])  # the quit ran, and the second signal did not cut it short

    def test_an_interrupted_quit_is_finished_by_stop_launched(self):
        import signal
        h = rl.Harness.__new__(rl.Harness)
        h.identity = {77: ("/x", 0, 0)}
        sent, state = [], {"alive": True}
        h.is_our_app = lambda pid: state["alive"]
        original = rl.os.kill
        rl.os.kill = lambda pid, sig: (sent.append((pid, sig)), state.update(alive=False))
        try:
            h.stop_launched()
        finally:
            rl.os.kill = original
        self.assertEqual(sent, [(77, signal.SIGTERM)])


class FullScalePayload(unittest.TestCase):
    def test_a_file_that_does_not_match_its_full_scale_manifest_is_refused(self):
        with tempfile.TemporaryDirectory() as d:
            data = b"x" * 1000
            with open(os.path.join(d, "ascii_ansi_50m.txt"), "wb") as f:
                f.write(data[:500])  # an interrupted smoke regeneration left a smaller file
            import hashlib
            with open(os.path.join(d, "manifest.json"), "w") as f:
                json.dump({"scale": 1.0, "files": {"ascii_ansi_50m.txt": {"bytes": 1000, "sha256": hashlib.sha256(data).hexdigest()}}}, f)
            h = rl.Harness.__new__(rl.Harness)
            h.work = d
            with self.assertRaises(RuntimeError):
                h.require_full_scale_payload("ascii_ansi_50m.txt")
            with open(os.path.join(d, "ascii_ansi_50m.txt"), "wb") as f:
                f.write(data)
            h.require_full_scale_payload("ascii_ansi_50m.txt")


class WorkDirectory(unittest.TestCase):
    def test_a_relative_workload_directory_becomes_absolute(self):
        with tempfile.TemporaryDirectory() as out:
            h = rl.Harness(out, "termperf", "perf-work", EXE, EXE)
            self.addCleanup(rl.shutil.rmtree, h.private, True)
            self.assertEqual(h.work, os.path.abspath("perf-work"))


@unittest.skipUnless(os.name == "posix", "the harness runs on macOS only")
class TargetedCommands(unittest.TestCase):
    def test_a_pid_that_is_no_longer_the_launched_app_gets_no_input(self):
        h = rl.Harness.__new__(rl.Harness)
        h.identity, h.termperf = {}, "/nonexistent/termperf"
        for command in rl.TARGETED_COMMANDS:
            with self.assertRaises(RuntimeError):
                h.tp(command, 1, "x")


class BuildIdentity(unittest.TestCase):
    def test_an_unbundled_build_is_identified_by_its_executable_and_libraries(self):
        with tempfile.TemporaryDirectory() as d:  # its own folder: the digest walks everything beside the executable
            exe, lib = os.path.join(d, "Ntilde"), os.path.join(d, "runtimes", "osx", "native", "libSkiaSharp.dylib")
            os.makedirs(os.path.dirname(lib))
            for path, data in ((exe, b"apphost"), (lib, b"skia one")):
                with open(path, "wb") as f:
                    f.write(data)
            h = rl.Harness.__new__(rl.Harness)
            h.apps = {"ntilde": {"exe": exe}}
            first = h.installed_version("ntilde")
            with open(lib, "wb") as f:
                f.write(b"skia two")  # only a native library changed
            self.assertTrue(first.startswith("build "))
            self.assertNotEqual(first, h.installed_version("ntilde"))


class OtherInstances(unittest.TestCase):
    def test_an_install_path_with_spaces_is_recognised_from_the_executable_not_the_command_line(self):
        h = rl.Harness.__new__(rl.Harness)
        h.apps = {"ghostty": {"exe": "/Applications/Ghostty.app/Contents/MacOS/ghostty"}, "ntilde": {"exe": EXE}}
        table = {"comm": [(10, "/Applications/Terminal Apps/Ghostty.app/Contents/MacOS/ghostty"), (11, EXE),
                          (12, "/usr/bin/python3")]}
        original = rl.process_table
        rl.process_table = lambda column="command": table[column]
        try:
            self.assertEqual(h.other_instances("ghostty"), [10])
            self.assertEqual(h.other_instances("ntilde"), [11])
        finally:
            rl.process_table = original


@unittest.skipUnless(os.name == "posix" and shutil.which("ps"), "needs ps")
class ShellAncestry(unittest.TestCase):
    def test_the_parent_chain_reaches_this_process_parent(self):
        chain = rl.ancestors(os.getpid())
        self.assertEqual(chain[0], os.getpid())
        self.assertIn(os.getppid(), chain + [1])


class MemoryReadings(unittest.TestCase):
    def harness(self, footprints):
        h = rl.Harness.__new__(rl.Harness)
        values = iter(footprints)
        h.footprint = lambda pid: next(values)
        h.rss = lambda pid: 10.0
        h.helper_pids = lambda name, pid: []
        return h

    def test_a_mux_on_reading_without_its_verified_daemon_is_unavailable(self):
        h = self.harness([200.0] * 9)
        self.assertIsNone(h.memory_reading("ntilde-aot", 1))
        self.assertIsNotNone(h.memory_reading("ntilde-aot-direct", 1))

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
            argv, stdout, labels = sys.argv, sys.stdout, dict(analyze.LABEL)
            sys.argv = ["analyze.py", summary, results]
            # An ASCII console, as on Windows (CP1252) or an ASCII locale: the tables' →, – and ≥ must not raise.
            sys.stdout = io.TextIOWrapper(io.BytesIO(), encoding="ascii")
            try:
                analyze.main()
                sys.stdout.flush()
                self.printed = sys.stdout.buffer.getvalue().decode("utf-8")
            finally:
                sys.argv, sys.stdout = argv, stdout
                analyze.LABEL.clear()
                analyze.LABEL.update(labels)  # main() appends versions to the shared labels
            with open(summary) as f:
                return f.read()

    def test_memory_only_input_is_summarised(self):
        reading = {"totalFootprintMB": 100.0, "totalRssMB": 50.0}
        text = self.run_analyze({"memory": [{"app": "ghostty", "index": 0, "idle": reading, "tabs4": reading, "after200MB": reading}]})
        self.assertIn("memoryClean", text)

    def test_a_session_without_gaps_never_puts_nan_in_the_summary(self):
        frames = lambda times: {"payload": {"seconds": 2.0}, "changedFrameMs": times}  # noqa: E731
        sessions = [{"app": "ghostty", "index": 0, "frames": {"paced": frames([500])}},
                    {"app": "ghostty", "index": 1, "frames": {"paced": frames([200, 220, 260])}}]
        text = self.run_analyze({"sessions": sessions})
        self.assertNotIn("NaN", text)
        self.assertEqual(json.loads(text)["ghostty"]["frames"]["paced"]["worst"], 40)
        self.assertIn("→", self.printed)

    def test_cold_starts_that_never_showed_the_marker_are_counted_not_dropped(self):
        launches = [{"app": "ghostty", "index": i, "markerMs": 300.0} for i in (1, 2)] + [{"app": "ghostty", "index": 3},
                                                                                            {"app": "iterm2", "index": 1}]
        summary = json.loads(self.run_analyze({"coldstart": launches}))
        self.assertEqual((summary["ghostty"]["coldstart"]["n"], summary["ghostty"]["coldstart"]["attempted"]), (2, 3))
        self.assertEqual(summary["iterm2"]["coldstart"], {"n": 0, "attempted": 1, "shellMedian": None})
        self.assertIn("| iTerm2 | 0 / 1 |", self.printed)

    def test_a_latency_step_where_every_key_missed_shows_zero_samples(self):
        summary = json.loads(self.run_analyze({"sessions": [{"app": "ghostty", "index": 0, "latency": {"samples": [], "missed": 200}}]}))
        self.assertEqual(summary["ghostty"]["latency"], {"n": 0, "missed": 200})
        self.assertIn("| Ghostty | 0 | – | – | – | – | 200 |", self.printed)

    def test_two_versions_of_one_app_are_not_merged_under_one_label(self):
        with tempfile.TemporaryDirectory() as d:
            paths = []
            for version in ("1.4.0", "1.5.0"):
                paths.append(os.path.join(d, f"{version}.json"))
                with open(paths[-1], "w") as f:
                    json.dump({"versions": {"ghostty": version}, "memory": [{"app": "ghostty", "index": 0}]}, f)
            with self.assertRaises(SystemExit):
                analyze.load(paths)

    def test_failed_sessions_are_listed_not_dropped(self):
        summary = json.loads(self.run_analyze({"memory": [{"app": "ghostty", "index": 2, "error": "RuntimeError('grid is 80x24')"}]}))
        self.assertEqual(summary["ghostty"]["failures"], [{"phase": "memory", "index": 2, "error": "RuntimeError('grid is 80x24')"}])
        self.assertIn("Failed sessions", self.printed)

    def test_pacing_rows_carry_the_recorded_display_rate(self):
        run = lambda hz: {"payload": {"seconds": 2.0}, "changedFrameMs": [200, 217, 233, 250], "refreshHz": hz}  # noqa: E731
        self.run_analyze({"sessions": [{"app": "ghostty", "index": 0, "frames": {"paced": run(60)}},
                                       {"app": "ghostty", "index": 1, "frames": {"paced": run(120)}}]})
        self.assertIn("| Ghostty | paced | 60/120 (mixed) |", self.printed)

    def test_a_legacy_file_labelled_by_flag_is_not_merged_with_a_newer_recorded_version(self):
        with tempfile.TemporaryDirectory() as d:
            old, new = os.path.join(d, "old.json"), os.path.join(d, "new.json")
            with open(old, "w") as f:
                json.dump({"sessions": [{"app": "ghostty", "index": 0}]}, f)
            with open(new, "w") as f:
                json.dump({"versions": {"ghostty": "1.5.0"}, "memory": [{"app": "ghostty", "index": 0}]}, f)
            with self.assertRaises(SystemExit):
                analyze.load([old, new], {"ghostty": "1.4.0"})
            self.assertEqual(analyze.load([new], {"ghostty": "1.4.0"})["versions"], {"ghostty": "1.5.0"})

    def test_an_unversioned_file_is_not_labelled_with_another_files_version(self):
        with tempfile.TemporaryDirectory() as d:
            old, new = os.path.join(d, "old.json"), os.path.join(d, "new.json")
            with open(old, "w") as f:
                json.dump({"sessions": [{"app": "ghostty", "index": 0}]}, f)
            with open(new, "w") as f:
                json.dump({"versions": {"ghostty": "1.5.0"}, "latency": [{"app": "ghostty", "index": 0}]}, f)
            for paths in ([old, new], [new, old]):
                with self.assertRaises(SystemExit):
                    analyze.load(paths)

    def test_labels_name_only_the_versions_the_results_record(self):
        self.run_analyze({"versions": {"ghostty": "9.9.9"}, "coldstart": [{"app": "ghostty", "index": 1, "markerMs": 1.0},
                                                                        {"app": "iterm2", "index": 1, "markerMs": 1.0}]})
        self.assertIn("| Ghostty 9.9.9 |", self.printed)
        self.assertIn("| iTerm2 |", self.printed)

    def test_a_frozen_session_is_reported_even_when_other_sessions_have_gaps(self):
        normal = {"payload": {"seconds": 2.0}, "changedFrameMs": [200, 217, 233, 250]}
        frozen = {"payload": {"seconds": 6.0}, "changedFrameMs": [20]}
        summary = json.loads(self.run_analyze({"sessions": [{"app": "ghostty", "index": 0, "frames": {"paced": normal}},
                                                            {"app": "ghostty", "index": 1, "frames": {"paced": frozen}}]}))
        self.assertEqual(summary["ghostty"]["frames"]["paced"]["frozenSessions"], 1)
        self.assertIn("1 session(s) froze", self.printed)

    def test_a_terminal_that_stops_updating_mid_window_shows_a_long_quiet_edge(self):
        stats = analyze.frame_stats({"payload": {"seconds": 6.0}, "changedFrameMs": [200, 217]}, "paced")
        self.assertEqual(stats["maxGap"], 17)
        self.assertAlmostEqual(stats["edgeQuietMs"], 5950 - 217)

    def test_shell_start_is_kept_when_the_marker_was_not_seen(self):
        summary = json.loads(self.run_analyze({"coldstart": [{"app": "ghostty", "index": 1, "shellStartedMs": 190.0},
                                                             {"app": "ghostty", "index": 2, "markerMs": 300.0}]}))
        self.assertEqual(summary["ghostty"]["coldstart"]["shellMedian"], 190.0)

    def test_files_of_unknown_and_verified_workloads_are_not_merged(self):
        with tempfile.TemporaryDirectory() as d:
            old, new = os.path.join(d, "old.json"), os.path.join(d, "new.json")
            with open(old, "w") as f:
                json.dump({"sessions": [{"app": "ghostty", "index": 0}]}, f)
            with open(new, "w") as f:
                json.dump({"workloads": {"a.txt": "00"}, "sessions": [{"app": "iterm2", "index": 0}]}, f)
            with self.assertRaises(SystemExit):
                analyze.load([old, new])

    def test_a_single_argument_or_an_output_that_is_an_input_never_overwrites_results(self):
        with tempfile.TemporaryDirectory() as d:
            results = os.path.join(d, "results.json")
            with open(results, "w") as f:
                json.dump({"memory": []}, f)
            argv = sys.argv
            try:
                for args in (["analyze.py", results], ["analyze.py", results, results]):
                    sys.argv = args
                    with self.assertRaises(SystemExit):
                        analyze.main()
            finally:
                sys.argv = argv
            with open(results) as f:
                self.assertEqual(json.load(f), {"memory": []})

    def test_the_shell_time_is_reported_even_when_no_marker_was_seen(self):
        summary = json.loads(self.run_analyze({"coldstart": [{"app": "ghostty", "index": 1, "shellStartedMs": 190.0}]}))
        self.assertEqual(summary["ghostty"]["coldstart"]["shellMedian"], 190.0)

    @unittest.skipUnless(hasattr(os, "link"), "needs hard links")
    def test_a_hard_link_to_an_input_is_not_accepted_as_the_output(self):
        with tempfile.TemporaryDirectory() as d:
            results, alias = os.path.join(d, "results.json"), os.path.join(d, "summary.json")
            with open(results, "w") as f:
                json.dump({"memory": []}, f)
            os.link(results, alias)
            argv = sys.argv
            try:
                sys.argv = ["analyze.py", alias, results]
                with self.assertRaises(SystemExit):
                    analyze.main()
            finally:
                sys.argv = argv
            with open(results) as f:
                self.assertEqual(json.load(f), {"memory": []})

    def test_a_run_too_short_to_analyse_does_not_feed_the_pooled_rates(self):
        normal = {"payload": {"seconds": 2.0}, "changedFrameMs": [100 + 17 * i for i in range(100)]}
        short = {"payload": {"seconds": 0.2}, "changedFrameMs": [100, 140]}  # a 50 ms window with one 40 ms gap
        alone = json.loads(self.run_analyze({"sessions": [{"app": "ghostty", "index": 0, "frames": {"flood": normal}}]}))
        both = json.loads(self.run_analyze({"sessions": [{"app": "ghostty", "index": 0, "frames": {"flood": normal}},
                                                         {"app": "ghostty", "index": 1, "frames": {"flood": short}}]}))
        pooled = both["ghostty"]["frames"]["flood"]
        self.assertEqual(pooled["nGaps"], alone["ghostty"]["frames"]["flood"]["nGaps"])
        self.assertEqual((pooled["skipShare"], pooled["shortSessions"]), (0.0, 1))
        self.assertIn("1 session(s) left out", self.printed)

    def test_a_workload_that_froze_in_every_session_stays_in_the_summary(self):
        frozen = {"payload": {"seconds": 6.0}, "changedFrameMs": [20], "refreshHz": 120}
        summary = json.loads(self.run_analyze({"sessions": [{"app": "ghostty", "index": i, "frames": {"paced": frozen}} for i in (0, 1)]}))
        paced = summary["ghostty"]["frames"]["paced"]
        self.assertEqual((paced["frozenSessions"], paced["nGaps"], paced["gapMedian"], paced["refreshHz"]), (2, 0, None, [120]))
        self.assertIn("did not keep updating", paced["reason"])
        self.assertNotIn("NaN", json.dumps(summary))

    def test_a_render_metrics_file_is_never_taken_as_the_output(self):
        with tempfile.TemporaryDirectory() as d:
            results, metrics = os.path.join(d, "results.json"), os.path.join(d, "ntilde-render-metrics.jsonl")
            with open(results, "w") as f:
                json.dump({"metrics": [{"app": "ntilde", "index": 0}]}, f)
            with open(metrics, "w") as f:
                f.write('{"FrameTimeMs": 4.0}\n')
            argv = sys.argv
            try:
                sys.argv = ["analyze.py", metrics, results]
                with self.assertRaises(SystemExit):
                    analyze.main()
            finally:
                sys.argv = argv
            with open(metrics) as f:
                self.assertEqual(f.read(), '{"FrameTimeMs": 4.0}\n')

    def test_a_window_too_short_to_show_a_missed_update_is_not_called_frozen(self):
        runs = [{"payload": {"seconds": 0.16}, "changedFrameMs": [30, 140]}]
        self.assertIn("too short to tell", analyze.too_short_reason(runs, "flood"))

    def test_a_payload_longer_than_the_capture_is_analysed_over_the_overlap_only(self):
        # 2 s of payload, but the capture ended at 1 s: 20 updates in the first second.
        times = [100 + 50 * i for i in range(17)]
        run = {"payload": {"seconds": 2.0}, "changedFrameMs": times, "captureMs": 1000}
        stats = analyze.frame_stats(run, "flood")
        self.assertTrue(stats["truncated"])
        self.assertAlmostEqual(stats["updatesPerSec"], 17 / 0.85, places=3)
        old = analyze.frame_stats({"payload": {"seconds": 2.0}, "changedFrameMs": times}, "flood")  # no captureMs: 10 s
        self.assertFalse(old["truncated"])


class TooShortForPacing(unittest.TestCase):
    def test_several_updates_inside_a_short_payload_are_reported_as_too_short_not_as_too_few_updates(self):
        runs = [{"payload": {"seconds": 0.102}, "changedFrameMs": [27, 36, 52, 69, 86, 119, 600]}]
        self.assertIn("payload too short for the analysis window", analyze.too_short_reason(runs))
        self.assertIn("5 screen updates", analyze.too_short_reason(runs))

    def test_a_long_payload_without_updates_is_reported_as_a_frozen_display_not_a_short_payload(self):
        runs = [{"payload": {"seconds": 6.0}, "changedFrameMs": [20, 40]}]
        self.assertIn("did not keep updating", analyze.too_short_reason(runs, "paced"))

    def test_fewer_than_two_updates_says_so(self):
        runs = [{"payload": {"seconds": 0.12}, "changedFrameMs": [30, 700]}]
        self.assertEqual(analyze.too_short_reason(runs), "fewer than two screen updates during the payload")


if __name__ == "__main__":
    unittest.main()
