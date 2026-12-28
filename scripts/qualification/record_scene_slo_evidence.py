#!/usr/bin/env python3
"""Record and verify Honua 3D scene release SLO evidence against eng/telemetry/scene-slo-scenarios.v1.json.

Fail-closed by design: every required scenario and measurement must be present
and within budget, and provenance must pin immutable revisions and UTC bounds.
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
from scene_slo_contract import (
    BUDGET_RULES,
    CONTRACT_SCHEMA,
    DEFAULT_CONTRACT,
    DEFAULT_METRIC_CONTRACT,
    EVIDENCE_SCHEMA,
    OBSERVATIONS_SCHEMA,
    REQUIRED_SCENARIO_IDS,
    build_template,
    is_finite_number,
    sha256_hex,
    validate_contract,
    validate_provenance,
)

__all__ = [
    "BUDGET_RULES",
    "CONTRACT_SCHEMA",
    "EVIDENCE_SCHEMA",
    "OBSERVATIONS_SCHEMA",
    "REQUIRED_SCENARIO_IDS",
    "build_template",
    "check_evidence",
    "evaluate_scenario",
    "main",
    "record_evidence",
    "validate_contract",
    "validate_provenance",
]


def _check_result(observed: Any, operator: str, limit: float) -> dict[str, Any]:
    return {"observed": observed, "operator": operator, "limit": limit}


def _evaluate_metric_check(
    sid: str,
    rule: tuple[str, str, str],
    values: tuple[float, Any],
) -> tuple[dict[str, Any], str | None]:
    metric_key, budget_key, operator = rule
    limit, raw = values
    if not is_finite_number(raw) or raw < 0:
        detail = _check_result(None, operator, limit) | {"passed": False, "reason": "missing_or_invalid_measurement"}
        return detail, f"Scenario '{sid}' measurement '{metric_key}' is missing or invalid ({raw!r})."
    if metric_key in ("cacheHitRatio", "errorRate") and raw > 1.0:
        detail = _check_result(raw, operator, limit) | {"passed": False, "reason": "ratio_out_of_range"}
        return detail, f"Scenario '{sid}' ratio '{metric_key}' ({raw}) must be within [0, 1]."

    passed = raw <= limit if operator == "<=" else raw >= limit
    margin = (limit - raw) if operator == "<=" else (raw - limit)
    detail = _check_result(raw, operator, limit) | {"margin": round(margin, 6), "passed": passed}
    err = None if passed else f"Scenario '{sid}' breached {budget_key}: observed {metric_key}={raw}, budget {operator} {limit}."
    return detail, err


def _missing_scenario_result(scenario_def: dict[str, Any]) -> dict[str, Any]:
    sid = scenario_def["id"]
    return {
        "id": sid,
        "status": "missing",
        "passed": False,
        "corpusId": scenario_def["corpus"]["id"],
        "errors": [f"Required scenario '{sid}' was not recorded."],
        "checks": {},
    }


def evaluate_scenario(
    scenario_def: dict[str, Any],
    profile: str,
    observed_entry: dict[str, Any] | None,
) -> dict[str, Any]:
    if observed_entry is None:
        return _missing_scenario_result(scenario_def)

    sid = scenario_def["id"]
    expected_corpus = scenario_def["corpus"]["id"]
    observed_corpus = observed_entry.get("corpusId")
    errors = (
        []
        if observed_corpus == expected_corpus
        else [f"Scenario '{sid}' corpusId {observed_corpus!r} does not match contract {expected_corpus!r}."]
    )
    measurements = observed_entry.get("measurements")
    if not isinstance(measurements, dict):
        errors.append(f"Scenario '{sid}' is missing a 'measurements' object.")
        return {"id": sid, "status": "failed", "passed": False, "corpusId": observed_corpus, "errors": errors, "checks": {}}

    checks: dict[str, Any] = {}
    budgets = scenario_def["budgets"][profile]
    for rule in BUDGET_RULES:
        check, err = _evaluate_metric_check(sid, rule, (budgets[rule[1]], measurements.get(rule[0])))
        checks[rule[0]] = check
        if err is not None:
            errors.append(err)

    passed_all = not errors and all(check["passed"] for check in checks.values())
    return {
        "id": sid,
        "status": "passed" if passed_all else "failed",
        "passed": passed_all,
        "corpusId": observed_corpus,
        "throughputUnit": scenario_def["throughputUnit"],
        "errors": errors,
        "checks": checks,
    }


def _collect_observed_scenarios(
    raw_scenarios: Any,
    known_ids: set[str],
) -> tuple[dict[str, dict[str, Any]], list[str]]:
    if not isinstance(raw_scenarios, list):
        return {}, ["Observations must declare a 'scenarios' list."]
    errors: list[str] = []
    observed_by_id: dict[str, dict[str, Any]] = {}
    for entry in raw_scenarios:
        if not isinstance(entry, dict) or not isinstance(entry.get("id"), str):
            errors.append("Each scenario entry in observations must be an object with a string 'id'.")
            continue
        sid = entry["id"]
        if sid in observed_by_id:
            errors.append(f"Duplicate scenario '{sid}' in observations.")
            continue
        observed_by_id[sid] = entry
    unknown_ids = sorted(set(observed_by_id) - known_ids)
    if unknown_ids:
        errors.append(f"Observations include unknown scenario ID(s): {unknown_ids}.")
    return observed_by_id, errors


def _build_receipt(
    contract: dict[str, Any],
    digests: tuple[str, str],
    evaluation: tuple[Any, list[dict[str, Any]], list[str]],
) -> dict[str, Any]:
    provenance, evaluated, errors = evaluation
    passed_count = sum(1 for item in evaluated if item["passed"])
    total_required = len(contract["scenarios"])
    overall_passed = not errors and passed_count == total_required
    return {
        "schema": EVIDENCE_SCHEMA,
        "version": 1,
        "status": "passed" if overall_passed else "failed",
        "contractSchema": contract["schema"],
        "contractSha256": digests[0],
        "observationsSha256": digests[1],
        "receiptRepository": contract["evidencePolicy"]["receiptRepository"],
        "trackingIssue": contract["evidencePolicy"]["trackingIssue"],
        "provenance": provenance if isinstance(provenance, dict) else {},
        "summary": {
            "requiredScenarios": total_required,
            "passedScenarios": passed_count,
            "failedScenarios": total_required - passed_count,
        },
        "scenarios": evaluated,
        "errors": errors,
    }


def record_evidence(
    contract_doc: tuple[dict[str, Any], bytes],
    observations_doc: tuple[dict[str, Any], bytes],
) -> tuple[dict[str, Any], list[str]]:
    contract, contract_bytes = contract_doc
    observations, observations_bytes = observations_doc
    contract_errors = validate_contract(contract)
    if contract_errors:
        raise ValueError("Invalid contract: " + "; ".join(contract_errors))

    errors: list[str] = []
    if observations.get("schema") != OBSERVATIONS_SCHEMA:
        errors.append(f"Unexpected observations schema {observations.get('schema')!r}; expected {OBSERVATIONS_SCHEMA!r}.")
    provenance = observations.get("provenance")
    errors.extend(validate_provenance(provenance, contract))

    known_ids = {s["id"] for s in contract["scenarios"]}
    observed_by_id, obs_errors = _collect_observed_scenarios(observations.get("scenarios"), known_ids)
    errors.extend(obs_errors)

    profile = provenance.get("profile") if isinstance(provenance, dict) else None
    evaluated: list[dict[str, Any]] = []
    if profile in contract["evidencePolicy"]["requiredProfiles"]:
        for scenario_def in contract["scenarios"]:
            result = evaluate_scenario(scenario_def, profile, observed_by_id.get(scenario_def["id"]))
            evaluated.append(result)
            errors.extend(result["errors"])

    digests = (sha256_hex(contract_bytes), sha256_hex(observations_bytes))
    return _build_receipt(contract, digests, (provenance, evaluated, errors)), errors


def _recheck_scenario_entry(
    scenario_def: dict[str, Any],
    profile: str,
    entry: dict[str, Any] | None,
) -> list[str]:
    sid = scenario_def["id"]
    if entry is None:
        return [f"Evidence is missing required scenario '{sid}'."]
    checks = entry.get("checks")
    if not isinstance(checks, dict):
        return [f"Evidence scenario '{sid}' is missing 'checks'."]
    reconstructed = {
        "id": sid,
        "corpusId": entry.get("corpusId"),
        "measurements": {rule[0]: (checks.get(rule[0]) or {}).get("observed") for rule in BUDGET_RULES},
    }
    errors = list(evaluate_scenario(scenario_def, profile, reconstructed)["errors"])
    if entry.get("passed") is not True or entry.get("status") != "passed":
        errors.append(f"Evidence scenario '{sid}' did not pass (status={entry.get('status')!r}).")
    return errors


def check_evidence(
    contract: dict[str, Any],
    contract_bytes: bytes,
    evidence: dict[str, Any],
) -> list[str]:
    errors = validate_contract(contract)
    if errors:
        return errors
    if evidence.get("schema") != EVIDENCE_SCHEMA:
        errors.append(f"Unexpected evidence schema {evidence.get('schema')!r}; expected {EVIDENCE_SCHEMA!r}.")
    expected_hash = sha256_hex(contract_bytes)
    if evidence.get("contractSha256") != expected_hash:
        errors.append(f"Evidence contractSha256 {evidence.get('contractSha256')!r} does not match contract {expected_hash!r}.")

    provenance = evidence.get("provenance")
    errors.extend(validate_provenance(provenance, contract))
    profile = provenance.get("profile") if isinstance(provenance, dict) else None
    if profile not in contract["evidencePolicy"]["requiredProfiles"]:
        return errors

    scenarios = evidence.get("scenarios")
    if not isinstance(scenarios, list):
        return errors + ["Evidence is missing 'scenarios' list."]
    by_id = {item["id"]: item for item in scenarios if isinstance(item, dict) and isinstance(item.get("id"), str)}
    if len(by_id) != len(scenarios):
        errors.append("Evidence contains malformed or duplicate scenario entries.")
    for scenario_def in contract["scenarios"]:
        errors.extend(_recheck_scenario_entry(scenario_def, profile, by_id.get(scenario_def["id"])))
    if evidence.get("status") != "passed":
        errors.append(f"Evidence overall status is {evidence.get('status')!r}; expected 'passed'.")
    return errors


def _load_json_bytes(path: Path) -> tuple[dict[str, Any], bytes]:
    raw = path.read_bytes()
    return json.loads(raw.decode("utf-8")), raw


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    p_validate = subparsers.add_parser("validate-contract", help="Validate the scene SLO scenario contract.")
    p_validate.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT)
    p_validate.add_argument("--metric-contract", type=Path, default=DEFAULT_METRIC_CONTRACT)
    p_validate.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[2])

    p_template = subparsers.add_parser("init-template", help="Emit an observations JSON template for a profile.")
    p_template.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT)
    p_template.add_argument("--profile", choices=("local", "s3"), required=True)
    p_template.add_argument("--topology", choices=("single_node", "multi_replica"), default="single_node")
    p_template.add_argument("--out", type=Path, default=None)

    p_record = subparsers.add_parser("record", help="Evaluate observations and write a scene SLO evidence receipt.")
    p_record.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT)
    p_record.add_argument("--observations", type=Path, required=True)
    p_record.add_argument("--out", type=Path, required=True)

    p_check = subparsers.add_parser("check", help="Verify an existing scene SLO evidence receipt against the contract.")
    p_check.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT)
    p_check.add_argument("--evidence", type=Path, required=True)
    return parser


def _run_validate(args: argparse.Namespace) -> int:
    contract, _ = _load_json_bytes(args.contract)
    metric_contract = json.loads(args.metric_contract.read_text(encoding="utf-8")) if args.metric_contract.is_file() else None
    errors = validate_contract(contract, args.repo_root.resolve(), metric_contract)
    if errors:
        for err in errors:
            print(f"ERROR: {err}", file=sys.stderr)
        return 1
    print(f"Scene SLO contract valid: {len(contract['scenarios'])} scenarios across {contract['evidencePolicy']['requiredProfiles']}.")
    return 0


def _run_template(args: argparse.Namespace) -> int:
    contract, _ = _load_json_bytes(args.contract)
    rendered = json.dumps(build_template(contract, args.profile, args.topology), indent=2, allow_nan=False) + "\n"
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(rendered, encoding="utf-8")
    else:
        sys.stdout.write(rendered)
    return 0


def _run_record(args: argparse.Namespace) -> int:
    receipt, errors = record_evidence(_load_json_bytes(args.contract), _load_json_bytes(args.observations))
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(receipt, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    if errors:
        for err in errors:
            print(f"FAIL: {err}", file=sys.stderr)
        return 1
    print(f"PASS: recorded {receipt['summary']['passedScenarios']}/{receipt['summary']['requiredScenarios']} scenarios to {args.out}.")
    return 0


def _run_check(args: argparse.Namespace) -> int:
    contract, contract_bytes = _load_json_bytes(args.contract)
    evidence, _ = _load_json_bytes(args.evidence)
    errors = check_evidence(contract, contract_bytes, evidence)
    if errors:
        for err in errors:
            print(f"FAIL: {err}", file=sys.stderr)
        return 1
    print(f"PASS: verified {len(contract['scenarios'])} scene SLO scenarios in {args.evidence}.")
    return 0


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    handlers = {
        "validate-contract": _run_validate,
        "init-template": _run_template,
        "record": _run_record,
        "check": _run_check,
    }
    return handlers[args.command](args)


if __name__ == "__main__":
    raise SystemExit(main())
