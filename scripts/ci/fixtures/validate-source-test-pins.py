#!/usr/bin/env python3
"""A change to a source file whose tests live in another folder runs those tests in PR Gate."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[3]
SELECTOR = REPO_ROOT / "scripts/ci/compute-affected-shards.py"
SHARD_MAP = REPO_ROOT / ".github/ci-shards.json"

FEATURE_STORE = "src/Honua.Db/Postgres/Features/FeatureStore/Services/"
CONTROL_PLANE_JOBS = "src/Honua.Jobs/Features/ControlPlane/"

EDIT_WRITER_TESTS = [
    "FeatureServerWriteRoundTripTests",
    "OgcFeaturesWriteRoundTripTests",
    "Wfs20WriteRoundTripTests",
    "GrpcWriteRoundTripTests",
    "FeatureServerApplyEditsTransactionalCancellationTests",
    "FeatureServerGdbVersionFlowTests",
    "VersionManagementPostRowsVisibilityTests",
]
RETRY_KEY_TESTS = [
    "FeatureServerApplyEditsIdempotentReplayTests",
    "GrpcApplyEditsCrossNodeIdempotencyTests",
    "OgcFeaturesIdempotencyTests",
    "AttachmentEndpointTests",
    "ImportEndpointDisconnectIdempotencyTests",
    "IdempotentUrlImportEndpointTests",
]
APPROVAL_TESTS = ["ProposalEndpointsTests", "AdminMetadataHistoryAndSchemasTests", "AgentRouteAdmissionTests"]
PROPOSAL_STORE_TESTS = [
    "PostgresOperationProposalStoreTests",
    "ProposalEndpointsTests",
    "CapabilityManifestEndpointTests",
    "AdminRealtimeGroupsTests",
]
JOB_CONSUMERS = ["GeoservicesImportJobTests", "MapServerExportTilesJobEndpointTests", "ExportJobTests"]
# Written out here, not read from the shard map, so that dropping a route from the map fails.
# One file at least for each path the map pins.
REQUIRED_TESTS = {
    f"{FEATURE_STORE}FeatureDataAccess.CallerTransaction.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.EditSession.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.Edits.Commit.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.ExpectedAbsence.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.OperationEvidence.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.RowSecurityWriteCheck.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.VersionEdits.cs": EDIT_WRITER_TESTS,
    f"{FEATURE_STORE}FeatureDataAccess.VersionEdits.Helpers.cs": EDIT_WRITER_TESTS,
    "src/Honua.Core/Abstractions/Features/Edit/Receipts/IIdempotencyReservationStore.cs": RETRY_KEY_TESTS,
    "src/Honua.Core/Core/Features/Edit/Receipts/FeatureEditReceiptCache.cs": RETRY_KEY_TESTS,
    f"{FEATURE_STORE}PostgresFeatureEditIdempotencyReceipts.cs": RETRY_KEY_TESTS,
    "src/Honua.Hosting/Features/Security/HttpWriteIdempotency.cs": RETRY_KEY_TESTS,
    "src/Honua.Hosting/Features/Security/IdempotencyCaller.cs": RETRY_KEY_TESTS,
    "src/Honua.Server/Features/Infrastructure/SecurityState/PostgresIdempotencyReservationStore.cs": RETRY_KEY_TESTS,
    "src/Honua.Server/Features/Admin/AgentApprovalFilter.cs": APPROVAL_TESTS,
    "src/Honua.Server/Features/Admin/AgentRouteAdmissionMiddleware.cs": APPROVAL_TESTS,
    "src/Honua.Server/Features/ControlPlane/PostgresOperationProposalStore.cs": PROPOSAL_STORE_TESTS,
    f"{CONTROL_PLANE_JOBS}JobExecutionService.ClaimLoops.cs": JOB_CONSUMERS,
    f"{CONTROL_PLANE_JOBS}JobExecutionService.cs": JOB_CONSUMERS,
    f"{CONTROL_PLANE_JOBS}PostgresExecutionJobStore.cs": JOB_CONSUMERS,
    f"{CONTROL_PLANE_JOBS}PostgresJobQueue.cs": JOB_CONSUMERS,
}
UNPINNED_NEIGHBOUR = f"{FEATURE_STORE}FeatureDataAccess.Query.cs"


class FixtureError(Exception):
    """A pinned route is missing or reaches too far."""


def load_selector() -> Any:
    spec = importlib.util.spec_from_file_location("compute_affected_shards", SELECTOR)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def select(selector: Any, changed: str) -> dict[str, Any]:
    """The selection PR Gate makes for a one-file change: the default cap and the time budget."""
    with tempfile.TemporaryDirectory() as scratch:
        changed_files = Path(scratch) / "changed.txt"
        changed_files.write_text(f"{changed}\n", encoding="utf-8")
        receipt = Path(scratch) / "selection.json"
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            selector.main(["--changed-files", str(changed_files), "--time-budget", "--json", str(receipt)])
        return json.loads(receipt.read_text(encoding="utf-8"))


def check_required_tests_run(selector: Any, config: dict[str, Any]) -> None:
    for changed, tests in REQUIRED_TESTS.items():
        if not (REPO_ROOT / changed).is_file():
            raise FixtureError(f"{changed} no longer exists; name the file that replaced it")
        selection = select(selector, changed)
        missing = set(selector.shards_running(REPO_ROOT, config, tests)) - set(selection["shards"])
        if missing:
            raise FixtureError(f"{changed} does not run {sorted(missing)} before merge")
        ranked = [entry for entry in selection["selected"] if not entry["pinned"]]
        accounted = len(selection["shards"]) + len(selection["deferred_to_trunk"])
        if accounted != selection["candidate_count"]:
            raise FixtureError(f"{changed}: {selection['candidate_count']} candidates, but {accounted} run or are deferred")
        if len(ranked) < min(selector.DEFAULT_CAP, selection["candidate_count"] - len(selection["pins"])):
            raise FixtureError(f"{changed}: pinned shards used up the places of ranked ones: {selection['shards']}")


def check_map_entries_are_live(selector: Any, config: dict[str, Any]) -> None:
    tracked = subprocess.check_output(["git", "ls-files", "src"], cwd=REPO_ROOT, text=True).splitlines()
    for pin in config[selector.run_all_pins.SOURCE_PINS_KEY]:
        selector.shards_running(REPO_ROOT, config, pin["tests"])
        dead = [prefix for prefix in pin["paths"] if not any(path.startswith(prefix) for path in tracked)]
        if dead:
            raise FixtureError(f"source_test_pins names paths no file starts with: {dead}")
        unproven = [prefix for prefix in pin["paths"] if not any(path.startswith(prefix) for path in REQUIRED_TESTS)]
        if unproven:
            raise FixtureError(f"add a file under each of these pinned paths to REQUIRED_TESTS: {unproven}")


def check_neighbours_stay_unpinned(selector: Any) -> None:
    selection = select(selector, UNPINNED_NEIGHBOUR)
    if selection["pins"]:
        raise FixtureError(f"{UNPINNED_NEIGHBOUR} runs pinned shards {selection['pins']}")


def main() -> int:
    selector = load_selector()
    config = json.loads(SHARD_MAP.read_text(encoding="utf-8"))
    check_map_entries_are_live(selector, config)
    check_required_tests_run(selector, config)
    check_neighbours_stay_unpinned(selector)
    print("source test pins: every listed source file runs its tests before merge")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except FixtureError as error:
        print(f"source test pins: {error}", file=sys.stderr)
        raise SystemExit(1)
