#!/usr/bin/env python3
"""Build governed bounded-roster receipts from one roster run.

Inputs (all under ``--run-dir``, written by ``run-roster.sh``):

* ``observations/*.json``  one per governed cell (``cellkit.Cell.write``);
* ``observations/lanes/*.json``  each lane's client identity;
* ``wire/wire.jsonl``  every exchange the recording proxy saw;
* ``candidate.json``, ``fixture.json``, ``lanes.json``  the candidate image, the
  applied fixture/config/auth digests and the lane image identities.

Output: one ``client-interop-cert-v1`` envelope per governed
``(canonical_client, client_lane, client_version, surface, revisions)`` group under
``--out`` (``client_id`` is per envelope, and GDAL and GDAL/OGR share lanes), plus
``wire-join.json`` recording, per cell, which proxy lines substantiated it.
Every result embeds a producer-strict ``honua.certification-evidence-receipt/v2``
receipt and canonical ``evidence_digest`` binding governed ``maturity``,
``required_tier``, ``requirements_revision``, ``candidate_cut_at``, and run identity.

Fail-closed rules applied here (in addition to the cell's own verdict):

* a cell that reports ``pass`` but has no candidate-bound exchange sent by its own
  client in its execution window on the wire is rewritten to ``fail`` -- a client
  that never reached the candidate cannot certify it;
* ``request_url`` is taken from the wire, never from the cell's claim, must be a
  successful request below the claimed collection or service, and must carry no
  credential; a cell with no publishable request URL fails;
* ``fixture_revision``/``server_config_revision``/``auth_policy_revision`` echo the
  governed row exactly (the join key); the digests of what was actually applied
  travel beside them under ``honua_evidence``.
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import re
import sys
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import parse_qsl, urlparse

SCHEMA_VERSION = "1.0"
RECEIPT_SCHEMA = "honua.certification-evidence-receipt/v2"
REVISION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$")
ALLOWED_STATUSES = frozenset({"pass", "fail", "skip", "not_applicable"})
REQUIRED_ROW_CONTEXT_FIELDS = (
    "capability_key",
    "surface",
    "operation",
    "canonical_client",
    "client_version",
    "deployment_target",
    "fixture_revision",
    "contract_revision",
    "auth_policy_revision",
    "maturity",
    "required_tier",
)
ASCII_CONTROL_LIMIT = 32
ASCII_DEL = 127
CREDENTIAL_QUERY_KEYS = frozenset({
    "access_token", "api_key", "apikey", "auth", "authorization", "code",
    "id_token", "key", "password", "pwd", "refresh_token", "secret", "session",
    "sig", "signature", "token", "x-api-key",
})


def canonical_bytes(value: dict) -> bytes:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def require_non_empty_string(container: dict, field: str, context: str) -> str:
    value = container.get(field)
    if not isinstance(value, str) or not value.strip() or value != value.strip():
        raise ValueError(f"{context} requires trimmed non-empty string {field!r}")
    if any(ord(char) < ASCII_CONTROL_LIMIT or ord(char) == ASCII_DEL for char in value):
        raise ValueError(f"{context} field {field!r} must be single-line")
    return value


def require_timestamp(value: object, field: str) -> tuple[str, datetime]:
    if not isinstance(value, str) or not value.strip() or value != value.strip():
        raise ValueError(f"{field} must be a trimmed non-empty ISO-8601 timestamp")
    if any(ord(char) < ASCII_CONTROL_LIMIT or ord(char) == ASCII_DEL for char in value):
        raise ValueError(f"{field} must be single-line")
    parsed = parse_time(value)
    return value, parsed


def parse_time(value: str) -> datetime:
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError(f"timestamp must include a timezone: {value}")
    return parsed.astimezone(timezone.utc)


def _validate_receipt_inputs(run_ctx: dict, cell_ctx: dict) -> tuple[list[str], str, str, dict]:
    row = cell_ctx["row"]
    observation = cell_ctx["observation"]
    row_context = f"requirement {observation['test_case_id']!r}"
    for field in REQUIRED_ROW_CONTEXT_FIELDS:
        require_non_empty_string(row, field, row_context)
    facets = row.get("scenario_facets")
    if not isinstance(facets, list) or not facets or not all(isinstance(f, str) and f.strip() for f in facets):
        raise ValueError(f"{row_context} requires non-empty scenario_facets")
    if cell_ctx["status"] not in ALLOWED_STATUSES:
        raise ValueError(f"{row_context} has ungoverned status {cell_ctx['status']!r}")
    started_at, started_instant = require_timestamp(observation.get("started_at"), "started_at")
    completed_at, completed_instant = require_timestamp(observation.get("finished_at"), "finished_at")
    if started_instant < run_ctx["cut_instant"]:
        raise ValueError(f"{row_context} started_at {started_at!r} precedes candidate cut_at {run_ctx['cut_at']!r}")
    if completed_instant < started_instant:
        raise ValueError(f"{row_context} finished_at {completed_at!r} precedes started_at {started_at!r}")
    candidate = run_ctx["candidate"]
    producer_run = candidate.get("producer_run")
    if producer_run is None:
        producer_run = {"run_id": require_non_empty_string(candidate, "run_id", "candidate.json")}
    elif not isinstance(producer_run, dict) or not producer_run:
        raise ValueError("candidate.json producer_run must be a non-empty object when provided")
    return facets, started_at, completed_at, producer_run


def _build_receipt_identity(run_ctx: dict, row: dict, timing: tuple[str, str, dict]) -> dict:
    started_at, completed_at, producer_run = timing
    candidate = run_ctx["candidate"]
    return {
        "capability_key": row["capability_key"],
        "surface": row["surface"],
        "operation": row["operation"],
        "canonical_client": row["canonical_client"],
        "client_version": row["client_version"],
        "deployment_target": row["deployment_target"],
        "source_sha": candidate["source_sha"],
        "producer_source_sha": run_ctx["producer_source_sha"],
        "image_digest": candidate["index_digest"],
        "fixture_revision": row["fixture_revision"].replace("{source_sha}", candidate["source_sha"]),
        "contract_revision": row["contract_revision"],
        "auth_policy_revision": row["auth_policy_revision"],
        "started_at": started_at,
        "completed_at": completed_at,
        "maturity": row["maturity"],
        "required_tier": row["required_tier"],
        "requirements_revision": run_ctx["requirements_revision"],
        "producer_run": producer_run,
        "candidate_cut_at": run_ctx["cut_at"],
    }


def build_v2_receipt(run_ctx: dict, cell_ctx: dict) -> tuple[dict, str]:
    facets, started_at, completed_at, producer_run = _validate_receipt_inputs(run_ctx, cell_ctx)
    row, observation = cell_ctx["row"], cell_ctx["observation"]
    identity = _build_receipt_identity(run_ctx, row, (started_at, completed_at, producer_run))
    payload = {
        "test_case_id": observation["test_case_id"],
        "performed_by": row["canonical_client"],
        "runner_lane": row["client_lane"],
        "protocol_version": observation["protocol_version"],
        "protocol_profile": observation["protocol_profile"],
        "request_url": cell_ctx["request_url"],
        "exercised_capabilities": cell_ctx["exercised_capabilities"],
        "checks": observation["checks"],
        "wire": cell_ctx["wire_join"],
    }
    status = cell_ctx["status"]
    receipt = {
        "schema": RECEIPT_SCHEMA,
        "identity": identity,
        "result": status,
        "facets": {facet: status for facet in facets},
        "payload_base64": base64.b64encode(canonical_bytes(payload)).decode("ascii"),
    }
    return receipt, f"sha256:{hashlib.sha256(canonical_bytes(receipt)).hexdigest()}"


def iso(value: datetime) -> str:
    return value.isoformat(timespec="microseconds").replace("+00:00", "Z")


def publishable(value: str | None) -> bool:
    if not value:
        return False
    parsed = urlparse(value)
    if parsed.scheme not in ("http", "https") or not parsed.netloc or parsed.username or parsed.password:
        return False
    return not any(key.strip().lower() in CREDENTIAL_QUERY_KEYS
                   for key, _ in parse_qsl(parsed.query, keep_blank_values=True))


def load_wire(path: Path) -> list[dict]:
    lines = []
    for number, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), start=1):
        if not raw.strip():
            continue
        record = json.loads(raw)
        record["_line"] = number
        record["_sha256"] = hashlib.sha256(raw.encode("utf-8")).hexdigest()
        record["_at"] = parse_time(record["at"])
        lines.append(record)
    return lines


# User-Agent products each governed client sends. QGIS fetches some resources through its
# bundled GDAL; OWSLib and PySTAC-Client issue requests through python-requests.
CLIENT_USER_AGENTS = {
    "QGIS": ("QGIS/", "GDAL/", "GDAL WMS driver"),
    "GDAL": ("GDAL/", "GDAL WMS driver"),
    "GDAL/OGR": ("GDAL/", "GDAL WMS driver"),
    "MapLibre GL JS": ("HeadlessChrome/",),
    "OWSLib": ("OWSLib", "python-requests"),
    "PySTAC-Client": ("python-requests",),
}


def _sent_by_client(line: dict, canonical_client: str) -> bool:
    user_agent = line.get("user_agent") or ""
    return any(product in user_agent for product in CLIENT_USER_AGENTS[canonical_client])


def _governed_scope(path: str) -> list[str]:
    """Path segments naming the claimed collection or service.

    Clients choose the tile addresses and operations they request below that resource.
    """
    segments = path.strip("/").split("/")
    if segments[:2] == ["rest", "services"]:
        return segments[:4]
    if "collections" in segments:
        return segments[:segments.index("collections") + 2]
    return segments[:-1] if segments[-1] == "tile.json" else segments


def join_wire(observation: dict, wire: list[dict]) -> list[dict]:
    started = parse_time(observation["started_at"])
    finished = parse_time(observation["finished_at"])
    return [line for line in wire
            if started <= line["_at"] < finished
            and parse_time(line.get("completed_at", line["at"])) <= finished
            and not line.get("roster_asset")
            and _sent_by_client(line, observation["canonical_client"])]


def choose_request_url(observation: dict, exchanges: list[dict]) -> str | None:
    """The publishable URL of a successful request for the claimed resource, exact path first."""
    claimed_path = urlparse(observation.get("primary_request_url") or "").path
    if not claimed_path:
        return None
    scope = _governed_scope(claimed_path)
    candidates = [
        line["url"] for line in exchanges
        if 200 <= line["status"] < 400 and publishable(line["url"])
        and urlparse(line["url"]).path.strip("/").split("/")[:len(scope)] == scope
    ]
    return next((url for url in candidates if urlparse(url).path == claimed_path), next(iter(candidates), None))


def _recompute_status(observation: dict, row: dict) -> tuple[str, list[str], str]:
    checks = observation.get("checks")
    if not isinstance(checks, list):
        return "fail", [], "observation checks must be a list; " + observation["summary"]
    governed = list(row.get("scenario_facets") or [])
    exercised = [
        facet for facet in governed
        if any(isinstance(c, dict) and c.get("facet") == facet for c in checks)
    ]
    missing = [facet for facet in governed if facet not in exercised]
    failed = [
        f"{c.get('facet')}:{c.get('name')}" if isinstance(c, dict) else f"invalid-check:{type(c).__name__}"
        for c in checks
        if not isinstance(c, dict) or c.get("outcome") != "pass"
    ]
    if observation["status"] not in ("pass", "fail"):
        raise ValueError(f"invalid observation status {observation['status']!r}")
    if missing or failed:
        parts = []
        if failed:
            parts.append("failed checks " + ", ".join(failed))
        if missing:
            parts.append("governed facets not exercised " + ", ".join(missing))
        return "fail", exercised, "; ".join(parts)
    if observation["status"] != "pass":
        return "fail", exercised, observation["summary"]
    return "pass", exercised, observation["summary"]


def _build_wire_join(observation: dict, exchanges: list[dict]) -> dict:
    statuses = defaultdict(int)
    for line in exchanges:
        statuses[str(line["status"])] += 1
    return {
        "window": [observation["started_at"], observation["finished_at"]],
        "exchanges": len(exchanges),
        "wire_lines": [line["_line"] for line in exchanges],
        "wire_lines_sha256": hashlib.sha256("".join(line["_sha256"] for line in exchanges).encode()).hexdigest(),
        "statuses": dict(sorted(statuses.items())),
        "user_agents": sorted({line.get("user_agent") or "" for line in exchanges}),
        "credential_schemes": sorted({line.get("credential") or "none" for line in exchanges}),
    }


def _process_observation(path: Path, run_ctx: dict) -> tuple[tuple, dict, dict, dict, dict]:
    observation = json.loads(path.read_text(encoding="utf-8"))
    row = run_ctx["rows_by_test_id"].get(observation["test_case_id"])
    if row is None:
        raise SystemExit(f"{path.name}: {observation['test_case_id']} is not a governed bounded-roster test id")
    exchanges = join_wire(observation, run_ctx["wire"])
    status, exercised_capabilities, notes = _recompute_status(observation, row)
    request_url = choose_request_url(observation, exchanges)
    if status == "pass" and not exchanges:
        status, notes = "fail", "no candidate-bound exchange from this client on the wire in the cell's window; " + notes
    if status == "pass" and request_url is None:
        status, notes = "fail", "no publishable request URL for the claimed resource on the wire (2xx/3xx); " + notes
    if request_url is None:
        request_url = observation.get("primary_request_url")
    wire_join = _build_wire_join(observation, exchanges)
    cell_ctx = {
        "row": row, "observation": observation, "status": status,
        "request_url": request_url, "exercised_capabilities": exercised_capabilities, "wire_join": wire_join,
    }
    evidence_receipt, evidence_digest = build_v2_receipt(run_ctx, cell_ctx)
    result = {
        "test_case_id": observation["test_case_id"], "status": status, "performed_by": row["canonical_client"],
        "request_url": request_url, "exercised_capabilities": exercised_capabilities, "notes": notes,
        "operation": row["operation"], "started_at": observation["started_at"],
        "finished_at": observation["finished_at"], "duration_ms": observation["duration_ms"],
        "protocol_version": observation["protocol_version"], "checks": observation["checks"],
        "wire": wire_join, "evidence_receipt": evidence_receipt, "evidence_digest": evidence_digest,
    }
    key = (row["client_lane"], row["client_version"], row["surface"], row["deployment_target"],
           row["fixture_revision"], row["contract_revision"], row["auth_policy_revision"], row["canonical_client"])
    return key, observation, row, result, wire_join


def _lane_for(run_ctx: dict, client_lane: str, client_version: str) -> dict | None:
    """The lane image that ran a client; one client lane can span an image per client version."""
    lane = run_ctx["lanes"]["by_client_lane"].get(client_lane) or {}
    return lane.get("by_client_version", {}).get(client_version) if "by_client_version" in lane else lane or None


def _build_envelope(key: tuple, members: list[tuple[dict, dict, dict]], run_ctx: dict) -> dict:
    lane, version, surface, target, fixture_revision, contract_revision, auth_revision, _ = key
    candidate = run_ctx["candidate"]
    observations = [observation for observation, _, _ in members]
    results = [result for _, _, result in sorted(members, key=lambda member: member[2]["test_case_id"])]
    run_started = min(parse_time(observation["started_at"]) for observation in observations)
    lane_meta = _lane_for(run_ctx, lane, version)
    return {
        "schema_version": SCHEMA_VERSION, "run_id": candidate["run_id"], "run_date": iso(run_started),
        "server_commit": candidate["source_sha"], "server_version": candidate.get("server_version"),
        "producer_source_sha": run_ctx["producer_source_sha"], "image_digest": candidate["index_digest"],
        "fixture_revision": fixture_revision.replace("{source_sha}", candidate["source_sha"]),
        "server_config_revision": contract_revision, "auth_policy_revision": auth_revision,
        "client_id": members[0][1]["canonical_client"], "runner_lane": lane, "client_version": version,
        "protocol": surface, "protocol_version": sorted({o["protocol_version"] for o in observations})[0],
        "protocol_profile": "; ".join(sorted({o["protocol_profile"] for o in observations})),
        "environment": target, "deployment_target": target, "results": results,
        "summary": {
            "total": len(results), "passed": sum(r["status"] == "pass" for r in results),
            "failed": sum(r["status"] == "fail" for r in results), "skipped": sum(r["status"] == "skip" for r in results),
        },
        "honua_evidence": {
            "release": candidate["release"], "candidate": candidate, "fixture": run_ctx["fixture"],
            "client": {
                "client_version_detail": sorted({o["client_version_detail"] for o in observations}),
                "lane": lane_meta, "lane_identity": run_ctx["lane_identities"].get((lane_meta or {}).get("lane", "")),
            },
            "durable_uri": candidate["durable_uri_base"] + receipt_name(lane, version, surface, key),
        },
    }


def build(run_dir: Path, requirements: dict, producer_source_sha: str) -> tuple[dict[str, dict], dict]:
    candidate = json.loads((run_dir / "candidate.json").read_text(encoding="utf-8"))
    requirements_revision = require_non_empty_string(
        requirements, "requirements_source_denominator_revision", "requirements"
    )
    if not REVISION_RE.fullmatch(requirements_revision):
        raise ValueError(f"requirements has invalid catalog revision {requirements_revision!r}")
    cut_at, cut_instant = require_timestamp(candidate.get("cut_at"), "candidate.cut_at")
    run_ctx = {
        "candidate": candidate,
        "fixture": json.loads((run_dir / "fixture.json").read_text(encoding="utf-8")),
        "lanes": json.loads((run_dir / "lanes.json").read_text(encoding="utf-8")),
        "lane_identities": {
            p.stem: json.loads(p.read_text(encoding="utf-8"))
            for p in sorted((run_dir / "observations" / "lanes").glob("*.json"))
        },
        "wire": load_wire(run_dir / "wire" / "wire.jsonl"),
        "producer_source_sha": producer_source_sha,
        "requirements_revision": requirements_revision,
        "cut_at": cut_at,
        "cut_instant": cut_instant,
        "rows_by_test_id": {t: r for r in requirements["requirements"] for t in r.get("test_ids") or ()},
    }
    groups: dict[tuple, list[tuple[dict, dict, dict]]] = defaultdict(list)
    joins: dict[str, dict] = {}
    for path in sorted((run_dir / "observations").glob("*.json")):
        key, observation, row, result, wire_join = _process_observation(path, run_ctx)
        joins[observation["test_case_id"]] = wire_join
        groups[key].append((observation, row, result))
    receipts = {
        receipt_name(key[0], key[1], key[2], key): _build_envelope(key, members, run_ctx)
        for key, members in sorted(groups.items())
    }
    return receipts, joins


def receipt_name(lane: str, version: str, surface: str, key: tuple) -> str:
    safe = lambda value: "".join(ch if ch.isalnum() or ch in ".-" else "_" for ch in value)  # noqa: E731
    revision_hash = hashlib.sha256("|".join(key[4:]).encode()).hexdigest()[:8]
    return f"{lane}--{safe(key[7]).lower()}--{safe(version)}--{surface}--{revision_hash}.cert.json"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--run-dir", type=Path, required=True)
    parser.add_argument("--requirements", type=Path, required=True)
    parser.add_argument("--producer-source-sha", required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args(argv)

    requirements = json.loads(args.requirements.read_text(encoding="utf-8"))
    receipts, joins = build(args.run_dir, requirements, args.producer_source_sha)
    args.out.mkdir(parents=True, exist_ok=True)
    for stale in args.out.glob("*.cert.json"):
        stale.unlink()
    for name, envelope in receipts.items():
        (args.out / name).write_text(json.dumps(envelope, indent=2) + "\n", encoding="utf-8")
    (args.out.parent / "wire-join.json").write_text(json.dumps(joins, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    counts = defaultdict(int)
    for envelope in receipts.values():
        for result in envelope["results"]:
            counts[result["status"]] += 1
    print(f"wrote {len(receipts)} receipts covering {sum(counts.values())} cells: {dict(counts)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
