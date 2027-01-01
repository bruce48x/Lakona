"""Real-process shutdown regression, using only Python's standard library.

The HTTP driver issues normal generated Actor calls. File barriers control only
test Actor method/Stop completion; the host, membership, directory, and TCP stack
remain the production implementations. Never equate a killed process with a
successful graceful shutdown.
"""

import argparse
import concurrent.futures
from contextlib import contextmanager
import ctypes
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import subprocess
import sys
import time
import traceback
import urllib.error
import urllib.request
import uuid


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def owner_key(value):
    return value["Node"], value["Incarnation"]


def views_match(expected, views, table):
    # Activation and descriptor publication are two independent commits. A
    # worker can be Active while still absent from the placement candidates.
    rows = [row for row in table["Table"] if row["Status"] == "Active"]
    if sorted(map(owner_key, rows)) != sorted(expected) or len(views) != len(expected):
        return False
    hosts = {owner_key(row): row.get("ProbeHost") for row in rows}
    if any(bool(hosts[key]) != worker for key, worker in expected.items()):
        return False
    return all(view["Cluster"] == table["Cluster"] and view["View"] == table["View"]
               and len(view["Active"]) == len(rows)
               and {owner_key(row): row.get("ProbeHost") for row in view["Active"]} == hosts
               for view in views)


def audit_requests(events, expected):
    """Journal outcomes and HTTP outcomes are deliberately independent."""
    phases = {"completed": ["execute-enter", "execute-exit"],
              "completed-no-reply": ["execute-enter", "execute-exit"],
              "interrupted": ["execute-enter"], "rejected": []}
    observed = {request: [] for request in expected}
    for event in events:
        if event["Kind"] not in ("execute-enter", "execute-exit"):
            continue
        value = event["Value"]
        request = value["RequestId"]
        require(request in expected, f"Unrequested execution: {event}")
        owner, _ = expected[request]
        require(event["Pid"] == owner["Pid"] and owner_key(value) == owner_key(owner)
                and value["Activation"] == owner["Activation"],
                f"Execution moved: {event}, expected {owner}")
        observed[request].append(event["Kind"])
    for request, (_, outcome) in expected.items():
        require(observed[request] == phases[outcome],
                f"{request}: expected {outcome}, observed {observed[request]}")


def eventually(check, description, timeout=30):
    deadline = time.monotonic() + timeout
    last_error = None
    while time.monotonic() < deadline:
        try:
            value = check()
            if value:
                return value
        except (urllib.error.URLError, TimeoutError, ConnectionError) as error:
            last_error = error
        time.sleep(0.1)
    raise TimeoutError(f"{description}; last error: {last_error}")


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def send_interrupt(pid):
    if os.name == "nt":
        # Attach from a short-lived helper, never detach the driver's console.
        subprocess.run([sys.executable, __file__, "--signal", str(pid)], check=True, timeout=10)
    else:
        os.kill(pid, signal.SIGINT)


def windows_signal(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.FreeConsole()
    if not kernel.AttachConsole(pid):
        raise ctypes.WinError(ctypes.get_last_error())
    if not kernel.SetConsoleCtrlHandler(None, True):
        raise ctypes.WinError(ctypes.get_last_error())
    if not kernel.GenerateConsoleCtrlEvent(0, 0):
        raise ctypes.WinError(ctypes.get_last_error())
    time.sleep(0.2)
    kernel.FreeConsole()


class Node:
    def __init__(self, run, name, role, connection, suffix="", host_deadline=None, *, wait_ready=True):
        self.name = name
        self.role = role
        self.root = run.root / (name + suffix)
        self.root.mkdir()
        self.app = self.root / "app"
        shutil.copytree(run.app, self.app)
        hotfix = self.app / "hotfix"
        hotfix.mkdir()
        for path in run.hotfix.glob("Server.Hotfix.*"):
            shutil.copy2(path, hotfix / path.name)
        self.http = free_port()
        self.health = free_port()
        self.cluster = free_port()
        config = {
            "ConnectionStrings": {"ProbeMembership": connection},
            "Lakona": {
                "Node": {"Id": name, "Roles": [role]},
                "Cluster": {
                    "Endpoint": f"tcp://127.0.0.1:{self.cluster}",
                    "Membership": {
                        "Provider": "Postgres", "ConnectionStringName": "ProbeMembership",
                        "TableRefreshSeconds": 1, "IAmAliveSeconds": 10,
                        "AllowedIAmAliveMissSeconds": 60,
                        "ProbeIntervalSeconds": 1, "ProbeTimeoutSeconds": 2,
                    },
                },
                "Hotfix": {"DebugWatcher": "On"},
                "Actors": {"CallTimeoutSeconds": 60, "DeactivationTimeoutSeconds": 60},
                "Http": {"Listeners": [{
                    "Id": "probe", "Host": "127.0.0.1", "Port": self.http,
                    "Services": ["process-probe"], "RequestTimeoutSeconds": 65,
                }]},
                "Management": {"Http": {"Host": "127.0.0.1", "Port": self.health}},
                "Health": {"Enabled": True, "RequireLoopback": True},
            },
        }
        (self.app / "appsettings.json").write_text(json.dumps(config, indent=2), encoding="utf-8")
        env = {key: value for key, value in os.environ.items()
               if not key.lower().startswith(("lakona__", "connectionstrings__", "aspnetcore_", "dotnet_environment"))}
        env["PROBE_DIRECTORY"] = str(self.root)
        if host_deadline is not None:
            env["DOTNET_SHUTDOWNTIMEOUTSECONDS"] = str(host_deadline)
            env["shutdownTimeoutSeconds"] = str(host_deadline)
        options = {}
        if os.name == "nt":
            startup = subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow = subprocess.SW_HIDE
            options = {"creationflags": subprocess.CREATE_NEW_CONSOLE, "startupinfo": startup}
        else:
            options = {"start_new_session": True}
        self.out = (self.root / "stdout.log").open("wb")
        self.err = (self.root / "stderr.log").open("wb")
        self.process = subprocess.Popen(
            ["dotnet", str(self.app / "Lakona.Game.ProcessTests.App.dll")],
            cwd=self.app, env=env, stdout=self.out, stderr=self.err, **options)
        self.interrupted = False
        run.nodes.append(self)
        if wait_ready:
            self.await_ready(run)

    def await_ready(self, run):
        eventually(self.ready, f"{self.name} Ready", 60)
        self.identity = self.request("view")
        require(self.identity["Pid"] == self.process.pid and self.identity["Node"] == self.name,
                f"Probe answered by the wrong process: {self.identity}")
        run.result["processes"].append({
            "node": self.name, "pid": self.process.pid, "incarnation": self.identity["Incarnation"],
            "http": self.http, "health": self.health, "tcp": self.cluster,
        })
        print(f"Ready {self.name} pid={self.process.pid} incarnation={self.identity['Incarnation']}", flush=True)

    def alive(self):
        require(self.process.poll() is None,
                f"{self.name} exited unexpectedly: {self.process.returncode}; {self.root / 'stderr.log'}")

    def ready(self):
        self.alive()
        try:
            with urllib.request.urlopen(
                    f"http://127.0.0.1:{self.health}/_lakona/health/ready", timeout=2) as response:
                return json.load(response).get("succeeded", False)
        except urllib.error.HTTPError as error:
            if error.code == 503:
                return False
            raise

    def request(self, action, **body):
        self.alive()
        request = urllib.request.Request(
            f"http://127.0.0.1:{self.http}/probe/{action}", data=json.dumps(body).encode(),
            headers={"Content-Type": "application/json"}, method="POST")
        with urllib.request.urlopen(request, timeout=70) as response:
            return json.load(response)

    def events(self, kind=None):
        path = self.root / "events.jsonl"
        if not path.exists():
            return []
        # An append may be in progress while polling. Only consume complete lines.
        text = path.read_text(encoding="utf-8")
        lines = text.splitlines() if text.endswith("\n") else text.splitlines()[:-1]
        values = [json.loads(line) for line in lines]
        return [event for event in values if kind is None or event["Kind"] == kind]

    def release(self, name):
        (self.root / ("release-" + name)).touch()

    def interrupt(self):
        self.alive()
        send_interrupt(self.process.pid)
        self.interrupted = True

    def stopped(self, *, expect_clean_logs=True):
        code = self.process.wait(timeout=60)
        self.out.flush()
        self.err.flush()
        require(code == 0, f"{self.name} exit code {code}")
        withdrawal, = self.events("withdrawal-result")
        require(withdrawal["Value"] == {"AdmissionClosed": True, "Drain": "Completed",
                                        "Stopping": "Confirmed", "Dead": "Confirmed"},
                f"{self.name} exited without a confirmed handoff: {withdrawal}")
        require(not (self.root / "stderr.log").read_text(encoding="utf-8").strip(),
                f"{self.name} wrote stderr")
        stdout = (self.root / "stdout.log").read_text(encoding="utf-8")
        if expect_clean_logs:
            require("fail:" not in stdout and "warn:" not in stdout,
                    f"{self.name} logged a warning/error; see stdout.log")

    def fenced(self, expected_reason):
        code = self.process.wait(timeout=60)
        reason, = self.events("shutdown-reason")
        withdrawal, = self.events("withdrawal-result")
        require(code == 0 and reason["Value"]["Reason"] == expected_reason,
                f"Expected self-stop after {expected_reason}: exit={code}, reason={reason}")
        require(withdrawal["Value"] == {"AdmissionClosed": True, "Drain": "Completed",
                                        "Stopping": "NotAttempted", "Dead": "NotAttempted"},
                f"Incorrect withdrawal after loss of membership: {withdrawal}")
        return {"pid": self.process.pid, "reason": reason, "withdrawal": withdrawal, "exit_code": code}


class Run:
    def __init__(self, repo):
        self.repo = repo
        base = repo / "artifacts/shutdown-processes"
        self.root = base / (time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:6])
        self.root.mkdir(parents=True)
        self.app = base / "build/bin/Lakona.Game.ProcessTests.App/release"
        self.hotfix = base / "build/bin/Lakona.Game.ProcessTests.Hotfix/release"
        self.nodes = []
        self.container_name = "lakona-shutdown-process-" + uuid.uuid4().hex
        self.container = None
        self.expected = {}
        self.result = {"passed": False, "processes": [], "handoffs": [], "traffic": [],
                       "signal": "CTRL_C_EVENT" if os.name == "nt" else "SIGINT"}
        self.result["server_dll_sha256"] = hashlib.sha256((self.app / "Lakona.Game.Server.dll").read_bytes()).hexdigest()

    def start_database(self):
        schema = self.repo / "src/Lakona.Game.Clustering.Postgres/database/postgresql/membership.sql"
        self.container = subprocess.run([
            "docker", "run", "-d", "--rm", "--name", self.container_name,
            "--label", f"lakona.process-test={self.container_name}",
            "-p", "127.0.0.1::5432", "-e", "POSTGRES_HOST_AUTH_METHOD=trust",
            "-e", "POSTGRES_USER=lakona", "-e", "POSTGRES_DB=shutdown",
            "--mount", f"type=bind,source={schema},target=/docker-entrypoint-initdb.d/membership.sql,readonly",
            "postgres:18-alpine"], check=True, capture_output=True, text=True, timeout=180).stdout.strip()
        self.verify_database_owner()
        endpoint = subprocess.check_output(["docker", "port", self.container, "5432/tcp"], text=True).strip()
        port = int(endpoint.rsplit(":", 1)[1])
        eventually(lambda: subprocess.run([
            "docker", "exec", self.container, "psql", "-U", "lakona", "-d", "shutdown", "-tAc",
            "select count(*) from lakona_membership_member"], capture_output=True, timeout=5).returncode == 0,
            "PostgreSQL schema initialization", 45)
        return f"Host=127.0.0.1;Port={port};Database=shutdown;Username=lakona"

    def verify_database_owner(self):
        details, = json.loads(subprocess.check_output(["docker", "inspect", self.container], timeout=10))
        require(details["Id"] == self.container and
                details["Config"]["Labels"].get("lakona.process-test") == self.container_name,
                "Refusing to operate on a database outside this process-test run")

    def database_command(self, database, statement):
        self.verify_database_owner()
        return subprocess.check_output([
            "docker", "exec", self.container, "psql", "-X", "-v", "ON_ERROR_STOP=1",
            "-U", "lakona", "-d", database, "-tAc", statement], text=True, timeout=15)

    def membership_rows(self):
        return json.loads(self.database_command("shutdown", """
            SELECT coalesce(json_agg(json_build_object(
                'node', node_id, 'incarnation', node_incarnation, 'status', status)), '[]'::json)
            FROM lakona_membership_member
        """))

    @contextmanager
    def unavailable_membership(self):
        # Only disconnect this run's dedicated database. Peer TCP stays up.
        try:
            self.database_command("postgres", "ALTER DATABASE shutdown ALLOW_CONNECTIONS false")
            self.database_command("postgres", """
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = 'shutdown'
            """)
            yield
        finally:
            self.database_command("postgres", "ALTER DATABASE shutdown ALLOW_CONNECTIONS true")

    def converge(self, nodes):
        expected = {owner_key(node.identity): node.role == "worker" for node in nodes}

        def converged():
            snapshots = [node.request("view") for node in nodes]
            table = nodes[0].request("table")
            if views_match(expected, snapshots, table):
                return {"views": snapshots, "table": table["Table"],
                        "cluster": table["Cluster"], "version": table["View"]}

        evidence = eventually(converged, f"all process views and committed membership converge on {expected}", 60)
        self.result.setdefault("convergence", []).append(evidence)
        return evidence["table"]

    def expect(self, request, claim, outcome="completed"):
        require(request not in self.expected, f"Duplicate request id {request}")
        owner, = [node for node in self.nodes if owner_key(node.identity) == owner_key(claim)]
        self.expected[request] = ({**claim, "Pid": owner.process.pid}, outcome)

    def check_journal(self):
        events = sorted([event for node in self.nodes for event in node.events()], key=lambda item: item["Ticks"])
        (self.root / "merged-events.json").write_text(json.dumps(events, indent=2), encoding="utf-8")
        (self.root / "expected.json").write_text(json.dumps(self.expected, indent=2), encoding="utf-8")
        audit_requests(events, self.expected)
        self.result["verified_requests"] = len(self.expected)

    def lookup(self, nodes, expected):
        observed = [node.request("lookup") for node in nodes]
        require(all(item == expected for item in observed), f"Directory changed: {observed}, expected {expected}")
        return observed

    def traffic(self, callers, expected, label, count=96):
        requests = [f"{label}-{i}" for i in range(count)]
        for request in requests:
            self.expect(request, expected)
        with concurrent.futures.ThreadPoolExecutor(max_workers=12) as pool:
            futures = [pool.submit(callers[i % len(callers)].request, "call", requestId=request)
                       for i, request in enumerate(requests)]
            replies = [future.result() for future in futures]
        require([reply["RequestId"] for reply in replies] == requests, "Reply ids did not match their requests")
        require(all(all(reply[key] == expected[key] for key in ("Node", "Incarnation", "Activation"))
                    for reply in replies), "Traffic executed on a different activation")
        counts = sorted(reply["Count"] for reply in replies)
        require(counts == list(range(counts[0], counts[0] + count)), "Counter gap/duplicate under concurrency")
        self.result["traffic"].append({"label": label, "requests": count, "activation": expected,
                                       "first_count": counts[0], "last_count": counts[-1]})
        self.lookup(callers, expected)

    def handoff(self, gateway, old, survivor, initial, label, hold_call=False):
        (old.root / "hold-stop").touch()
        held = None
        pool = concurrent.futures.ThreadPoolExecutor(max_workers=1)
        try:
            if hold_call:
                self.expect(label + "-held", initial)
                self.expect(label + "-rejected", initial, "rejected")
                held = pool.submit(gateway.request, "call", requestId=label + "-held", hold=True)
                eventually(lambda: any(event["Value"]["RequestId"] == label + "-held"
                                       for event in old.events("execute-enter")), "in-flight call entered")
            old.interrupt()
            if held:
                # Observe NotReady while the call is still blocked. Membership
                # must remain Active until admitted work has drained.
                eventually(lambda: not old.ready(), "old node closed readiness")
                snapshot = gateway.request("table")
                require(any(entry["Node"] == old.name and entry["Incarnation"] == initial["Incarnation"]
                            and entry["Status"] == "Active" for entry in snapshot["Table"]),
                        "Stopping was published before admitted work drained")
                require(not held.done(), "Held request was abandoned")
                require(not old.events("stop-enter"), "ActorStop ran before admitted work drained")
                # An attempted new call while old work drains must not execute.
                try:
                    gateway.request("call", requestId=label + "-rejected")
                except urllib.error.HTTPError as error:
                    rejection = json.load(error)
                    require(error.code == 503 and rejection.get("Error") == "ActorBackpressureException"
                            and "Distributed work admission is closed" in rejection.get("Message", ""),
                            f"Expected fenced target rejection, got {error.code}: {rejection}")
                    self.result["drain_rejection"] = {"http": error.code, "body": rejection}
                else:
                    raise AssertionError("Old node accepted new work after shutdown began")
                old.release("call")
                reply = held.result(timeout=15)
                require(reply["RequestId"] == label + "-held" and owner_key(reply) == owner_key(initial)
                        and reply["Activation"] == initial["Activation"], "Held call moved activation")
            eventually(lambda: old.events("stop-enter"), "old ActorStop barrier")
            self.converge([gateway, survivor])
            snapshot = gateway.request("table")
            require(any(entry["Node"] == old.name and entry["Incarnation"] == initial["Incarnation"]
                        and entry["Status"] == "Stopping" for entry in snapshot["Table"]),
                    "Old incarnation was not committed Stopping")
            # Concurrent Ensures from independent processes must agree on one winner.
            with concurrent.futures.ThreadPoolExecutor(max_workers=8) as creators:
                futures = [creators.submit(node.request, "ensure") for node in [gateway, survivor] * 8]
                placements = [future.result() for future in futures]
            replacement = placements[0]
            require(all(value == replacement for value in placements), "Concurrent placement produced multiple claims")
            require(replacement["Node"] == survivor.name and replacement["Activation"] != initial["Activation"],
                    "Replacement did not move to survivor")
            require(replacement["Incarnation"] == survivor.identity["Incarnation"], "Wrong owner incarnation")
            old.alive()
            require(not old.events("release-enter"), "Old cleanup was not delayed until after replacement")
            self.traffic([gateway, survivor], replacement, label + "-before-release")
            require(gateway.request("release", claim=initial)["Released"] is False,
                    "Stale directory release removed replacement")
            before = self.lookup([gateway, survivor], replacement)
            old.release("stop")
            old.stopped()
            releases = old.events("release-exit")
            require(len(releases) == 1 and releases[0]["Value"]["Activation"] == initial["Activation"]
                    and releases[0]["Value"]["Incarnation"] == initial["Incarnation"]
                    and releases[0]["Value"]["Released"] is False,
                    f"Real old catalog cleanup did not conditionally reject stale claim: {releases}")
            after = self.lookup([gateway, survivor], replacement)
            require(before == after, "Old shutdown erased or recreated the new claim")
            self.traffic([gateway, survivor], replacement, label + "-after-release")
            self.result["handoffs"].append({
                "label": label, "old": initial, "new": replacement,
                "concurrent_ensure_count": len(placements), "actual_old_release": releases[0],
                "before": before, "after": after, "exit_code": old.process.returncode,
            })
            print(f"PASS {label}: replacement survived old process release and exit", flush=True)
            return replacement
        finally:
            old.release("call")
            old.release("stop")
            pool.shutdown(wait=True)

    def audit(self):
        events = sorted([event for node in self.nodes for event in node.events()], key=lambda event: event["Ticks"])
        executing = {}
        completed = set()
        starts = []
        stops = []
        for event in events:
            kind, value = event["Kind"], event["Value"]
            if kind == "actor-start":
                starts.append(value["Activation"])
            elif kind == "stop-exit":
                stops.append(value["Activation"])
            elif kind == "execute-enter":
                request = value["RequestId"]
                require(not executing, f"Overlapping Actor execution across processes: {executing}, {value}")
                require(request not in completed, f"Request executed more than once: {request}")
                executing[request] = value["Activation"]
            elif kind == "execute-exit":
                request = value["RequestId"]
                require(executing.pop(request) == value["Activation"], "Execution switched activation")
                completed.add(request)
        require(not executing, "Unfinished Actor request")
        require(len(starts) == 3 and len(set(starts)) == 3, f"Unexpected extra activation(s): {starts}")
        require(sorted(starts) == sorted(stops), "ActorStop missing or duplicated")
        expected_count = sum(item["requests"] for item in self.result["traffic"]) + 1
        require(len(completed) == expected_count, f"Execution journal count {len(completed)} != {expected_count}")
        require(not any(request.endswith("-rejected") for request in completed), "Rejected request executed")
        self.result["execution_audit"] = {
            "unique_executed_requests": len(completed), "activations": starts,
            "overlapping_executions": 0, "duplicate_executions": 0,
            "actor_stop_count": len(stops),
        }

    def start_cluster(self, connection, suffix=""):
        nodes = [Node(self, name, role, connection, suffix) for name, role in (
            ("gateway", "gateway"), ("worker-a", "worker"), ("worker-b", "worker"))]
        self.converge(nodes)
        return nodes

    @staticmethod
    def stop_after_fault(nodes):
        for node in nodes:
            node.interrupt()
            # Surviving processes may have logged the injected peer/database failure.
            node.stopped(expect_clean_logs=False)

    def replace_owner(self, *, crash):
        connection = self.start_database()
        gateway, old, other = self.start_cluster(connection)
        initial = gateway.request("ensure")
        require(owner_key(initial) == owner_key(old.identity), f"Wrong initial owner {initial}")
        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
            held = pool.submit(gateway.request, "call", requestId="old-held", hold=True)
            try:
                eventually(lambda: old.events("execute-enter"), "old process entered the held call")
                if crash:
                    # This exact child belongs to the fixture. Its death must never
                    # count as a confirmed drain, ActorStop or a successful reply.
                    old.process.kill()
                    require(old.process.wait(timeout=15) != 0, "Fault injection failed")
                    require(not old.events("stop-enter") and not old.events("withdrawal-result"),
                            "Crash unexpectedly went through graceful shutdown")
                    try:
                        held.result(timeout=20)
                    except urllib.error.HTTPError as error:
                        failure = json.load(error)
                        require(error.code == 503 and failure.get("Error") == "NodeUnavailableException",
                                f"Unexpected interrupted response {error.code}: {failure}")
                        self.result["interrupted"] = failure
                        self.expect("old-held", initial, "interrupted")
                    else:
                        raise AssertionError("Interrupted request returned success")
                    active = [gateway, other]
                    target = other
                else:
                    target = Node(self, old.name, "worker", connection, "-restart")
                    active = [gateway, other, target]

                table = self.converge(active)
                require(any(owner_key(row) == owner_key(initial) and row["Status"] == "Dead" for row in table),
                        f"Original owner still authoritative: {table}")
                if not crash:
                    eventually(lambda: not old.ready(), "superseded process fenced while call remained in flight")
                before = len(gateway.events("placement"))
                replacement = gateway.request("ensure")
                choices = gateway.events("placement")[before:]
                candidates = sorted(node.name for node in active if node.role == "worker")
                require(choices and all(item["Value"] == {"Candidates": candidates, "Selected": target.name}
                                        for item in choices), f"Unexpected placement candidates: {choices}")
                require(owner_key(replacement) == owner_key(target.identity)
                        and initial["Activation"] != replacement["Activation"], f"Invalid new claim {replacement}")
                self.traffic([gateway, other], replacement, "new-owner", 24)
                if crash:
                    restarted = Node(self, old.name, "worker", connection, "-restart")
                    active.append(restarted)
                    self.converge(active)
                    require(restarted.request("ensure") == replacement, "Restart stole live survivor claim")
                else:
                    old.alive()
                    require(not held.done() and not old.events("execute-exit"),
                            "Old call was no longer held when the new owner served traffic")
                    old.release("call")
                    reply = held.result(timeout=20)
                    require(owner_key(reply) == owner_key(initial) and reply["Activation"] == initial["Activation"]
                            and reply["RequestId"] == "old-held", f"Old request was replayed: {reply}")
                    self.expect("old-held", initial)
                    self.result["superseded"] = old.fenced("IdentityLost")
                    require(not old.events("release-enter") and not old.events("release-exit"),
                            "Superseded process attempted directory cleanup")
                    stop, = old.events("stop-exit")
                    require(stop["Value"]["Activation"] == initial["Activation"],
                            "Superseded process failed to retire its own cell")
            finally:
                old.release("call")
        require(gateway.request("release", claim=initial)["Released"] is False,
                "A retired owner removed the replacement")
        self.lookup(active, replacement)
        self.traffic(active, replacement, "after-restart", 12)
        self.stop_after_fault(active)

    def membership_outage(self):
        connection = self.start_database()
        original = self.start_cluster(connection)
        gateway, old, _ = original
        initial = gateway.request("ensure")
        self.traffic([gateway], initial, "warm", 1)
        with self.unavailable_membership():
            # Wait for real maintenance failures, not a fixed sleep that might
            # end before the first refresh. Keep the route warm within grace.
            def observed_failure(node):
                return "Membership refresh failed" in (node.root / "stdout.log").read_text(encoding="utf-8")

            eventually(lambda: all(observed_failure(node) for node in original), "all observers saw table outage")
            reply = gateway.request("call", requestId="during-outage")
            self.expect("during-outage", initial)
            require(owner_key(reply) == owner_key(initial) and reply["Activation"] == initial["Activation"]
                    and reply["RequestId"] == "during-outage", f"Cached route changed during outage: {reply}")
        self.converge(original)
        self.traffic([gateway], initial, "after-short-outage", 2)
        with self.unavailable_membership():
            self.result["fenced"] = [node.fenced("SafetyWindowExpired") for node in original]
        stop, = old.events("stop-exit")
        require(stop["Value"]["Activation"] == initial["Activation"] and not old.events("release-enter")
                and not old.events("release-exit"), "Expired owner attempted directory release during shutdown")
        rows = self.membership_rows()
        self.result["before_cold_restart"] = rows
        require(len(rows) == len(original) and all(row["status"] == 1 for row in rows),
                f"Unavailable table recorded graceful withdrawal: {rows}")

        # All three stale Active rows must be superseded before startup's
        # two-way connectivity test can complete. Launch before waiting.
        restarted = [Node(self, node.name, role, connection, "-new", wait_ready=False)
                     for node, role in ((old, "worker"), (original[2], "worker"), (gateway, "gateway"))]
        for node in restarted:
            node.await_ready(self)
        table = self.converge(restarted)
        require({owner_key(row) for row in table if row["Status"] == "Dead"} ==
                {owner_key(node.identity) for node in original}, f"Retired identities not fenced: {table}")
        recovered = restarted[-1].request("ensure")
        require(owner_key(recovered) == owner_key(restarted[0].identity)
                and recovered["Activation"] != initial["Activation"], f"Stale claim reused: {recovered}")
        self.traffic(restarted, recovered, "cold-recovery", 12)
        self.stop_after_fault(restarted)

    def expired_drain(self):
        connection = self.start_database()
        gateway = Node(self, "gateway", "gateway", connection)
        old = Node(self, "worker-a", "worker", connection, host_deadline=90)
        other = Node(self, "worker-b", "worker", connection)
        self.converge([gateway, old, other])
        initial = gateway.request("ensure")
        require(initial["Node"] == old.name, "Expected worker-a to hold the initial activation")
        self.lookup([gateway, other], initial)

        def read_owner():
            return next(row for row in gateway.request("table")["Table"]
                        if row["Incarnation"] == initial["Incarnation"] and row["Node"] == old.name)

        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
            self.expect("timeout-rejected", initial, "rejected")
            held = pool.submit(gateway.request, "call", requestId="timeout-held", hold=True)
            try:
                eventually(lambda: old.events("execute-enter"), "method entered on the retiring process")
                old.interrupt()
                # Neither a client timeout nor a NotReady response proves the drain ended.
                drain = eventually(lambda: old.events("drain-result"), "terminal drain decision", 50)[0]
                require(drain["Value"]["Drain"] == "TimedOut" and drain["Value"]["AdmissionClosed"],
                        f"Did not exercise a timed-out drain: {drain}")
                require(read_owner()["Status"] == "Active", "Timed-out owner published a handoff")
                try:
                    other.request("call", requestId="timeout-rejected")
                except urllib.error.HTTPError as error:
                    rejection = json.load(error)
                    require(error.code == 503 and rejection.get("Error") == "ActorBackpressureException"
                            and "Distributed work admission is closed" in rejection.get("Message", ""),
                            f"Expected admission refusal, got {error.code}: {rejection}")
                else:
                    raise AssertionError("A second request ran before the old method returned")
                self.lookup([gateway, other], initial)
                old.alive()
                require(not old.events("execute-exit") and not old.events("stop-enter"), "Old work ended too early")
                require(not other.events("actor-start") and not other.events("execute-enter"),
                        "A replacement was activated before old work ended")
                require(read_owner()["Status"] == "Active", "A later stage bypassed the failed drain")
                self.result["drain_timeout"] = {"drain": drain, "refusal": rejection, "owner": initial}
            finally:
                old.release("call")
            try:
                reply = held.result(timeout=15)
                require(reply["RequestId"] == "timeout-held" and owner_key(reply) == owner_key(initial)
                        and reply["Activation"] == initial["Activation"], "Held call moved to another activation")
                self.expect("timeout-held", initial)
            except urllib.error.HTTPError as error:
                late = json.load(error)
                require(error.code == 503 and late.get("Error") == "ActorCallTimeoutException",
                        f"Unexpected held request failure: {error.code}, {late}")
                self.result["drain_timeout"]["late_reply"] = late
                self.expect("timeout-held", initial, "completed-no-reply")

        code = old.process.wait(timeout=45)
        stderr = (old.root / "stderr.log").read_text(encoding="utf-8")
        require(code != 0 and "Distributed work did not drain" in stderr,
                f"The drain failure must reach the host. Exit code {code}, see {old.root}")
        finished, = old.events("execute-exit")
        withdrawal, = old.events("withdrawal-result")
        require(drain["Ticks"] < finished["Ticks"] <= withdrawal["Ticks"],
                "No evidence that the same execution outlived the drain deadline")
        require(withdrawal["Value"] == {"AdmissionClosed": True, "Drain": "TimedOut",
                                        "Stopping": "NotAttempted", "Dead": "NotAttempted"},
                f"Final cleanup overrode the unsuccessful drain: {withdrawal}")
        require(read_owner()["Status"] == "Active", "Unconfirmed old incarnation claimed a graceful shutdown")
        require(sum(len(node.events("execute-enter")) for node in self.nodes) == 1, "Unexpected business execution")
        self.result["drain_timeout"].update(exit_code=code, finished=finished, withdrawal=withdrawal)

        # Only a later same-name join, after the failed owner has exited,
        # supersedes the old incarnation and permits a fresh activation.
        restarted = Node(self, old.name, "worker", connection, "-restart")
        self.converge([gateway, other, restarted])
        require(read_owner()["Status"] == "Dead", "Restart did not fence the old identity")
        recovered = gateway.request("ensure")
        require(recovered["Activation"] != initial["Activation"] and
                recovered["Incarnation"] != initial["Incarnation"], "Recovery reused the expired identity")
        self.traffic([gateway, other], recovered, "after-expiry", 12)
        self.result["drain_timeout"]["recovered"] = recovered
        for node in [gateway, other, restarted]:
            node.interrupt()
            node.stopped()
        print("PASS expired drain: held work retained ownership until exit and replacement", flush=True)

    def execute(self):
        connection = self.start_database()
        gateway = Node(self, "gateway", "gateway", connection)
        first = Node(self, "worker-a", "worker", connection)
        second = Node(self, "worker-b", "worker", connection)
        self.converge([gateway, first, second])
        initial = gateway.request("ensure")
        require(initial["Node"] == first.name, "Initial placement must use worker-a")
        self.lookup([gateway, first, second], initial)
        self.traffic([gateway, second], initial, "initial")
        replacement = self.handoff(gateway, first, second, initial, "a-to-b", hold_call=True)
        restarted = Node(self, "worker-a", "worker", connection, "-restart")
        require(first.identity["Incarnation"] != restarted.identity["Incarnation"], "Restart reused incarnation")
        self.converge([gateway, second, restarted])
        require(restarted.request("ensure") == replacement, "Joining old NodeId stole live activation")
        self.lookup([gateway, second, restarted], replacement)
        final = self.handoff(gateway, second, restarted, replacement, "b-to-new-a")
        # Replay the original incarnation's release after the same NodeId now
        # owns a new activation. Stable node names must never authorize cleanup.
        same_node_release = gateway.request("release", claim=initial)
        require(same_node_release["Released"] is False, "Old incarnation erased same-node replacement")
        # Isolate the incarnation condition by deliberately reusing the new activation ID.
        reused = gateway.request("release", claim={**initial, "Activation": final["Activation"]})
        require(reused["Released"] is False, "Old incarnation released a reused activation ID")
        self.lookup([gateway, restarted], final)
        self.result["same_node_old_incarnation_replay"] = {
            "old": initial, "new": final, "result": same_node_release, "reused_id": reused,
        }
        gateway.interrupt()
        gateway.stopped()
        self.converge([restarted])
        self.lookup([restarted], final)
        self.traffic([restarted], final, "last-active", 32)
        restarted.interrupt()
        restarted.stopped()
        last_releases = restarted.events("release-exit")
        require(len(last_releases) == 1 and last_releases[0]["Value"]["Activation"] == final["Activation"]
                and last_releases[0]["Value"]["Incarnation"] == final["Incarnation"]
                and last_releases[0]["Value"]["Released"] is True,
                "Last Active node did not finish its exact release on the empty ring")
        self.result["last_active_release"] = last_releases[0]
        self.audit()
        # Read the final committed state after all hosts have exited.
        self.result["final_membership"] = self.membership_rows()
        require(len(self.result["final_membership"]) == 4 and all(row["status"] == 3 for row in self.result["final_membership"]),
                "Not all process incarnations committed Dead")

    def cleanup(self):
        errors = []
        for node in reversed(self.nodes):
            node.release("call")
            node.release("stop")
        for node in reversed(self.nodes):
            try:
                if node.process.poll() is None:
                    if not node.interrupted:
                        node.interrupt()
                    node.process.wait(timeout=60)
            except Exception as error:
                errors.append(f"{node.name}: {error}")
            node.out.close()
            node.err.close()
        # Keep dependencies alive if a shutdown is stuck, and report it as a failure.
        if self.container and all(node.process.poll() is not None for node in self.nodes):
            try:
                self.verify_database_owner()
                try:
                    logs = subprocess.check_output(["docker", "logs", self.container], stderr=subprocess.STDOUT)
                    (self.root / "postgres.log").write_bytes(logs)
                    if "final_membership" not in self.result:
                        self.result["final_membership"] = self.membership_rows()
                finally:
                    subprocess.run(["docker", "stop", self.container], check=True, capture_output=True, timeout=30)
                    self.result["database_removed_after_hosts_exited"] = True
            except Exception as error:
                errors.append(f"PostgreSQL cleanup: {error}")
        if errors:
            self.result["passed"] = False
            self.result["cleanup_errors"] = errors
        self.result["exit_codes"] = {node.root.name: node.process.poll() for node in self.nodes}
        (self.root / "result.json").write_text(json.dumps(self.result, indent=2), encoding="utf-8")
        print(f"Evidence: {self.root}", flush=True)


SCENARIOS = {
    "graceful": Run.execute,
    "timeout": Run.expired_drain,
    "crash": lambda run: run.replace_owner(crash=True),
    "replacement": lambda run: run.replace_owner(crash=False),
    "outage": Run.membership_outage,
}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--repository", type=Path)
    parser.add_argument("--signal", type=int)
    parser.add_argument("--scenario", choices=["all", *SCENARIOS], default="all")
    args = parser.parse_args()
    if args.signal:
        windows_signal(args.signal)
        return 0
    success = True
    for scenario in (SCENARIOS if args.scenario == "all" else [args.scenario]):
        run = Run(args.repository.resolve())
        run.result["scenario"] = scenario
        try:
            SCENARIOS[scenario](run)
            run.check_journal()
            run.result["passed"] = True
            print(f"PASS {scenario}: verified {len(run.expected)} request outcomes", flush=True)
        except Exception:
            run.result["passed"] = False
            run.result["error"] = traceback.format_exc()
            print(run.result["error"], file=sys.stderr, flush=True)
        finally:
            run.cleanup()
        print(json.dumps(run.result, indent=2), flush=True)
        success &= run.result["passed"]
    return 0 if success else 1


if __name__ == "__main__":
    sys.exit(main())
