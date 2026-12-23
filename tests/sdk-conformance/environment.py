#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Start and stop everything a conformance run needs: PostGIS, a seeded Honua server, the fault proxy and a second origin.

start writes environment.json, with the addresses and paths a runner reads, to the state directory. Inside a
GitHub Actions step it also sets each entry as a step output, in kebab-case.
"""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import secrets
import shlex
import signal
import subprocess
import sys
import time
from typing import Any, Callable
from urllib.error import URLError
from urllib.request import Request, urlopen

SUITE_DIR = Path(__file__).resolve().parent
REPOSITORY_ROOT = SUITE_DIR.parents[1]
sys.path.insert(0, str(REPOSITORY_ROOT / "tests/python"))

from shared.process_ports import resolve_port  # noqa: E402

LOCK_PATH = SUITE_DIR / "server.lock.json"
OWNED_SERVER = REPOSITORY_ROOT / "scripts/ci/owned-server.py"
DEVELOPMENT_SETTINGS = REPOSITORY_ROOT / "src/Honua.Server/appsettings.Development.json"
SERVER_REPOSITORY = "ghcr.io/honua-io/honua-server"
IMMUTABLE_IMAGE = re.compile(r"(?:[a-z0-9][a-z0-9./:_-]*@)?sha256:[0-9a-f]{64}")
TIERS = ("pr", "nightly", "candidate")
PATH_PREFIX = "/gis"
DATABASE = {"POSTGRES_USER": "honua", "POSTGRES_PASSWORD": "honua", "POSTGRES_DB": "honua_test"}
SERVER_READY_SECONDS = 120
HELPER_READY_SECONDS = 20
LOCAL_ADDRESS = "127.0.0.1"


class StartError(RuntimeError):
    """The environment cannot start."""


def locked_images() -> dict[str, str]:
    return json.loads(LOCK_PATH.read_text(encoding="utf-8"))


def candidate_reference(candidate: str) -> str:
    """The image of a candidate, which must be a digest. A bare digest names the public repository."""
    if not IMMUTABLE_IMAGE.fullmatch(candidate):
        raise StartError(f"{candidate} is not an image digest")
    return f"{SERVER_REPOSITORY}@{candidate}" if candidate.startswith("sha256:") else candidate


def server_settings(public_url: str, api_key: str, database_host: str) -> dict[str, str]:
    return {
        "ConnectionStrings__DefaultConnection": (
            f"Host={database_host};Database={DATABASE['POSTGRES_DB']};"
            f"Username={DATABASE['POSTGRES_USER']};Password={DATABASE['POSTGRES_PASSWORD']}"),
        "ASPNETCORE_ENVIRONMENT": "Development",
        "HONUA_ADMIN_PASSWORD": api_key,
        "Security__ConnectionEncryption__MasterKey": secrets.token_urlsafe(32),
        "Licensing__DevGrantEdition": "Pro",
        "Capabilities__Experimental__sync.offline__Enabled": "true",
        "Capabilities__Experimental__realtime.feature-streams__Enabled": "true",
        "Public__BaseUrl": public_url,
        "Limits__Query__MaxOffset": "1000000",
        "FileStorage__Provider": "Local",
    }


def run(*command: Any, **options: Any) -> str:
    result = subprocess.run([str(part) for part in command], text=True, capture_output=True, **options)
    if result.returncode:
        raise StartError(f"{command[0]} {command[1]} failed: {(result.stderr or result.stdout).strip()}")
    return result.stdout.strip()


def wait_until(ready: Callable[[], bool], seconds: float, what: str) -> None:
    deadline = time.monotonic() + seconds
    while not ready():
        if time.monotonic() > deadline:
            raise StartError(f"{what} was not ready after {seconds} seconds")
        time.sleep(0.2)


def answers(url: str) -> bool:
    try:
        with urlopen(url, timeout=5) as response:
            return response.status == 200
    except (OSError, URLError):
        return False


def docker_flags(name: str, values: dict[str, str]) -> list[str]:
    return [flag for key, value in values.items() for flag in (name, f"{key}={value}")]


class ConformanceEnvironment:
    def __init__(self, state_dir: Path):
        self.state_dir = state_dir
        self.resources_path = state_dir / "resources.json"
        self.name = f"sdk-conformance-{secrets.token_hex(4)}"
        self.resources: dict[str, Any] = {"containers": [], "network": None, "processes": {}}

    def remember(self) -> None:
        self.resources_path.write_text(json.dumps(self.resources), encoding="utf-8")

    def install_seed_dependencies(self) -> Path:
        """A separate interpreter, so a runner's own packages stay untouched."""
        directory = self.state_dir / "python"
        run(sys.executable, "-m", "venv", directory)
        interpreter = directory / "bin/python"
        run(interpreter, "-m", "pip", "install", "--quiet", "--disable-pip-version-check", "-r", SUITE_DIR / "requirements.txt")
        return interpreter

    def start_database(self, image: str, port: int) -> str:
        container = f"{self.name}-database"
        run("docker", "network", "create", self.name)
        self.resources["network"] = self.name
        self.resources["containers"].append(container)
        self.remember()
        run("docker", "run", "--detach", "--name", container, "--network", self.name,
            "--publish", f"{LOCAL_ADDRESS}:{port}:5432", *docker_flags("--env", DATABASE), image)

        def query(sql: str) -> subprocess.CompletedProcess:
            return subprocess.run(
                ["docker", "exec", container, "psql", "--host", LOCAL_ADDRESS, "--username", DATABASE["POSTGRES_USER"],
                 "--dbname", DATABASE["POSTGRES_DB"], "--set", "ON_ERROR_STOP=1", "--command", sql],
                text=True, capture_output=True)

        # The image initializes with a temporary server that listens on its socket only, so ask over TCP.
        wait_until(lambda: query("SELECT 1").returncode == 0, 60, "PostGIS")
        created = query("CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS postgis_raster;")
        if created.returncode:
            raise StartError(f"PostGIS refused its extensions: {created.stderr.strip()}")
        return container

    def start_server(self, image: str, settings: dict[str, str], port: int, grpc_port: int) -> None:
        container = f"{self.name}-server"
        self.resources["containers"].append(container)
        self.remember()
        run("docker", "run", "--detach", "--name", container, "--network", self.name,
            "--publish", f"{LOCAL_ADDRESS}:{port}:8080", "--publish", f"{LOCAL_ADDRESS}:{grpc_port}:8081",
            "--volume", f"{DEVELOPMENT_SETTINGS}:/app/{DEVELOPMENT_SETTINGS.name}:ro",
            *docker_flags("--env", settings), image)
        try:
            run(sys.executable, OWNED_SERVER, "wait", "--container", container, "--container-port", 8080,
                "--url", f"http://{LOCAL_ADDRESS}:{port}/healthz/ready", "--body", "Ready", "--timeout", SERVER_READY_SECONDS)
        except StartError as error:
            logs = subprocess.run(["docker", "logs", "--tail", "40", container], text=True, capture_output=True)
            raise StartError(f"{error}\n{logs.stdout}{logs.stderr}") from None

    def start_helper(self, script: str, credentials: list[str], control_url: str, *arguments: Any) -> None:
        """Start a process that outlives this one and this workflow step."""
        with (self.state_dir / f"{Path(script).stem}.out").open("w", encoding="utf-8") as output:
            process = subprocess.Popen(
                [sys.executable, str(SUITE_DIR / "faults" / script), *map(str, arguments)],
                stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT, start_new_session=True,
                env={**os.environ, "CONFORMANCE_CREDENTIALS": json.dumps(credentials)})
        self.resources["processes"][script] = process.pid
        self.remember()

        def ready() -> bool:
            if process.poll() is not None:
                raise StartError(f"{script} stopped: {Path(output.name).read_text(encoding='utf-8')}")
            return answers(f"{control_url}/health")

        wait_until(ready, HELPER_READY_SECONDS, script)

    def data_command(self, interpreter: Path, dsn: str) -> Path:
        """A command that a runner in any language can call with reset or server-edit."""
        path = self.state_dir / "conformance-data"
        path.write_text(
            f'#!/bin/sh\nexec {shlex.quote(str(interpreter))} {shlex.quote(str(SUITE_DIR / "seed.py"))} "$@" '
            f"--dsn {shlex.quote(dsn)}\n", encoding="utf-8")
        path.chmod(0o755)
        return path

    def start(self, tier: str, candidate_image: str, server_port: int) -> dict[str, Any]:
        started = time.monotonic()
        locked = locked_images()
        image = candidate_reference(candidate_image) if candidate_image else locked["serverImage"]
        database_image = locked["databaseImage"]
        names = ("server", "grpc", "database", "proxy", "proxy-control", "second-origin", "second-origin-control")
        ports = {name: resolve_port(server_port if name == "server" else 0) for name in names}
        url = {name: f"http://{LOCAL_ADDRESS}:{port}" for name, port in ports.items()}
        api_key = secrets.token_urlsafe(24)
        dsn = (f"host={LOCAL_ADDRESS} port={ports['database']} user={DATABASE['POSTGRES_USER']} "
               f"password={DATABASE['POSTGRES_PASSWORD']} dbname={DATABASE['POSTGRES_DB']}")
        expected_path = self.state_dir / "expected.json"
        proxy_log, second_origin_log = (self.state_dir / name for name in ("proxy.jsonl", "second-origin.jsonl"))
        if os.environ.get("GITHUB_ACTIONS") == "true":
            print(f"::add-mask::{api_key}")

        with ThreadPoolExecutor() as pool:
            pulls = [pool.submit(run, "docker", "pull", "--quiet", name) for name in (image, database_image)]
            interpreter = pool.submit(self.install_seed_dependencies)
            pulls[1].result()
            database = self.start_database(database_image, ports["database"])
            pulls[0].result()
            self.report("images and database", started)
            self.start_server(image, server_settings(url["proxy"], api_key, database), ports["server"], ports["grpc"])
            self.report("server", started)
            data_command = self.data_command(interpreter.result(), dsn)
        run(data_command, "seed", "--expected-out", expected_path)
        self.report("seed", started)
        self.start_helper(
            "second_origin.py", [api_key], url["second-origin-control"], "--port", ports["second-origin"],
            "--control-port", ports["second-origin-control"], "--log", second_origin_log)
        self.start_helper(
            "proxy.py", [api_key], url["proxy-control"], "--port", ports["proxy"],
            "--control-port", ports["proxy-control"], "--log", proxy_log, "--upstream", url["server"],
            "--public-origin", url["proxy"], "--second-origin", url["second-origin"], "--path-prefix", PATH_PREFIX)
        service_url = "/rest/services/sdk_conformance/FeatureServer"
        wait_until(lambda: answers(f"{url['proxy']}{service_url}/72001/query?where=1%3D1&returnCountOnly=true&f=json"),
                   HELPER_READY_SECONDS, "the seeded service behind the proxy")
        with urlopen(Request(f"{url['proxy-control']}/log", method="DELETE"), timeout=5):
            pass
        self.report("ready", started)

        environment = {
            "tier": tier,
            "serverImage": run("docker", "image", "inspect", "--format", "{{index .RepoDigests 0}}", image),
            "serverUrl": url["server"],
            "grpcUrl": url["grpc"],
            "proxyUrl": url["proxy"],
            "prefixedUrl": url["proxy"] + PATH_PREFIX,
            "proxyControlUrl": url["proxy-control"],
            "secondOriginUrl": url["second-origin"],
            "secondOriginControlUrl": url["second-origin-control"],
            "apiKey": api_key,
            "expectedPath": str(expected_path),
            "scenariosPath": str(SUITE_DIR / "scenarios.v1.json"),
            "proxyLogPath": str(proxy_log),
            "secondOriginLogPath": str(second_origin_log),
            "dataCommand": str(data_command),
            "readySeconds": round(time.monotonic() - started),
        }
        self.publish(environment)
        return environment

    @staticmethod
    def report(stage: str, started: float) -> None:
        print(f"{stage}: {time.monotonic() - started:.1f} s", flush=True)

    def publish(self, environment: dict[str, Any]) -> None:
        path = self.state_dir / "environment.json"
        path.touch(mode=0o600)
        path.write_text(json.dumps(environment, indent=2) + "\n", encoding="utf-8")
        output = os.environ.get("GITHUB_OUTPUT")
        if output:
            with open(output, "a", encoding="utf-8") as stream:
                stream.write(f"environment-path={path}\n")
                for name, value in environment.items():
                    stream.write(f"{re.sub('([A-Z])', lambda capital: '-' + capital[1].lower(), name)}={value}\n")

    def stop(self) -> None:
        if not self.resources_path.exists():
            return
        resources = json.loads(self.resources_path.read_text(encoding="utf-8"))
        for script, pid in resources["processes"].items():
            command_line = Path(f"/proc/{pid}/cmdline")
            if command_line.exists() and script.encode() in command_line.read_bytes():
                os.kill(pid, signal.SIGTERM)
        for container in reversed(resources["containers"]):
            subprocess.run(["docker", "rm", "--force", "--volumes", container], capture_output=True)
        if resources["network"]:
            subprocess.run(["docker", "network", "rm", resources["network"]], capture_output=True)
        self.resources_path.unlink()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    start = commands.add_parser("start")
    start.add_argument("--tier", choices=TIERS, default="pr")
    start.add_argument("--server-image", default="", help="digest to test instead of the one in server.lock.json")
    start.add_argument("--port", type=int, default=0, help="HTTP port of the server; 0 picks a free one")
    for command in (start, commands.add_parser("stop")):
        command.add_argument("--state-dir", type=Path, required=True, help="directory for logs, the answer key and environment.json")
    options = parser.parse_args()
    state_dir = options.state_dir.resolve()
    environment = ConformanceEnvironment(state_dir)
    if options.command == "stop":
        environment.stop()
        return 0
    if environment.resources_path.exists():
        print(f"{state_dir} belongs to a running environment; stop it first", file=sys.stderr)
        return 1
    state_dir.mkdir(parents=True, exist_ok=True)
    try:
        environment.start(options.tier, options.server_image, options.port)
    except (StartError, OSError, ValueError) as error:
        print(f"The conformance environment did not start: {error}", file=sys.stderr)
        environment.stop()
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
