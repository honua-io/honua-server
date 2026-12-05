#!/usr/bin/env python3
"""Run the README pre-built image start as written and require a ready server, also after a restart."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

from install_artifacts import README, README_START_BLOCK, ROOT, annotated_fence
from validate_public_install import free_ports

READINESS_BUDGET_SECONDS = 180
HTTP_OK = 200
# Below the workflow step timeout, so cleanup and the receipt still run when a start hangs.
START_BUDGET_SECONDS = 360


class StartCommand:
    """The documented start, isolated: its own network, container names and loopback ports."""

    def __init__(self, documented: str, suffix: str, ports: tuple[int, int]):
        self.network = f"honua-readme-{suffix}"
        self.database = f"honua-postgis-{suffix}"
        self.server = f"honua-server-{suffix}"
        http, grpc = ports
        self.script = self._isolate(documented, {
            "docker network create honua\n": f"docker network create {self.network}\n",
            "--network honua ": f"--network {self.network} ",
            "honua-postgis": self.database,
            "docker run --name honua-server ": f"docker run -d --name {self.server} ",
            "127.0.0.1:8080:8080": f"127.0.0.1:{http}:8080",
            "127.0.0.1:8081:8081": f"127.0.0.1:{grpc}:8081",
            # A locally cached image must not stand in for the published one.
            "docker run ": "docker run --pull always ",
        })
        self.base_url = f"http://127.0.0.1:{http}"

    @staticmethod
    def _isolate(documented: str, replacements: dict[str, str]) -> str:
        script = documented
        for old, new in replacements.items():
            if old not in script:
                raise ValueError(f"The README start no longer contains {old.strip()!r}; review this proof")
            script = script.replace(old, new)
        return script


def readme_start(readme: Path | None = None) -> str:
    body = annotated_fence((readme or ROOT / README).read_text(encoding="utf-8"), README_START_BLOCK)
    if body is None:
        raise ValueError(f"{README} has no docs-validation:{README_START_BLOCK} mode=run bash fence")
    return body


def ready(base_url: str) -> bool:
    try:
        with urllib.request.urlopen(base_url + "/healthz/ready", timeout=5) as response:
            return response.status == HTTP_OK
    except (OSError, urllib.error.URLError):
        return False


def wait_ready(base_url: str, is_running) -> None:
    deadline = time.monotonic() + READINESS_BUDGET_SECONDS
    while time.monotonic() < deadline:
        if ready(base_url):
            return
        if not is_running():
            raise RuntimeError("The server container exited before it was ready")
        time.sleep(2)
    raise RuntimeError(f"The server was not ready within {READINESS_BUDGET_SECONDS} s")


def run_documented_start(start: StartCommand, anonymous: Path) -> None:
    daemon = {name: os.environ[name] for name in ("DOCKER_HOST", "DOCKER_CONTEXT") if name in os.environ}
    result = subprocess.run(["bash", "-euo", "pipefail", "-c", start.script], text=True,
                            capture_output=True, timeout=START_BUDGET_SECONDS,
                            env={"PATH": "/usr/local/bin:/usr/bin:/bin", "DOCKER_CONFIG": str(anonymous), **daemon})
    if result.returncode:
        raise RuntimeError("The README start command failed:\n" + result.stderr[-4000:])


def prove_start(start: StartCommand, anonymous: Path, receipt: dict) -> None:
    def docker(*args: str) -> subprocess.CompletedProcess:
        # An empty client configuration proves the documented image pulls anonymously.
        return subprocess.run(["docker", "--config", str(anonymous), *args], text=True,
                              capture_output=True, timeout=120)

    def server_running() -> bool:
        state = docker("inspect", "-f", "{{.State.Running}}", start.server)
        return state.returncode == 0 and state.stdout.strip() == "true"

    try:
        print(f"Running the README block {README_START_BLOCK}", flush=True)
        run_documented_start(start, anonymous)
        wait_ready(start.base_url, server_running)
        receipt["ready"] = True
        restarted = docker("restart", start.server)
        if restarted.returncode:
            raise RuntimeError("Restart failed: " + restarted.stderr)
        wait_ready(start.base_url, server_running)
        receipt.update(readyAfterRestart=True, passed=True)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        receipt["error"] = str(error)
        logs = docker("logs", "--tail", "60", start.server)
        print(f"README start failed: {error}\n{logs.stdout}{logs.stderr}", flush=True)
    finally:
        # Only this run's containers and network; never prune shared Docker state.
        docker("rm", "-f", "-v", start.server, start.database)
        docker("network", "rm", start.network)


def main() -> int:
    for command in ("docker", "openssl", "bash"):
        if not shutil.which(command):
            raise RuntimeError(f"Missing README prerequisite: {command}")
    artifacts = ROOT / "artifacts/docs-validation/readme-image"
    artifacts.mkdir(parents=True, exist_ok=True)
    start = StartCommand(readme_start(), uuid.uuid4().hex[:12], free_ports())
    receipt: dict = {"block": README_START_BLOCK, "passed": False}
    with tempfile.TemporaryDirectory(prefix="readme-image-", dir=artifacts) as directory:
        anonymous = Path(directory) / "anonymous-docker"
        anonymous.mkdir()
        try:
            prove_start(start, anonymous, receipt)
        finally:
            (artifacts / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
    print("README pre-built image start: " + ("passed" if receipt["passed"] else "failed"))
    return 0 if receipt["passed"] else 1

if __name__ == "__main__":
    raise SystemExit(main())
