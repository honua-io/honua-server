#!/usr/bin/env python3
"""Offline fixtures for the PR Gate full-shard rule (`full_shard_paths` in the shard map).

A change to authentication, the request pipeline or the shared serializers runs
every required shard, with neither the cap nor the time budget trimming it.
Feature-owned and host-composition changes keep the capped selection. Each run
drives the real CLI exactly as PR Gate calls it.
"""

from __future__ import annotations

import copy
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[3]
SELECTOR = REPO_ROOT / "scripts/ci/compute-affected-shards.py"
CONFIG_PATH = REPO_ROOT / ".github/ci-shards.json"
PR_GATE_CAP = 6
JOB_OUTPUT_LIMIT_UTF16_BYTES = 1024 * 1024

CROSS_CUTTING_CHANGES = (
    [
        "src/Honua.Hosting/Features/Authentication/ApiKeyAuthenticationHandler.cs",
        "src/Honua.Server/Program.cs",
        "tests/dotnet/Honua.Server.Tests/Infrastructure/Authentication/ApiKeyAuthenticationTests.cs",
    ],
    ["src/Honua.Server/Startup/JsonContextRegistration.cs"],
    ["src/Honua.Core/Abstractions/Serialization/PreservedEnumJsonConverter.cs"],
)
CAPPED_CHANGES = (
    "src/Honua.Protocols/OgcClassic/Wps20/Wps20Endpoint.cs",
    "src/Honua.Server/Startup/ImportExportTileOperationsRegistration.cs",
    "src/Honua.Server/Program.cs",
    "src/Honua.Core/Abstractions/Features/Metadata/Abstractions/IMetadataV2GraphProvider.cs",
)


class FixtureError(AssertionError):
    """A fixture expectation was violated."""


def load_selector() -> Any:
    spec = importlib.util.spec_from_file_location("compute_affected_shards", SELECTOR)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


selector = load_selector()


def pr_gate_selection(changed_files: list[str], config_path: Path = CONFIG_PATH) -> dict[str, Any]:
    completed = subprocess.run(
        [sys.executable, str(SELECTOR), "--changed-files", "-", "--cap", str(PR_GATE_CAP),
         "--time-budget", "--config", str(config_path)],
        input="\n".join(changed_files) + "\n", capture_output=True, text=True, cwd=str(REPO_ROOT))
    if completed.returncode != 0:
        raise FixtureError(f"selector exited {completed.returncode}: {completed.stderr[-800:]}")
    return json.loads(completed.stdout)


def check_cross_cutting_changes_run_every_shard(config_path: Path = CONFIG_PATH) -> None:
    config = selector.load_config(CONFIG_PATH)
    required = {shard["name"] for shard in config["shards"] if not shard.get("advisory")}
    for changed in CROSS_CUTTING_CHANGES:
        result = pr_gate_selection(changed, config_path)
        if result["reason"] != selector.FULL_SHARDS_REASON:
            raise FixtureError(f"{changed[0]} did not select every shard; reason {result['reason']!r}")
        if set(result["shards"]) != required or result["dropped"] or result["deferred_to_trunk"]:
            raise FixtureError(f"{changed[0]} selected {len(result['shards'])} of {len(required)} required shards")
        if not result["full_shard_triggers"] or not set(result["full_shard_triggers"]) <= set(changed):
            raise FixtureError(f"{changed[0]} receipt does not name its triggering files")


def check_full_selection_fits_the_job_output_limit() -> None:
    with tempfile.TemporaryDirectory() as directory:
        output_path = Path(directory) / "github-output"
        completed = subprocess.run(
            [sys.executable, str(SELECTOR), "--changed-files", "-", "--cap", str(PR_GATE_CAP),
             "--time-budget", "--annotate-resources", "--github-output"],
            input="\n".join(CROSS_CUTTING_CHANGES[0]) + "\n", capture_output=True, text=True,
            cwd=str(REPO_ROOT), env={**os.environ, "GITHUB_OUTPUT": str(output_path)})
        if completed.returncode != 0:
            raise FixtureError(f"selector exited {completed.returncode}: {completed.stderr[-800:]}")
        outputs = output_path.read_text(encoding="utf-8")
    size = len(outputs.encode("utf-16-le"))
    if size >= JOB_OUTPUT_LIMIT_UTF16_BYTES:
        raise FixtureError(f"a full selection writes {size} UTF-16 bytes of job outputs, past the 1 MiB limit")


def check_other_changes_stay_capped() -> None:
    for changed in CAPPED_CHANGES:
        result = pr_gate_selection([changed])
        if result["reason"] == selector.FULL_SHARDS_REASON or result.get("full_shard_triggers"):
            raise FixtureError(f"{changed} escalated to every shard")
        if len(result["shards"]) > selector.selection_limit(result["selected"], PR_GATE_CAP) + len(result["run_all_pins"]):
            raise FixtureError(f"{changed} selected {len(result['shards'])} shards past the cap")


def expect_check_rejects_a_map_without_full_shard_paths() -> None:
    mutated = copy.deepcopy(selector.load_config(CONFIG_PATH))
    mutated.pop(selector.FULL_SHARD_PATHS_KEY, None)
    with tempfile.TemporaryDirectory() as directory:
        mutated_path = Path(directory) / "ci-shards.json"
        mutated_path.write_text(json.dumps(mutated), encoding="utf-8")
        try:
            check_cross_cutting_changes_run_every_shard(mutated_path)
        except FixtureError:
            return
    raise FixtureError("the full-shard check accepted a shard map with no full_shard_paths")


def pr_gate_outputs(changed_files: list[str], config_path: Path = CONFIG_PATH) -> dict[str, str]:
    with tempfile.TemporaryDirectory() as directory:
        output_path = Path(directory) / "github-output"
        completed = subprocess.run(
            [sys.executable, str(SELECTOR), "--changed-files", "-", "--cap", str(PR_GATE_CAP),
             "--time-budget", "--annotate-resources", "--github-output", "--config", str(config_path)],
            input="\n".join(changed_files) + "\n", capture_output=True, text=True,
            cwd=str(REPO_ROOT), env={**os.environ, "GITHUB_OUTPUT": str(output_path)})
        if completed.returncode != 0:
            raise FixtureError(f"selector exited {completed.returncode}: {completed.stderr[-800:]}")
        outputs: dict[str, str] = {}
        for line in output_path.read_text(encoding="utf-8").splitlines():
            key, _, value = line.partition("=")
            outputs[key] = value
        return outputs


def check_full_selection_caps_max_parallel_and_capped_keeps_full_width() -> None:
    full = pr_gate_outputs(CROSS_CUTTING_CHANGES[0])
    if (int(full.get("max_parallel_server", "0")) != selector.FULL_SELECTION_SERVER_MAX_PARALLEL
            or int(full.get("max_parallel_other", "0")) != selector.FULL_SELECTION_OTHER_MAX_PARALLEL):
        raise FixtureError(
            f"full selection emitted max_parallel_server={full.get('max_parallel_server')!r}, "
            f"max_parallel_other={full.get('max_parallel_other')!r}"
        )
    capped = pr_gate_outputs([CAPPED_CHANGES[0]])
    server_count = len(json.loads(capped["matrix_server"]))
    other_count = len(json.loads(capped["matrix_other"]))
    if (int(capped.get("max_parallel_server", "0")) != max(server_count, 1)
            or int(capped.get("max_parallel_other", "0")) != max(other_count, 1)):
        raise FixtureError(
            f"capped selection did not keep full width: server={capped.get('max_parallel_server')!r} "
            f"(count={server_count}), other={capped.get('max_parallel_other')!r} (count={other_count})"
        )
    workflow_text = (REPO_ROOT / ".github/workflows/pr-gate.yml").read_text(encoding="utf-8")
    for key in ("max_parallel_server", "max_parallel_other"):
        expected = f"max-parallel: ${{{{ fromJson(needs.affected-shards-select.outputs.{key} || '256') }}}}"
        if expected not in workflow_text:
            raise FixtureError(f"pr-gate.yml missing {expected!r}")


def main() -> int:
    check_cross_cutting_changes_run_every_shard()
    check_full_selection_fits_the_job_output_limit()
    check_other_changes_stay_capped()
    check_full_selection_caps_max_parallel_and_capped_keeps_full_width()
    expect_check_rejects_a_map_without_full_shard_paths()
    print(f"full-shard-paths=ok ({len(CROSS_CUTTING_CHANGES)} cross-cutting changes run every shard, "
          f"{len(CAPPED_CHANGES)} other changes stay capped)")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except FixtureError as error:
        print(f"::error::validate-full-shard-paths: {error}", file=sys.stderr)
        raise SystemExit(1)
