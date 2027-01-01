"""Local, two-process RPC A/B experiment. Python standard library only."""
import argparse
import hashlib
import json
import os
import platform
import uuid
from pathlib import Path
import queue
import shutil
import subprocess
import threading
import time
import zipfile

from run_plan import case_name, clean, measurement, plan

ROOT = Path(__file__).resolve().parents[2]
HARNESS = {name: Path(__file__).with_name(name) for name in
           ("Program.cs", "WireTrace.cs", "IdleProbe.cs", "RpcReliability.csproj",
            "run.py", "run_plan.py", "report.py", "udp_relay.py", "README.md")}
HARNESS["BenchmarkAccess.targets"] = ROOT / "benchmarks/BenchmarkAccess.targets"
EXECUTABLE = "Lakona.Benchmarks.RpcReliability.dll"
BINARY = Path("benchmarks/rpc-reliability/bin/Release/net10.0")
PACKAGES = ["Core", "Analyzers", "Client", "Server", "Transport.Kcp", "Transport.Tcp", "Serializer.MemoryPack"]


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def source_inputs(names):
    # Shared linked sources and build rules may differ between the two trees.
    prefixes = tuple(f"src/Lakona.Rpc.{package}/" for package in PACKAGES)
    for name in names:
        path = Path(name)
        if (name.startswith(prefixes) or name.startswith("build/") or
                (path.parent in (Path("."), Path("src")) and
                 (path.suffix.lower() in (".props", ".targets", ".cs") or
                  path.name.lower() in ("global.json", "nuget.config")))):
            yield name


def git_names(*args):
    return sorted(source_inputs(git(*args).decode("utf-8").rstrip("\0").split("\0")))


def prepare(output, revision):
    revision = git("rev-parse", "--verify", "--end-of-options", revision + "^{commit}").decode().strip()
    baseline = git_names("ls-tree", "-r", "--name-only", "-z", revision)
    files = git_names("ls-files", "-z", "--cached", "--others", "--exclude-standard")
    if not baseline or not files:
        raise ValueError("Missing benchmark build inputs")
    archive = output / "baseline.zip"
    subprocess.run(["git", "archive", "--format=zip", f"--output={archive}", revision, "--", *baseline], cwd=ROOT, check=True)
    with zipfile.ZipFile(archive) as source:
        source.extractall(output / "baseline")
    baseline_hashes = {name: hashlib.sha256((output / "baseline" / name).read_bytes()).hexdigest()
                       for name in baseline}
    (output / "baseline-sha256.json").write_text(json.dumps(baseline_hashes, indent=2))
    hashes = {}
    for name in sorted(set(files)):
        source = ROOT / name
        if not source.is_file():
            continue
        destination = output / "current" / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, destination)
        hashes[name] = hashlib.sha256(destination.read_bytes()).hexdigest()
    (output / "current-sha256.json").write_text(json.dumps(hashes, indent=2))
    (output / "changes.patch").write_bytes(git("diff", "--binary", revision, "--", *sorted(set(baseline) | set(files))))
    for version in ("baseline", "current"):
        harness = output / version / "benchmarks" / "rpc-reliability"
        harness.mkdir(parents=True, exist_ok=True)
        for name, source in HARNESS.items():
            shutil.copy2(source, harness / name)
        command = ["dotnet", "build", str(harness / "RpcReliability.csproj"), "-c", "Release",
                   "--verbosity", "quiet", "-p:NuGetAudit=false", "-p:LakonaBenchmark=RpcReliability",
                   f"-p:CustomAfterMicrosoftCommonTargets={harness / 'BenchmarkAccess.targets'}"]
        with (output / f"build-{version}.log").open("w") as log:
            subprocess.run(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, check=True)
        print(f"BUILT {version}", flush=True)


def fingerprint(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run_inputs(output, revision, policy):
    def verify(path, expected):
        if not path.is_file() or fingerprint(path) != expected:
            raise ValueError(f"Snapshot mismatch: {path}")

    harness = {name: fingerprint(source) for name, source in HARNESS.items()}
    sources = {}
    binaries = {}
    for version in ("baseline", "current"):
        digest = output / f"{version}-sha256.json"
        sources[version] = fingerprint(digest)
        expected = json.loads(digest.read_text())
        if version == "current":
            names = git_names("ls-files", "-z", "--cached", "--others", "--exclude-standard")
            if set(expected) != {name for name in names if (ROOT / name).is_file()}:
                raise ValueError("Current source inventory changed")
            for name, value in expected.items():
                verify(ROOT / name, value)
        for name, value in expected.items():
            verify(output / version / name, value)
        for name, value in harness.items():
            verify(output / version / "benchmarks/rpc-reliability" / name, value)
        folder = output / version / BINARY
        if not (folder / EXECUTABLE).is_file():
            raise ValueError(f"Missing {version} executable")
        binaries[version] = {file.relative_to(folder).as_posix(): fingerprint(file)
                             for file in folder.rglob("*") if file.is_file()}
    return dict(baseline=revision, sources=sources, binaries=binaries, harness=harness,
                measurement=policy, cases=list(plan(policy)), machine=platform.node(),
                platform=platform.platform(), processors=os.getenv("DOTNET_PROCESSOR_COUNT"),
                sdk=subprocess.check_output(["dotnet", "--version"]).decode().strip(),
                runtimes=subprocess.check_output(["dotnet", "--list-runtimes"]).decode().splitlines())


def write_record(path, value):
    pending = path.with_suffix(".pending")
    pending.write_text(json.dumps(value, indent=2, allow_nan=False), encoding="utf-8")
    pending.replace(path)


def start_run(output, args):
    policy = measurement(args)
    revision = git("rev-parse", "--verify", "--end-of-options", args.baseline + "^{commit}").decode().strip()
    path = output / "manifest.json"
    if args.skip_build:
        manifest = json.loads(path.read_text(encoding="utf-8"))
        if not manifest.get("runId") or manifest.get("measurement") != policy or manifest.get("baseline") != revision:
            raise ValueError("A matching baseline, case plan and run identity are required for resume")
        inputs = run_inputs(output, revision, policy)
        if any(manifest.get(k) != v for k, v in inputs.items()):
            raise ValueError("Source, harness, binary or environment changed. Use a fresh directory.")
        return manifest
    if any(output.iterdir()):
        raise ValueError("A new build requires an empty output directory")
    prepare(output, revision)
    manifest = run_inputs(output, revision, policy)
    manifest.update(runId=uuid.uuid4().hex, created=time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                    command=subprocess.list2cmdline(["python", *os.sys.argv]),
                    policy="Release, workstation GC, loopback, MemoryPack, default transport, keepalive disabled")
    write_record(path, manifest)
    return manifest


def pending_cases(output, manifest):
    pending = {case_name(case): case for case in manifest["cases"]}
    for path in sorted(output.glob("*.json")):
        if path.name in ("manifest.json", "baseline-sha256.json", "current-sha256.json", "summary.json", "analysis.json"):
            continue
        record = json.loads(path.read_text(encoding="utf-8-sig"))
        failed = path.name.endswith(".failure.json")
        key = path.name.removesuffix(".failure.json" if failed else ".json")
        case = pending.pop(key, None)
        if (not case or not isinstance(record, dict) or record.get("runId") != manifest["runId"] or
                any(record.get(k) != v for k, v in case.items()) or
                not (record.get("error") if failed else clean(record))):
            raise ValueError(f"Unrecognized, duplicate or incomplete measurement: {path}")
    return pending.values()


class Child:
    def __init__(self, dll, args, log):
        self.log = log.open("w")
        self.stdout_log = Path(str(log) + ".stdout").open("w")
        self.process = subprocess.Popen(["dotnet", str(dll), *map(str, args)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=self.log, text=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        self.lines = queue.Queue()
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()

    def read(self):
        for line in self.process.stdout:
            self.stdout_log.write(line)
            self.stdout_log.flush()
            self.lines.put(line)
        self.lines.put(None)

    def receive(self, phase, timeout=90):
        end = time.monotonic() + timeout
        while True:
            try:
                line = self.lines.get(timeout=max(.001, end - time.monotonic()))
            except queue.Empty as error:
                raise TimeoutError(f"Process {self.process.pid} did not reach {phase} within {timeout}s") from error
            if line is None:
                raise RuntimeError(f"Process {self.process.pid} ended before {phase}; inspect stderr log")
            try:
                result = json.loads(line)
            except json.JSONDecodeError:
                continue  # Native diagnostics may also write stdout; retain them in the transcript.
            if result["phase"] != phase:
                raise RuntimeError(result)
            return result

    def send(self, text):
        self.process.stdin.write(text + "\n")
        self.process.stdin.flush()

    def close(self):
        if self.process.poll() is None:
            self.process.kill()
        self.process.wait(timeout=15)
        self.reader.join(timeout=5)
        self.stdout_log.close()
        self.log.close()


def run_case(output, version, transport, size, concurrency, repeat, mode, seconds, warmup, binary_root=None, on_failure=None, relay_factory=None, run_id=None):
    case = dict(mode=mode, transport=transport, size=size, concurrency=concurrency, repeat=repeat,
                version=version, seconds=seconds, warmup=warmup)
    name = case_name(case)
    result_file = output / f"{name}.json"
    failure_file = output / f"{name}.failure.json"
    if result_file.exists() or failure_file.exists():
        raise FileExistsError(name)
    dll = (binary_root or output) / version / BINARY / EXECUTABLE
    print(f"RUN {name}", flush=True)
    server = Child(dll, ["server", transport, size], output / f"{name}-server.log")
    client = None
    relay = None
    try:
        ready = server.receive("ready")
        if relay_factory is not None:
            relay = relay_factory(ready["port"])
        client = Child(dll, ["client", transport, size, relay.port if relay else ready["port"], mode, concurrency, seconds, warmup], output / f"{name}-client.log")
        client.receive("warm")
        server.send("begin")
        server.receive("measuring")
        client.send("go")
        result = client.receive("result", timeout=max(90, seconds + 30) if mode == "small" else 620)
        server.send("end")
        result["serverResources"] = server.receive("resources")["metrics"]
        result.update(version=version, repeat=repeat, environment=ready["environment"],
                      seconds=seconds, warmup=warmup, runId=run_id)
        if not clean(result) or any(result.get(k) != v for k, v in case.items()):
            raise ValueError("Invalid measurement or unexpected case identity")
        if relay is not None:
            if relay.error is not None:
                raise RuntimeError(f"Relay failed: {relay.error}")
            result["relayStats"] = relay.stats
        server.send("stop")
        if client.process.wait(timeout=20) != 0 or server.process.wait(timeout=20) != 0:
            raise RuntimeError("Nonzero exit after measurement")
        write_record(result_file, result)
        print(f"DONE {name}: {result['count']} ops, {result['elapsed']:.3f}s, {result['rps']:.1f}/s, p99 {result['p99Us']/1000:.3f}ms", flush=True)
    except Exception as error:
        if on_failure is not None:
            try:
                on_failure(name, server.process, client.process if client else None)
            except Exception as diagnostic_error:
                print(f"DIAGNOSTIC FAILED {name}: {diagnostic_error}", flush=True)
        write_record(failure_file, dict(case=name, runId=run_id, **case, error=repr(error)))
        print(f"FAIL {name}: {error}", flush=True)
    finally:
        if client:
            client.close()
        server.close()
        if relay:
            relay.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", default="artifacts/rpc-reliability/" + time.strftime("%Y%m%d-%H%M%S"))
    parser.add_argument("--baseline", default="HEAD")
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--suite", choices=["pilot", "small", "large", "all", "tcp-stress"], default="all")
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--seconds", type=float, default=15)
    parser.add_argument("--warmup", type=float, default=3)
    args = parser.parse_args()
    output = (ROOT / args.output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    try:
        manifest = start_run(output, args)
        cases = pending_cases(output, manifest)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        parser.error(str(error))
    for case in cases:
        run_case(output, **case, run_id=manifest["runId"])
    if list(output.glob("*.failure.json")):
        raise SystemExit("Some cases failed; preserved failure records are not valid throughput samples.")


if __name__ == "__main__":
    main()
