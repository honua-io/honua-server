#!/usr/bin/env python3
"""Replay the published Docker quickstart, anonymously, without a server build."""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
import platform
import re
import shlex
import shutil
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

from install_artifacts import ROOT, MANIFEST, check, historical_procedure_sha, image_to_pull

spec = importlib.util.spec_from_file_location(
    "fences", Path(__file__).with_name("extract-fenced-commands.py"))
fences = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fences)


def public_blocks(document: Path | None = None) -> dict[str, str]:
    blocks = fences.parse(document or ROOT / "docs/get-started/quickstart.md",
                          languages=("bash", "sh", "yaml", "python", "powershell"))
    runnable = {name.removeprefix("install."): body
                for name, mode, body in blocks if mode == "run"}
    expected = {"compose", "secrets", "keyring", "start", "seed", "clients", "publish", "query"}
    if runnable.keys() != expected:
        raise ValueError(f"Review the public quickstart replay steps: {sorted(runnable)}")
    return runnable


def free_ports() -> tuple[int, int]:
    # Hold both sockets together so the OS cannot select the same port twice.
    with socket.socket() as http, socket.socket() as grpc:
        http.bind(("127.0.0.1", 0))
        grpc.bind(("127.0.0.1", 0))
        return http.getsockname()[1], grpc.getsockname()[1]


def procedure_root(manifest: dict, historical_root: Path | None) -> Path:
    expected = historical_procedure_sha(manifest)
    if expected is None:
        return ROOT
    if historical_root is None:
        raise ValueError("The historical preview requires its pinned procedure checkout")
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=historical_root, text=True).strip()
    if head != expected:
        raise ValueError("The historical procedure checkout is at a different revision")
    historical_manifest = json.loads((historical_root / MANIFEST).read_text())
    if historical_procedure_sha(historical_manifest) != expected:
        raise ValueError("The historical procedure image does not match the selected preview")
    return historical_root


def fetch_historical_procedure(revision: str, destination: Path) -> None:
    destination.mkdir()
    subprocess.run(["git", "init", "--quiet"], cwd=destination, check=True, timeout=120)
    local = subprocess.run(["git", "cat-file", "-e", revision + "^{commit}"], cwd=ROOT,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False, timeout=10)
    checkout = revision
    if local.returncode == 0:
        # Reuse local objects without transferring the full history into the disposable checkout.
        git_dir = Path(subprocess.check_output(
            ["git", "rev-parse", "--path-format=absolute", "--git-common-dir"],
            cwd=ROOT, text=True, timeout=10).strip())
        (destination / ".git/objects/info/alternates").write_text(str(git_dir / "objects") + "\n")
    else:
        subprocess.run(["git", "fetch", "--quiet", "--depth=1", "--no-tags",
                        "https://github.com/honua-io/honua-server.git", revision],
                       cwd=destination, check=True, timeout=120)
        checkout = "FETCH_HEAD"
    subprocess.run(["git", "sparse-checkout", "set", "docs/get-started", "docker/proj-grids"],
                   cwd=destination, check=True, timeout=120)
    subprocess.run(["git", "checkout", "--quiet", "--detach", checkout],
                   cwd=destination, check=True, timeout=120)


def stage_compose(work: Path, compose: str, source: Path = ROOT) -> None:
    shutil.copytree(source / "docker/proj-grids", work / "docker/proj-grids")
    (work / "compose.yaml").write_text(compose)


def wait_ready(base: str, timeout: int = 180) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(base + "/healthz/ready", timeout=5) as response:
                if response.status == 200 and response.read().decode().strip() == "Ready":
                    return
        except (OSError, urllib.error.URLError):
            # Startup connection failures are expected; retry until the deadline,
            # then fail below if the public image never becomes ready.
            pass
        time.sleep(2)
    raise RuntimeError("Public image did not become ready")


def verify_features(features: list[dict]) -> None:
    expected = {(1, "west", -157.875, 21.3125), (2, "east", -155.0625, 19.6875)}
    observed = {(row["attributes"]["id"], row["attributes"]["name"],
                 row["geometry"]["x"], row["geometry"]["y"]) for row in features}
    if len(features) != 2 or observed != expected:
        raise ValueError("Published sample identities, names or coordinates differ from the quickstart")


def fetch_json(url: str, key: str) -> dict:
    request = urllib.request.Request(url, headers={"X-API-Key": key})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read())


def verify_geoservices_layer(base: str, key: str, fetch=fetch_json) -> int:
    """The quickstart's GeoServices URL resolves with the id its service document lists."""
    service = f"{base}/rest/services/quickstart/FeatureServer"
    try:
        layers = fetch(service + "?f=json", key)["layers"]
        (layer_id,) = [layer["id"] for layer in layers]
        if type(layer_id) is not int:
            raise ValueError("layer id is not an integer")
        layer = fetch(f"{service}/{layer_id}?f=json", key)
        if "error" in layer or layer["id"] != layer_id:
            raise ValueError(f"FeatureServer/{layer_id} does not resolve")
        query = fetch(f"{service}/{layer_id}/query?where=1%3D1&outFields=id,name&outSR=4326&f=json", key)
        verify_features(query["features"])
    except (KeyError, TypeError, AttributeError, ValueError) as error:
        # A malformed answer is a failed proof with a reason, not a traceback.
        raise ValueError(f"Quickstart GeoServices layer URL: {error!r}") from error
    return layer_id


def publication_filename(blocks: dict[str, str]) -> str:
    command = shlex.split(blocks["query"])
    if len(command) != 2 or command[0] != "python":
        raise ValueError("Review the documented publication command")
    name = command[1]
    if not re.fullmatch(r"[a-zA-Z0-9_-]+\.py", name) or name == "quickstart.py":
        raise ValueError("Documented publication must preserve the packaged initializer")
    return name


def publish_sample(work: Path, blocks: dict[str, str], run) -> tuple[str, list[dict]]:
    for name in ("seed", "clients"):
        run(["bash", "-euo", "pipefail", "-c", blocks[name]], 600)
    (work / publication_filename(blocks)).write_text(blocks["publish"])
    output = run(["bash", "-euo", "pipefail", "-c", ". .venv/bin/activate\n" + blocks["query"]], 300)
    match = re.fullmatch(r"published service quickstart layer (\d+)\n(.*)\s*", output, re.S)
    if not match:
        raise ValueError("Quickstart did not return a published layer and features")
    features = json.loads(match[2])
    verify_features(features)
    return match[1], features


def prepare_receipt(manifest: dict, project: str) -> dict:
    documented = manifest["serverImage"]
    image = image_to_pull(manifest)
    receipt = {"image": documented, "pulledImage": image, "project": project, "passed": False}
    if historical := historical_procedure_sha(manifest):
        receipt.update(qualificationScope="historical-published-preview", procedureSourceSha=historical)
        print(f"Replaying the historical published preview with procedure {historical}", flush=True)
    else:
        receipt["qualificationScope"] = "published-current"
    if image != documented:
        print(f"Documented channel {documented} is not the pulled image; proof pulls {image}", flush=True)
    return receipt


class IsolatedInstall:
    def __init__(self, work: Path, receipt: dict):
        self.work = work
        self.receipt = receipt
        # Compose host configuration must not select an unrelated stack or image.
        self.env = {key: value for key, value in os.environ.items()
                    if not key.startswith(("COMPOSE_", "HONUA_")) and key != "POSTGRES_PASSWORD"}
        self.env.update(COMPOSE_PROJECT_NAME=receipt["project"], COMPOSE_FILE=str(work / "compose.yaml"))
        self.env_file: dict[str, str] = {}

    def redact(self, text: str) -> str:
        for key, value in self.env_file.items():
            if ("PASSWORD" in key or "KEY" in key) and value:
                text = text.replace(value, "[REDACTED]")
        # The documented secrets live in their own files, never in .env.
        secrets_dir = self.work / "secrets"
        if secrets_dir.is_dir():
            for path in secrets_dir.iterdir():
                try:
                    value = path.read_text().strip() if path.is_file() and path.suffix != ".pfx" else ""
                except (OSError, UnicodeDecodeError):
                    value = ""
                if len(value) >= 6:
                    text = text.replace(value, "[REDACTED]")
        return text

    def run(self, command: list[str], timeout: int = 300) -> str:
        result = subprocess.run(command, cwd=self.work, env=self.env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
        if result.returncode:
            raise RuntimeError(self.redact(result.stdout + result.stderr))
        return result.stdout

    def pull_public_image(self) -> None:
        self.run(["docker", "info"])
        self.run(["docker", "compose", "version"])
        context = json.loads(self.run(["docker", "context", "inspect"]))[0]
        endpoint = context["Endpoints"]["docker"]["Host"]
        if not endpoint.startswith("unix://") or not self.env.get("DOCKER_HOST", endpoint).startswith("unix://"):
            raise RuntimeError("This local Linux proof requires a local Unix-socket Docker daemon")
        if not self.env.get("DOCKER_CONTEXT"):
            endpoint = self.env.get("DOCKER_HOST", endpoint)
        self.env.pop("DOCKER_CONTEXT", None)
        self.env["DOCKER_HOST"] = endpoint
        # An empty config proves public access even on a logged-in workstation.
        anonymous = self.work / "anonymous-docker"
        anonymous.mkdir()
        host_platform = "linux/arm64" if platform.machine().lower() in ("aarch64", "arm64") else "linux/amd64"
        image = self.receipt["pulledImage"]
        self.run(["docker", "--config", str(anonymous), "pull", "--platform", host_platform, image], 600)
        self.receipt["anonymousPull"] = True
        self.receipt["repoDigests"] = json.loads(self.run(
            ["docker", "image", "inspect", image, "--format", "{{json .RepoDigests}}"]))

    def start(self, source: Path, blocks: dict[str, str]) -> str:
        def shell(name: str) -> None:
            print(f"Running documented block: {name}", flush=True)
            self.run(["bash", "-euo", "pipefail", "-c", blocks[name]])

        stage_compose(self.work, blocks["compose"], source)
        shell("secrets")
        dotenv = self.work / ".env"
        self.env_file.update(line.split("=", 1) for line in dotenv.read_text().splitlines())
        # The documented .env names the release channel. Compose pulls that
        # tag, which is unpublished until promotion, so the proof substitutes
        # the qualified preview after the documented secrets block has run.
        image = self.receipt["pulledImage"]
        if image != self.receipt["image"]:
            self.env_file["HONUA_IMAGE"] = image
        http, grpc = free_ports()
        self.env_file.update(COMPOSE_PROJECT_NAME=self.receipt["project"],
                             HONUA_HTTP_PORT=str(http), HONUA_GRPC_PORT=str(grpc))
        dotenv.write_text("".join(f"{key}={value}\n" for key, value in self.env_file.items()))
        dotenv.chmod(0o600)
        shell("keyring")
        shell("start")
        base = f"http://localhost:{http}"
        wait_ready(base)
        return base

    def verify_publication(self, base: str, blocks: dict[str, str]) -> None:
        layer_id, _ = publish_sample(self.work, blocks, self.run)
        self.receipt["publishQuery"] = True
        key = (self.work / "secrets/honua_admin_password").read_text().strip()
        geoservices_layer_id = verify_geoservices_layer(base, key)
        self.receipt["geoservicesLayerId"] = geoservices_layer_id
        self.run(["docker", "compose", "restart", "honua", "postgres"])
        wait_ready(base)
        # Query the persisted layer through the published SDK, without seed,
        # registration or publication again. No duplicate installation recipe.
        readback = self.run([str(self.work / ".venv/bin/python"), "-c", """
import json, sys
from honua_sdk import HonuaClient
env = dict(line.strip().split('=', 1) for line in open('.env') if '=' in line)
key = open('secrets/honua_admin_password').read().strip()
with HonuaClient('http://localhost:' + env['HONUA_HTTP_PORT'], api_key=key) as client:
    print(json.dumps(client.query_features('quickstart', int(sys.argv[1]), out_fields=['id', 'name'], return_geometry=True)['features']))
""", str(geoservices_layer_id)])
        verify_features(json.loads(readback))
        self.receipt.update(
            restartReadback=True,
            layerId=geoservices_layer_id,
            storageLayerId=int(layer_id),
            passed=True,
        )

    def cleanup(self) -> None:
        # Only this random project's resources; never prune shared Docker state.
        if (self.work / "compose.yaml").exists() and (self.work / ".env").exists():
            try:
                self.run(["docker", "compose", "down", "--volumes", "--remove-orphans"])
                self.receipt["cleanup"] = True
            except (OSError, RuntimeError, subprocess.SubprocessError) as error:
                self.receipt.update(cleanup=False, passed=False, cleanupError=self.redact(str(error)))


def replay_install(install: IsolatedInstall, manifest: dict, historical_root: Path | None) -> None:
    try:
        if historical_root is None and (historical := historical_procedure_sha(manifest)):
            historical_root = install.work / "historical-source"
            fetch_historical_procedure(historical, historical_root)
        source = procedure_root(manifest, historical_root)
        blocks = public_blocks(source / "docs/get-started/quickstart.md")
        install.pull_public_image()
        base = install.start(source, blocks)
        install.verify_publication(base, blocks)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        install.receipt["error"] = install.redact(str(error))
        print("Public install failed: " + install.receipt["error"], flush=True)
    finally:
        install.cleanup()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--historical-procedure-root", type=Path)
    args = parser.parse_args()
    problems = check()
    if problems:
        raise ValueError("\n".join(problems))
    manifest = json.loads((ROOT / MANIFEST).read_text())
    for command in ("docker", "python", "openssl", "bash"):
        if not shutil.which(command):
            raise RuntimeError(f"Missing quickstart prerequisite: {command}")
    artifacts = ROOT / "artifacts/docs-validation/public-install"
    artifacts.mkdir(parents=True, exist_ok=True)
    project = "honua-docs-" + uuid.uuid4().hex[:12]
    receipt = prepare_receipt(manifest, project)
    with tempfile.TemporaryDirectory(prefix="public-install-", dir=artifacts) as directory:
        install = IsolatedInstall(Path(directory), receipt)
        try:
            replay_install(install, manifest, args.historical_procedure_root)
        finally:
            (artifacts / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
    print("Public install proof: " + ("passed" if receipt["passed"] else "failed"))
    return 0 if receipt["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
