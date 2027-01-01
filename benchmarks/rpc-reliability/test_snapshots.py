"""Exercise the same snapshot export as the runner, without building a harness."""
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import run


class SnapshotTests(unittest.TestCase):
    def test_plans_cover_effective_defaults_and_all_dimensions(self):
        args = SimpleNamespace(seconds=7, warmup=2, repeats=2)
        for suite, count in dict(pilot=4, small=32, large=10, all=42, **{"tcp-stress": 8}).items():
            args.suite = suite
            cases = list(run.plan(run.measurement(args)))
            self.assertEqual(count, len(cases))
            self.assertEqual(count, len(set(map(run.case_name, cases))))
            if suite == "pilot":
                self.assertEqual({(3, 1, 0)}, {(c["seconds"], c["warmup"], c["repeat"]) for c in cases})
            if suite == "tcp-stress":
                self.assertEqual({32, 128}, {c["concurrency"] for c in cases})
        for invalid in (dict(seconds=float("nan")), dict(warmup=-1), dict(repeats=0)):
            with self.assertRaises(ValueError):
                run.measurement(SimpleNamespace(**(vars(args) | invalid)))

    def test_resume_only_accepts_complete_records_from_this_plan(self):
        policy = dict(suite="pilot", seconds=3, warmupSeconds=1, repeats=1)
        cases = list(run.plan(policy))
        manifest = dict(runId="one", cases=cases)
        resources = dict(start=[0]*3, peak=[1]*3, cpuSeconds=0, collections=[0]*3, allocatedBytes=1)
        sample = dict(**cases[0], phase="result", runId="one", errors=0, count=1, rps=1, elapsed=1,
                      p50Us=2, p95Us=2, p99Us=2, maxUs=2, environment={"cpu": 2},
                      resources=resources, serverResources=resources)
        with tempfile.TemporaryDirectory() as root:
            output = Path(root)
            name = run.case_name(cases[0])
            path = output / (name + ".json")
            for change in (dict(seconds=9), dict(runId="other"), dict(count=0), dict(resources=None),
                           dict(version="current"), dict(errors=2)):
                run.write_record(path, sample | change)
                with self.assertRaises(ValueError):
                    run.pending_cases(output, manifest)
            path.write_text("{")
            with self.assertRaises(ValueError):
                run.pending_cases(output, manifest)
            run.write_record(path, sample)
            self.assertEqual(cases[1:], list(run.pending_cases(output, manifest)))
            run.write_record(output / (name + ".failure.json"), cases[0] | dict(runId="one", error="timeout"))
            with self.assertRaises(ValueError):
                run.pending_cases(output, manifest)
            path.unlink()
            self.assertEqual(cases[1:], list(run.pending_cases(output, manifest)))

    def test_both_revisions_export_their_own_shared_build_inputs(self):
        with tempfile.TemporaryDirectory() as root:
            output = Path(root)
            launch = subprocess.run

            def without_build(command, *args, **kwargs):
                if command[:2] == ["dotnet", "build"]:
                    return subprocess.CompletedProcess(command, 0)
                return launch(command, *args, **kwargs)

            with patch.object(subprocess, "run", without_build):
                run.prepare(output, "HEAD")
            expected_access = (run.ROOT / "benchmarks/BenchmarkAccess.targets").read_bytes()
            for version in ("baseline", "current"):
                access = output / version / "benchmarks/rpc-reliability/BenchmarkAccess.targets"
                self.assertEqual(expected_access, access.read_bytes())
                binary = output / version / run.BINARY
                binary.mkdir(parents=True)
                (binary / "Lakona.Benchmarks.RpcReliability.dll").write_bytes(b"test")
            access.write_bytes(expected_access + b" ")
            with self.assertRaisesRegex(ValueError, "Snapshot mismatch: .*BenchmarkAccess.targets"):
                run.run_inputs(output, "HEAD", {})
            hashes = json.loads((output / "current-sha256.json").read_text())
            for name in ("src/RpcDiagnosticLogger.cs", "src/RpcPayloadLogging.cs", "Directory.Build.props"):
                baseline = run.git("show", "HEAD:" + name)
                self.assertEqual(baseline.splitlines(), (output / "baseline" / name).read_bytes().splitlines())
                contents = (run.ROOT / name).read_bytes()
                self.assertEqual(contents, (output / "current" / name).read_bytes())
                self.assertEqual(hashlib.sha256(contents).hexdigest(), hashes[name])


if __name__ == "__main__":
    unittest.main()
