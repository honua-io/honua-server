"""Stubbed shell runner for executing release-bundle.yml promote and integration steps."""
from dataclasses import dataclass
import json
import os
from pathlib import Path
import subprocess
import tempfile

MISSING_REGISTRY = "<missing>"
DEFAULT_CANDIDATE_SHA = "a" * 40
MOVED_SHA = "f" * 40

GH_STUB = """#!/usr/bin/env python3
import json, os, sys
from pathlib import Path

config = json.loads(Path(os.environ["STUB_CONFIG"]).read_text(encoding="utf-8"))
if len(sys.argv) < 3 or sys.argv[1] != "api":
    sys.exit(f"unexpected gh call: {sys.argv[1:]}")
parts = sys.argv[2].split("/")
if len(parts) != 5 or parts[0] != "repos" or parts[3] != "commits":
    sys.exit(f"unexpected gh api path: {sys.argv[2]}")
repo = f"{parts[1]}/{parts[2]}"
sha = config["trunk_shas"].get(repo)
if not sha:
    sys.exit(f"missing trunk sha for {repo}")
print(sha)
"""

DOCKER_STUB = """#!/usr/bin/env python3
import json, os, sys
from pathlib import Path

with Path(os.environ["DOCKER_LOG"]).open("a", encoding="utf-8") as handle:
    handle.write(json.dumps(sys.argv[1:]) + "\\n")
with Path(os.environ["EVENT_LOG"]).open("a", encoding="utf-8") as handle:
    handle.write(json.dumps({"kind": "docker", "args": sys.argv[1:]}) + "\\n")
"""

DISPATCH_STUB = """#!/usr/bin/env python3
import json, os, sys
from pathlib import Path

config = json.loads(Path(os.environ["STUB_CONFIG"]).read_text(encoding="utf-8"))
record = {"kind": "dispatch", "inputs": []}
index = 1
while index < len(sys.argv):
    flag = sys.argv[index]
    value = sys.argv[index + 1]
    if flag == "--input":
        record["inputs"].append(value)
    else:
        record[flag.lstrip("-").replace("-", "_")] = value
    index += 2
with Path(os.environ["DISPATCH_LOG"]).open("a", encoding="utf-8") as handle:
    handle.write(json.dumps(record) + "\\n")
with Path(os.environ["EVENT_LOG"]).open("a", encoding="utf-8") as handle:
    handle.write(json.dumps(record) + "\\n")
result = config["dispatch_results"].get(record["id"])
if result is None:
    sys.exit(f"unexpected dispatch id: {record['id']}")
print(json.dumps(result))
"""


@dataclass(frozen=True)
class PromoteScenario:
    channel: str = "ga"
    trunk_sha_overrides: dict[str, str] | None = None
    dispatch_overrides: dict[str, dict] | None = None
    registry_text: str | None = None


@dataclass(frozen=True)
class IntegrationScenario:
    current_sha: str = DEFAULT_CANDIDATE_SHA
    trunk_sha: str | None = None
    dispatch_overrides: dict[str, dict] | None = None


PROMOTE_FAILURE_CASES = (
    ("failed-publish", PromoteScenario(
        dispatch_overrides={"sdk-js-promote": {"id": "sdk-js-promote", "conclusion": "failure", "headSha": f"{2:040x}"}},
    ), 2),
    ("published-sha-drift", PromoteScenario(
        dispatch_overrides={"sdk-js-promote": {"id": "sdk-js-promote", "conclusion": "success", "headSha": MOVED_SHA}},
    ), 2),
    ("trunk-moved-before-publish", PromoteScenario(
        trunk_sha_overrides={"honua-io/honua-sdk-js": MOVED_SHA},
    ), 0),
    ("missing-registry", PromoteScenario(registry_text=MISSING_REGISTRY), 0),
)

INTEGRATION_SHA_DRIFT_SCENARIO = IntegrationScenario(
    dispatch_overrides={"server-cite-conformance": {
        "id": "server-cite-conformance", "conclusion": "success", "headSha": MOVED_SHA,
    }},
)


@dataclass(frozen=True)
class StepRunResult:
    returncode: int
    stdout: str
    stderr: str
    dispatches: list[dict]
    docker_calls: list[list[str]]
    events: list[dict]
    integration_evidence: list[dict]


def _write_executable(path: Path, body: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(body, encoding="utf-8")
    path.chmod(0o755)


def _read_jsonl(path: Path) -> list:
    if not path.exists():
        return []
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def _write_stubs(work: Path, config: dict) -> dict[str, str]:
    stub_bin = work / "bin"
    _write_executable(stub_bin / "gh", GH_STUB)
    _write_executable(stub_bin / "docker", DOCKER_STUB)
    _write_executable(work / "scripts/release/dispatch-and-wait.sh", DISPATCH_STUB)
    config_path = work / "stub-config.json"
    config_path.write_text(json.dumps(config), encoding="utf-8")
    return {
        "PATH": f"{stub_bin}:{os.environ['PATH']}",
        "STUB_CONFIG": str(config_path),
        "DISPATCH_LOG": str(work / "dispatch.jsonl"),
        "DOCKER_LOG": str(work / "docker.jsonl"),
        "EVENT_LOG": str(work / "events.jsonl"),
    }


def _seed_promote_workspace(work: Path, root: Path, scenario: PromoteScenario) -> dict:
    registry_source = (root / "eng/release/bundle-suites.v1.json").read_text(encoding="utf-8")
    registry = json.loads(registry_source)
    if scenario.registry_text != MISSING_REGISTRY:
        target = work / "eng/release/bundle-suites.v1.json"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(registry_source if scenario.registry_text is None else scenario.registry_text, encoding="utf-8")

    publish_rows = []
    compat_rows = []
    trunk_shas: dict[str, str] = {}
    dispatch_results: dict[str, dict] = {}
    for index, entry in enumerate(registry["sdk"], start=1):
        sha = f"{index:040x}"
        sdk_id = entry["id"]
        trunk_shas[entry["owningRepo"]] = sha
        publish_rows.append(json.dumps({"id": f"{sdk_id}-publish", "headSha": sha}))
        if entry.get("compatWorkflow") and not entry.get("refactorPending", False):
            compat_rows.append(json.dumps({"id": sdk_id, "headSha": sha}))
        dispatch_results[f"{sdk_id}-promote"] = {"id": f"{sdk_id}-promote", "conclusion": "success", "headSha": sha}

    downloads = work / "artifacts/release/downloads"
    downloads.mkdir(parents=True, exist_ok=True)
    (downloads / "sdk-publish-evidence.ndjson").write_text("\n".join(publish_rows) + "\n", encoding="utf-8")
    (downloads / "sdk-evidence.ndjson").write_text("\n".join(compat_rows) + "\n", encoding="utf-8")
    trunk_shas.update(scenario.trunk_sha_overrides or {})
    dispatch_results.update(scenario.dispatch_overrides or {})
    return {"trunk_shas": trunk_shas, "dispatch_results": dispatch_results}


def run_promote_step(script: str, root: Path, scenario: PromoteScenario) -> StepRunResult:
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        config = _seed_promote_workspace(work, root, scenario)
        env = {
            **_write_stubs(work, config),
            "RELEASE_ID": "honua-2026-12-ga",
            "IMAGE_REF": "ghcr.io/honua-io/honua-server",
            "IMAGE_DIGEST": "sha256:" + "1" * 64,
            "CHANNEL": scenario.channel,
            "REGISTRY_GHCR": "ghcr.io",
            "IMAGE_NAME": "honua-io/honua-server",
        }
        proc = subprocess.run(["bash", "-c", script], cwd=work, env=env, capture_output=True, text=True)
        return StepRunResult(
            returncode=proc.returncode,
            stdout=proc.stdout,
            stderr=proc.stderr,
            dispatches=_read_jsonl(work / "dispatch.jsonl"),
            docker_calls=_read_jsonl(work / "docker.jsonl"),
            events=_read_jsonl(work / "events.jsonl"),
            integration_evidence=[],
        )


def run_integration_step(script: str, root: Path, scenario: IntegrationScenario) -> StepRunResult:
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        target = work / "eng/release/bundle-suites.v1.json"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text((root / "eng/release/bundle-suites.v1.json").read_text(encoding="utf-8"), encoding="utf-8")
        dispatch_results = {
            "server-cite-conformance": {
                "id": "server-cite-conformance",
                "conclusion": "success",
                "headSha": scenario.current_sha,
            },
            "console-admin-integration": {
                "id": "console-admin-integration",
                "conclusion": "success",
                "headSha": "c" * 40,
            },
        }
        dispatch_results.update(scenario.dispatch_overrides or {})
        config = {
            "trunk_shas": {"honua-io/honua-server": scenario.trunk_sha or scenario.current_sha},
            "dispatch_results": dispatch_results,
        }
        env = {
            **_write_stubs(work, config),
            "IMAGE_REF": "ghcr.io/honua-io/honua-server",
            "IMAGE_DIGEST": "sha256:" + "1" * 64,
            "CURRENT_REPOSITORY": "honua-io/honua-server",
            "CURRENT_SHA": scenario.current_sha,
        }
        proc = subprocess.run(["bash", "-c", script], cwd=work, env=env, capture_output=True, text=True)
        return StepRunResult(
            returncode=proc.returncode,
            stdout=proc.stdout,
            stderr=proc.stderr,
            dispatches=_read_jsonl(work / "dispatch.jsonl"),
            docker_calls=[],
            events=_read_jsonl(work / "events.jsonl"),
            integration_evidence=_read_jsonl(work / "artifacts/release/integration-evidence.ndjson"),
        )
