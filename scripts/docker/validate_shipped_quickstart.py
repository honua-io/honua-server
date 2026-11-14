#!/usr/bin/env python3
"""Check archived quickstart bootstrap and data access on a dedicated empty Docker host."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import ssl
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

from compose_quickstart import ALL_SECRET_KEYS

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "docs-validation"))
from validate_public_install import public_blocks, publication_filename, publish_sample, wait_ready

REQUIRED = {"compose.yaml", "compose.executor.yaml", "compose.console.yaml", "quickstart.py", "images.json"}
CONSOLE_MAX_FILES = 20000
MINIMUM_CREDENTIAL_LENGTH = 32
HTTP_OK = 200
PACKAGE_MAX_ENTRIES = 21000
PACKAGE_MAX_BYTES = (1 << 30) + 64 * 1024 * 1024
CONSOLE_WEB_IMAGE = re.compile(r"docker\.io/nginxinc/nginx-unprivileged(?::[a-zA-Z0-9._-]+)?@sha256:[a-f0-9]{64}\Z")
IMAGE = re.compile(r"ghcr\.io/honua-io/[a-z0-9.-]+@sha256:[a-f0-9]{64}\Z")


def unpack(archive: Path, destination: Path) -> dict:
    checksum = archive.with_name(archive.name + ".sha256").read_text().split()
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    if checksum != [digest, archive.name]:
        raise ValueError("Quickstart archive checksum does not match")
    with tarfile.open(archive, "r:gz") as package:
        members = package.getmembers()
        names = [member.name for member in members]
        if len(names) != len(set(names)) or len(names) > PACKAGE_MAX_ENTRIES:
            raise ValueError("Quickstart archive contains duplicate or excessive entries")
        if sum(member.size for member in members) > PACKAGE_MAX_BYTES:
            raise ValueError("Quickstart archive exceeds the installation size limit")
        for member in members:
            path = Path(member.name)
            if path.is_absolute() or ".." in path.parts or not (member.isfile() or member.isdir()):
                raise ValueError("Quickstart archive contains an unsafe entry")
            if path.parts and path.parts[0] in (".env", "secrets"):
                raise ValueError("A clean-install package must not ship saved credentials")
        if not REQUIRED <= set(names):
            raise ValueError("Quickstart archive lacks required package files, including Console")
        package.extractall(destination, filter="data")
    lock = json.loads((destination / "images.json").read_text())
    if any(not IMAGE.fullmatch(lock.get(name, "")) for name in ("server", "executor", "worker")):
        raise ValueError("Quickstart archive lacks immutable release image pins, including Console")
    check_console_package(lock, destination)
    return lock


def check_console_package(lock: dict, directory: Path) -> None:
    if "consoleBundle" not in lock:
        if not IMAGE.fullmatch(lock.get("console", "")):
            raise ValueError("Quickstart archive lacks immutable release image pins, including Console")
        return
    bundle = lock["consoleBundle"]
    if not CONSOLE_WEB_IMAGE.fullmatch(lock.get("consoleWeb", "")):
        raise ValueError("Console web image must use its immutable release digest")
    if (not isinstance(bundle, dict) or not isinstance(bundle.get("sha256"), str)
            or not re.fullmatch(r"[a-f0-9]{64}", bundle["sha256"])):
        raise ValueError("Console bundle must identify its released SHA256")
    count = bundle.get("files")
    files = {path.relative_to(directory / "console").as_posix()
             for path in (directory / "console").rglob("*") if path.is_file()}
    if type(count) is not int or not 0 < count <= CONSOLE_MAX_FILES or count != len(files):
        raise ValueError("Console bundle file count differs from its release lock")
    if not {"index.html", "config.json"} <= files or not any(name.startswith("_framework/") for name in files):
        raise ValueError("Console bundle lacks its application entrypoints")
    if not (directory / "console.nginx.conf").is_file():
        raise ValueError("Console bundle lacks its HTTPS web configuration")


def check_no_secrets(text: str, credentials: dict[str, str]) -> None:
    if any(secret in text for secret in credentials.values()):
        raise ValueError("Generated credential appears in rendered configuration")


def check_fresh_credentials(previous: dict[str, str], current: dict[str, str]) -> None:
    if not previous or previous.keys() != current.keys() or set(previous.values()) & set(current.values()):
        raise ValueError("The second installation must generate a fresh complete credential set")


def check_services(configuration: dict, observed: list[dict]) -> None:
    expected = configuration["services"]
    by_name = {row["Service"]: row for row in observed}
    if len(observed) != len(by_name) or by_name.keys() != expected.keys():
        raise ValueError("Not every configured service has a container")
    initializers = {name for service in expected.values()
                    for name, dependency in service.get("depends_on", {}).items()
                    if dependency.get("condition") == "service_completed_successfully"}
    for name, row in by_name.items():
        if name in initializers:
            if row.get("State") != "exited" or row.get("ExitCode") != 0:
                raise ValueError("A package initialization service did not complete successfully")
        elif row.get("State") != "running" or row.get("Health") != "healthy":
            raise ValueError("A package service is not running and healthy")


class Installation:
    def __init__(self, directory: Path):
        self.directory = directory
        self.environment = {key: os.environ[key] for key in ("PATH", "HOME", "LANG", "TMPDIR") if key in os.environ}
        anonymous = directory / "anonymous-docker"
        anonymous.mkdir()
        self.environment["DOCKER_CONFIG"] = str(anonymous)

    def run(self, command: list[str], timeout: int = 600) -> str:
        result = subprocess.run(command, cwd=self.directory, env=self.environment, capture_output=True,
                                text=True, timeout=timeout)
        if result.returncode:
            raise RuntimeError(f"{command[0]} returned exit code {result.returncode}; output withheld")
        return result.stdout

    def compose(self, *arguments: str) -> str:
        return self.run(["docker", "compose", *arguments])

    def credentials(self) -> dict[str, str]:
        credentials = {path.name: path.read_text().strip() for path in (self.directory / "secrets").iterdir()
                       if path.is_file() and path.suffix != ".pfx"}
        if not {key.lower() for key in ALL_SECRET_KEYS} <= credentials.keys() or any(
                len(value) < MINIMUM_CREDENTIAL_LENGTH for value in credentials.values()):
            raise ValueError("Generated credential files are missing or invalid")
        return credentials

    def health(self) -> int:
        credentials = self.credentials()
        rendered = self.compose("config", "--format", "json")
        check_no_secrets(rendered + self.compose("config", "--environment") +
                         (self.directory / ".env").read_text(), credentials)
        configuration = json.loads(rendered)
        states = self.compose("ps", "--all", "--format", "json").strip()
        observed = json.loads(states) if states.startswith("[") else [json.loads(line) for line in states.splitlines()]
        check_services(configuration, observed)
        return len(observed)

    def publish(self, blocks: dict[str, str]) -> None:
        publish_sample(self.directory, blocks, self.run)

    def down(self) -> None:
        if not (self.directory / ".env").exists():
            return
        self.compose("down", "--volumes", "--remove-orphans")
        check_empty(self, ("container", "volume"))


def check_empty(installation: Installation, resources: tuple[str, ...]) -> None:
    for resource in resources:
        command = ["docker", resource, "ls", "--quiet"]
        if resource in ("image", "container"):
            command.append("--all")
        if installation.run(command).strip():
            raise ValueError("The dedicated Docker host contains leftover " + resource + " resources")



def check_console_endpoint(directory: Path) -> None:
    certificate = directory / "secrets/console_tls_certificate"
    if (directory / "console").is_dir() and not certificate.is_file():
        raise ValueError("Installed Console lacks its local TLS certificate")
    if certificate.is_file():
        context = ssl.create_default_context(cafile=str(certificate))
        with urllib.request.urlopen("https://localhost:18083/console/", context=context, timeout=15) as response:
            page = response.read().decode("utf-8")
            if response.status != HTTP_OK or not re.search(r'<base\s+href=[\'"]/console/[\'"]', page):
                raise ValueError("Installed Console did not serve its application entrypoint")
        with urllib.request.urlopen("https://localhost:18083/console/config.json", context=context,
                                    timeout=15) as response:
            configuration = json.load(response)
            if response.status != HTTP_OK or not isinstance(configuration, dict) or configuration.get("apiBaseUrl") != "/":
                raise ValueError("Installed Console does not use the same-origin API")
        return
    with urllib.request.urlopen("http://localhost:18083/version.json", timeout=15) as response:
        if response.status != HTTP_OK or not isinstance(json.load(response), dict):
            raise ValueError("Installed Console did not expose its version document")


def exercise(installation: Installation, blocks: dict[str, str]) -> dict:
    original = (installation.directory / "quickstart.py").read_bytes()
    installation.run(["python3", "quickstart.py"])
    default_count = installation.health()
    wait_ready("http://localhost:18080")
    installation.run(["python3", "quickstart.py", "--profile", "console"])
    console_count = installation.health()
    if console_count <= default_count:
        raise ValueError("Console profile did not add a service")
    check_console_endpoint(installation.directory)
    installation.publish(blocks)
    if (installation.directory / "quickstart.py").read_bytes() != original:
        raise ValueError("Documented publication overwrote the packaged initializer")
    credentials = installation.credentials()
    installation.run(["python3", "quickstart.py"])
    installation.health()
    if installation.credentials() != credentials:
        raise ValueError("Reinitialization changed the installation's saved credentials")
    return {"defaultServices": default_count, "consoleServices": console_count,
            "secretFreeConfiguration": True, "publishQuery": True, "reinitializePreservesCredentials": True}


def proof_inputs(path: Path, archive: Path) -> dict:
    metadata = json.loads(path.read_text())
    for key in ("packageSourceSha", "serverSourceSha"):
        if not isinstance(metadata.get(key), str) or not re.fullmatch(r"[a-f0-9]{40}", metadata[key]):
            raise ValueError("Package and server source revisions must be full commit identifiers")
    for key in ("archiveSha256", "publishedArchiveSha256"):
        if not isinstance(metadata.get(key), str) or not re.fullmatch(r"[a-f0-9]{64}", metadata[key]):
            raise ValueError("Input archive digests must be full SHA256 values")
    if type(metadata.get("publishedRunId")) is not int or metadata["publishedRunId"] <= 0:
        raise ValueError("Input must identify its official candidate publication run")
    if metadata.get("packageKind") not in ("candidate", "prospective-pr"):
        raise ValueError("Input must distinguish candidate and prospective PR archives")
    if hashlib.sha256(archive.read_bytes()).hexdigest() != metadata["archiveSha256"]:
        raise ValueError("Downloaded archive does not match its transported input identity")
    if metadata["packageKind"] == "candidate" and (
            metadata["archiveSha256"] != metadata["publishedArchiveSha256"] or
            metadata["packageSourceSha"] != metadata["serverSourceSha"]):
        raise ValueError("Candidate archive identity differs from its official publication")
    return {key: metadata[key] for key in ("packageSourceSha", "serverSourceSha", "archiveSha256",
                                          "publishedArchiveSha256", "publishedRunId", "packageKind")}


@dataclass(frozen=True)
class CandidateArchive:
    path: Path
    revision: str


def run_installation(candidate: CandidateArchive, blocks: dict[str, str], resources: tuple[str, ...]) -> tuple:
    with tempfile.TemporaryDirectory(prefix="honua-package-") as work:
        directory = Path(work)
        lock = unpack(candidate.path, directory)
        installation = Installation(directory)
        try:
            check_empty(installation, resources)
            result = exercise(installation, blocks)
            revision = installation.run(["docker", "image", "inspect", lock["server"], "--format",
                                         '{{index .Config.Labels "org.opencontainers.image.revision"}}']).strip()
            if revision != candidate.revision:
                raise ValueError("Installed serving image does not match the selected candidate source")
            return result, installation.credentials(), lock["version"]
        finally:
            installation.down()


def arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, required=True)
    parser.add_argument("--document", type=Path, required=True)
    parser.add_argument("--receipt", type=Path, required=True)
    parser.add_argument("--input", type=Path, required=True)
    return parser.parse_args()


def main() -> int:
    args = arguments()
    receipt = {"scope": "archived-bootstrap-and-data-plane", "passed": False, "customerJourneyComplete": False,
               "authenticatedConsoleStudio": "pending-package-and-identity-journey",
               "installations": []}
    args.receipt.parent.mkdir(parents=True, exist_ok=True)
    stage = "validate-input"
    try:
        receipt.update(proof_inputs(args.input, args.archive))
        stage = "validate-document"
        blocks = public_blocks(args.document)
        publication_filename(blocks)
        candidate = CandidateArchive(args.archive, receipt["serverSourceSha"])
        previous = None
        for number in (1, 2):
            stage = f"installation-{number}"
            resources = ("image", "container", "volume") if number == 1 else ("container", "volume")
            result, current, version = run_installation(candidate, blocks, resources)
            if previous is not None:
                check_fresh_credentials(previous, current)
                receipt["freshSecondInstallCredentials"] = True
            previous = current
            receipt["installations"].append(result)
            receipt["version"] = version
        receipt.update(passed=True, cleanup=True)
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        receipt.update(failedStage=stage, errorType=type(error).__name__)
        print("Archived quickstart proof failed at " + stage + "; command output withheld")
    finally:
        args.receipt.write_text(json.dumps(receipt, indent=2) + "\n")
    return 0 if receipt["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
