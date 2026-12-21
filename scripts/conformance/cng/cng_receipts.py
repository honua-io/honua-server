"""Producer-strict certification receipts for the governed CNG cells.

A nightly certification dispatch supplies a bounded
``honua.protocol-producer-context/v1`` requirements context naming the exact
candidate, the requirements revision and one row per governed cell. Each row
must equal this producer's own assignment for that cell; only ``maturity`` and
``required_tier`` come from the governed input. Unknown, duplicated or altered
rows fail closed. Every executed cell with a row then carries a
``honua.certification-evidence-receipt/v2`` receipt whose hashed identity binds
that context, the candidate and the dispatched producer run.
"""
from __future__ import annotations

import base64
import hashlib
import json
import re
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, NamedTuple

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "certification"))
from producer_context import load_envelope  # noqa: E402

PRODUCER = "honua-server-cng"
RECEIPT_SCHEMA = "honua.certification-evidence-receipt/v2"
DEPLOYMENT_TARGET = "local-docker"
AUTH_POLICY_REVISION = "anonymous-v1"
SOURCE_SHA_PLACEHOLDER = "{source_sha}"
ROW_KEYS = frozenset({
    "capability_key", "surface", "operation", "canonical_client", "client_version",
    "client_lane", "deployment_target", "fixture_revision", "contract_revision",
    "auth_policy_revision", "scenario_facets", "maturity", "required_tier",
})
GOVERNED_TOKEN = re.compile(r"[A-Za-z0-9][A-Za-z0-9._/-]{0,199}")
EVIDENCE_URI = "https://evidence.honua.io/data/sha256/"


class Candidate(NamedTuple):
    """The exact candidate and producer a requirements context must name."""

    source_sha: str
    producer_source_sha: str
    image_digest: str
    cut_at: str
    fixture_revision: str


class ReceiptRun(NamedTuple):
    """What every receipt of one run binds besides its own cell."""

    producer_run: dict
    candidate_cut_at: str
    artifacts_digest: str


def load_requirements(path: Path, candidate: Candidate, assignments: dict) -> dict[tuple, dict]:
    """Admit the governed rows for this candidate, keyed by (surface, operation, client)."""
    envelope = load_envelope(
        path, PRODUCER, candidate.source_sha, candidate.producer_source_sha,
        candidate.image_digest, candidate.cut_at)
    rows = envelope["requirements"]
    if not isinstance(rows, list) or not rows:
        raise ValueError("CNG requirements context requires nonempty rows")
    governed: dict[tuple, dict] = {}
    for row in rows:
        identity = _admit_row(row, candidate, assignments)
        if identity in governed:
            raise ValueError(f"CNG requirements context duplicates {'/'.join(identity)}")
        governed[identity] = {**row, "requirements_revision": envelope["requirements_revision"]}
    return governed


def _admit_row(row: Any, candidate: Candidate, assignments: dict) -> tuple:
    if not isinstance(row, dict) or set(row) != ROW_KEYS:
        raise ValueError("CNG requirements context row has unknown or missing fields")
    identity = (row["surface"], row["operation"], row["canonical_client"])
    assignment = assignments.get(identity)
    if assignment is None:
        raise ValueError(f"CNG requirements context names an ungoverned cell {identity!r}")
    expected = {
        "capability_key": assignment.capability_key,
        "client_version": assignment.version,
        "client_lane": assignment.lane,
        "deployment_target": DEPLOYMENT_TARGET,
        "fixture_revision": candidate.fixture_revision,
        "contract_revision": assignment.contract_revision,
        "auth_policy_revision": AUTH_POLICY_REVISION,
        "scenario_facets": list(assignment.facets),
    }
    supplied = {key: row[key] for key in expected}
    if isinstance(supplied["fixture_revision"], str):
        supplied["fixture_revision"] = supplied["fixture_revision"].replace(
            SOURCE_SHA_PLACEHOLDER, candidate.source_sha)
    if supplied != expected:
        raise ValueError(f"CNG requirements context row {'/'.join(identity)} differs from the "
                         "source-owned assignment")
    for field in ("maturity", "required_tier"):
        if not isinstance(row[field], str) or not GOVERNED_TOKEN.fullmatch(row[field]):
            raise ValueError(f"CNG requirements context row {'/'.join(identity)} has invalid {field}")
    return identity


def with_receipt(observation: dict, requirement: dict, run: ReceiptRun) -> dict:
    """Return the executed cell bound to its v2 receipt, its evidence pointing at that receipt."""
    if _instant(observation["started_at"]) < _instant(run.candidate_cut_at):
        raise ValueError(f"{observation['surface']}/{observation['operation']}/"
                         f"{observation['canonical_client']} started before the candidate cut")
    governed = {key: requirement[key] for key in ("maturity", "required_tier", "requirements_revision")}
    identity = {key: observation[key] for key in (
        "surface", "operation", "canonical_client", "client_version", "deployment_target",
        "source_sha", "producer_source_sha", "image_digest", "fixture_revision",
        "contract_revision", "auth_policy_revision", "started_at", "completed_at")}
    identity.update(governed, capability_key=requirement["capability_key"],
                    producer_run=dict(run.producer_run), candidate_cut_at=run.candidate_cut_at)
    payload = {key: observation.get(key) for key in (
        "artifact_producer", "honua_in_loop", "budget_profile", "budget_results",
        "skip_reason", "failure_reason")}
    payload["artifacts_digest"] = run.artifacts_digest
    result = observation["result"]
    receipt = {
        "schema": RECEIPT_SCHEMA,
        "identity": identity,
        "result": result,
        "facets": {facet: result for facet in requirement["scenario_facets"]},
        "payload_base64": base64.b64encode(_canonical(payload)).decode("ascii"),
    }
    digest = f"sha256:{hashlib.sha256(_canonical(receipt)).hexdigest()}"
    return {
        **observation,
        **governed,
        "producer_run": dict(run.producer_run),
        "evidence_receipt": receipt,
        "evidence_digest": digest,
        "evidence_uri": EVIDENCE_URI + digest.removeprefix("sha256:"),
        "facet_results": {
            facet: {"result": result, "evidence_digest": digest} for facet in requirement["scenario_facets"]
        },
    }


def _canonical(value: dict) -> bytes:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def _instant(value: str) -> datetime:
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError(f"timestamp must include a timezone: {value}")
    return parsed.astimezone(timezone.utc)
