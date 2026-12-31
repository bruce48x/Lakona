"""Exercise an extracted full server package using only candidate Lakona packages."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import contextlib
import hashlib
import http.client
import json
import os
from pathlib import Path
import platform
import signal
import socket
import subprocess
import tempfile
import threading
import time
import xml.etree.ElementTree as ET
import zipfile


# A non-default value exposes a host or packager silently falling back to the template tag.
BUILD_TAG = "PackageSmoke17"


def require(condition: bool, message: str) -> None:
    if not condition:
        raise RuntimeError(message)


def write_config(path: Path, feed: Path, dependencies: list[str]) -> None:
    root = ET.Element("configuration")
    sources = ET.SubElement(root, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(root, "packageSourceMapping")
    ET.SubElement(mapping, "clear")
    for index, source in enumerate([str(feed), *dependencies]):
        key = f"feed{index}"
        ET.SubElement(sources, "add", key=key, value=source)
        entry = ET.SubElement(mapping, "packageSource", key=key)
        ET.SubElement(entry, "package", pattern="Lakona.*" if index == 0 else "*")
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def run_process(args: list, cwd: Path, env: dict, log: Path):
    with log.open("wb") as output:
        return subprocess.Popen(
            args, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT,
            start_new_session=os.name != "nt", creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )


def stop(process: subprocess.Popen, *, standalone: bool = False) -> None:
    if process.poll() is not None:
        return
    if os.name == "nt":
        if standalone:
            process.terminate()
        else:
            try:
                subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], check=True,
                               timeout=10, capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
            except (OSError, subprocess.SubprocessError):
                process.kill()
                process.wait(timeout=10)
                raise
    else:
        with contextlib.suppress(ProcessLookupError):
            os.killpg(process.pid, signal.SIGTERM)
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        if os.name == "nt":
            process.kill()
        else:
            os.killpg(process.pid, signal.SIGKILL)
        process.wait(timeout=10)


def run(args: list, cwd: Path, env: dict, log: Path, *, timeout: int = 180) -> str:
    print(f"Running {log.stem} ...", flush=True)
    proc = run_process(args, cwd, env, log)
    try:
        code = proc.wait(timeout)
    finally:
        stop(proc)
    output = log.read_text(encoding="utf-8-sig", errors="replace")
    require(code == 0, f"{log.name} exited with {code}\n{output[-4000:]}")
    return output


def ports() -> tuple[int, int, int]:
    with contextlib.ExitStack() as stack:
        sockets = [stack.enter_context(socket.socket()) for _ in range(3)]
        for item in sockets:
            item.bind(("127.0.0.1", 0))
        return tuple(item.getsockname()[1] for item in sockets)


def get(admin: int, path: str) -> tuple[int, bytes]:
    connection = http.client.HTTPConnection("127.0.0.1", admin, timeout=2)
    try:
        connection.request("GET", "/_lakona/" + path)
        response = connection.getresponse()
        return response.status, response.read()
    finally:
        connection.close()


def verify_version(folder: Path, version: str) -> None:
    require((folder / "READY").is_file(), f"Missing READY in {folder}")
    manifest = load(folder / "hotfix.json")
    require(manifest["version"] == version, "Installed version differs from its manifest")
    require(manifest["buildTag"] == BUILD_TAG, f"Incorrect build tag in Hotfix version {version}")
    entries = {}
    for line in (folder / "checksums.sha256").read_text(encoding="utf-8-sig").splitlines():
        digest, name = line.split(maxsplit=1)
        require(name not in entries, f"Duplicate checksum for {name}")
        entries[name] = digest.lower()
    paths = {f.relative_to(folder).as_posix() for f in folder.rglob("*") if f.is_file()}
    require({"hotfix.json", manifest["assembly"]} <= entries.keys(), "Incomplete Hotfix checksum list")
    require(paths == entries.keys() | {"READY", "checksums.sha256"}, "Incomplete or extra installed files")
    for name, checksum in entries.items():
        require(hashlib.sha256((folder / name).read_bytes()).hexdigest() == checksum,
                f"Changed installed file {name}")


def install_concurrently(tool: Path, project: Path, root: Path, env: dict) -> str:
    work = root.parent
    run([tool, "hotfix", "pack"], project, env, work / "pack-hotfix.log", timeout=300)
    package, = (project / "Server/Build").glob("Server.Hotfix-*.zip")
    with zipfile.ZipFile(package) as archive:
        version = json.loads(archive.read("hotfix.json"))["version"]
        expected = archive.read("checksums.sha256")
    install = root / "hotfix"
    target = install / "versions" / version
    require(not target.exists(), "Expected a fresh version for concurrent first installation")
    pointer = (install / "current.txt").read_bytes()
    start = threading.Barrier(4, timeout=15)

    def installer(index: int) -> None:
        if index < start.parties:
            start.wait()
        run([tool, "hotfix", "install", package, "--root", install], project, env, work / f"install-{index}.log")
        verify_version(target, version)
        require((target / "checksums.sha256").read_bytes() == expected, "Installed a different version tree")

    with ThreadPoolExecutor(max_workers=start.parties) as pool:
        list(pool.map(installer, range(start.parties)))
    verify_version(target, version)
    installer(start.parties)
    require((install / "current.txt").read_bytes() == pointer, "Installation unexpectedly activated a version")
    return version


def boot(root: Path, project: Path, env: dict, label: str, version: str,
         *, activate: tuple[Path, str] | None = None) -> None:
    endpoint, admin, cluster = ports()
    # Isolate only the loopback listeners. In particular, never force a Hotfix mode.
    node = dict(env, Lakona__Endpoints__0__Port=str(endpoint), Lakona__Management__Http__Port=str(admin),
                Lakona__Cluster__Endpoint=f"tcp://127.0.0.1:{cluster}")
    app = root / ("Server.App.exe" if os.name == "nt" else "Server.App")
    log = root.parent / f"{label}.log"
    proc = run_process([app], root, node, log)
    try:
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline and proc.poll() is None:
            try:
                if get(admin, "health/ready")[0] == 200:
                    break
            except (OSError, http.client.HTTPException):
                pass
            time.sleep(0.1)
        else:
            raise RuntimeError(f"Package did not become ready\n{log.read_text(errors='replace')[-3500:]}")
        code, body = get(admin, "hotfix/status")
        require(code == 200, f"Status endpoint returned {code}")
        status = {key.lower(): value for key, value in json.loads(body).items()}
        require(status["buildtag"] == BUILD_TAG, f"Running host reports an unexpected tag: {status}")
        require(status["debugwatcher"].lower() == "off", "Development watcher enabled in full package")
        require(status["currentpointerversion"] == status["loadedversion"] == version,
                f"Expected installed version {version}, got {status}")
        require(status["methodcount"] > 0, "No generated business methods loaded")
        client = project / "Client/bin/Release/net10.0/Client.dll"
        result = run(["dotnet", client, "smoke", "--port", str(endpoint)], project, env,
                     root.parent / f"{label}-client.log", timeout=45)
        require("Smoke succeeded." in result, f"Client did not confirm the smoke scenario: {result[-800:]}")
        print(f"{label}: version={version}  {result.strip()}", flush=True)
        if activate:
            tool, next_version = activate
            run([tool, "hotfix", "activate", next_version, "--server", f"http://127.0.0.1:{admin}",
                 "--expected-current-version", version], project, env, root.parent / "activate.log")
            code, body = get(admin, "hotfix/status")
            active = {key.lower(): value for key, value in json.loads(body).items()}
            require(code == 200 and active["currentpointerversion"] == active["loadedversion"] == next_version,
                    f"New version was not activated: {active}")
        require(proc.poll() is None, "Server exited during smoke test")
    finally:
        stop(proc, standalone=True)


def host_rid() -> str:
    system = {"Windows": "win", "Linux": "linux", "Darwin": "osx"}[platform.system()]
    arch = {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64", "arm64": "arm64"}[platform.machine().lower()]
    return f"{system}-{arch}"


def verify_install(package: Path, candidate: Path) -> None:
    require(candidate.is_file() and package.read_bytes() == candidate.read_bytes(),
            f"Restore did not consume the release candidate for {package.name}")
    with zipfile.ZipFile(candidate) as archive:
        for name in archive.namelist():
            if name.startswith(("tools/", "lib/", "runtimes/")) and not name.endswith("/"):
                installed = package.parent / name
                require(installed.is_file() and installed.read_bytes() == archive.read(name),
                        f"Installed file {name} differs from {package.name}")


def verify_candidates(cache: Path, feed: Path) -> None:
    packages = sorted(cache.glob("lakona.*/*/*.nupkg"))
    require(len(packages) > 0, "No restored Lakona packages found")
    available = {p.name.lower(): p for p in feed.glob("*.nupkg")}
    for package in packages:
        candidate = available.get(package.name.lower())
        require(candidate is not None, f"Unexpected restored package {package.name}")
        verify_install(package, candidate)
    for name in ("server", "client"):
        require(any(p.parent.parent.name.lower() == f"lakona.game.{name}" for p in packages),
                f"Missing game {name} package")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--feed", required=True, type=Path)
    parser.add_argument("--work-dir", type=Path, default=Path(".tmp/server-package"))
    parser.add_argument("--dependency-source", action="append", help="Optional local non-Lakona dependency feed")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parents[3]
    feed = args.feed.resolve(strict=True)
    version = ET.parse(repo / "src/Lakona.Tool/Lakona.Tool.csproj").findtext("./PropertyGroup/Version")
    require(bool(version), "Missing Tool package version")
    args.work_dir.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="full-", dir=args.work_dir)).resolve()
    print(f"Package test evidence: {work}", flush=True)
    cache = work / "cache"
    env = {key: value for key, value in os.environ.items()
           if not key.upper().startswith(("LAKONA_", "GIT_", "NUGET_", "RESTORE", "ASPNETCORE_"))
           and key.upper() not in {"DOTNET_ENVIRONMENT", "DOTNET_CLI_HOME"}}
    env.update(NUGET_PACKAGES=str(cache), DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", NuGetAudit="false", MSBUILDDISABLENODEREUSE="1",
               BuildInParallel="false", UseSharedCompilation="false", RestoreDisableParallel="true")
    config = work / "NuGet.Config"
    write_config(config, feed, args.dependency_source or ["https://api.nuget.org/v3/index.json"])
    env["RestoreConfigFile"] = str(config)
    tools = work / "tools"
    run(["dotnet", "tool", "install", "Lakona.Tool", "--version", version, "--tool-path", tools,
         "--configfile", config], work, env, work / "install-tool.log")
    tool_package = feed / f"Lakona.Tool.{version}.nupkg"
    installed, = (p for p in (tools / ".store").rglob("*.nupkg") if p.name.lower() == tool_package.name.lower())
    verify_install(installed, tool_package)
    tool = tools / ("lakona-tool.exe" if os.name == "nt" else "lakona-tool")
    project = work / "Arena"
    run([tool, "new", "--name", project.name, "--output", work, "--client-engine", "console",
         "--transport", "tcp", "--serializer", "memorypack"], work, env, work / "scaffold.log")
    props = project / "Server/BuildTag.props"
    document = ET.parse(props)
    tag, = document.findall("./PropertyGroup/LakonaBuildTag")
    tag.text = BUILD_TAG
    document.write(props, encoding="utf-8")
    expected_props = props.read_bytes()
    original = project / "Server/App/appsettings.json"
    before = original.read_bytes()
    require(load(original)["Lakona"]["Hotfix"]["DebugWatcher"] == "On", "Missing development watcher")
    run([tool, "server", "pack", "--runtime", host_rid()], project, env, work / "pack-server.log", timeout=300)
    require(before == original.read_bytes(), "Packaging changed the user's appsettings.json")
    archive, = (project / "Server/Build").glob("Server.Full-*.zip")
    root = work / "deployed"
    with zipfile.ZipFile(archive) as package:
        package.extractall(root)
        if os.name != "nt":
            mode = package.getinfo("Server.App").external_attr >> 16
            require(bool(mode & 0o100), "Missing apphost execute bit")
            (root / "Server.App").chmod(mode & 0o777)
    manifest = load(root / "lakona-server.json")
    require(manifest["buildTag"] == BUILD_TAG, "Unexpected build tag in server manifest")
    initial = manifest["initialHotfixVersion"]
    require(manifest["toolVersion"].split("+")[0] == version, "The packaged Tool version was not used")
    require((root / "hotfix/current.txt").read_text().strip() == initial, "Incorrect initial pointer")
    verify_version(root / "hotfix/versions" / initial, initial)
    run(["dotnet", "build", "Client/Client.csproj", "-c", "Release", "-m:1", "--disable-build-servers"],
        project, env, work / "build-client.log")
    verify_candidates(cache, feed)
    update = install_concurrently(tool, project, root, env)
    require(props.read_bytes() == expected_props, "Packaging modified the selected build tag")
    boot(root, project, env, "initial", initial, activate=(tool, update))
    boot(root, project, env, "restart", update)
    print("Full package validation passed.", flush=True)


if __name__ == "__main__":
    main()
