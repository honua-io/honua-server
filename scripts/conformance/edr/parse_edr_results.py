#!/usr/bin/env python3
"""Normalize OGC API EDR 1.0 ETS TestNG output as digest-bound diagnostics."""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from dataclasses import asdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from edr_ets_catalog import (  # noqa: E402
    AUTH_POLICY_REVISION, CAPABILITY_KEY, CLASS_MAPPINGS, CONFORMANCE_CLASS,
    CUBE_CLASS, DEFAULT_MAX_AGE_SECONDS, ETS_COMMIT, ETS_SOURCE, ETS_VERSION,
    EXECUTED_QUERY_METHODS, FIXTURE_REVISION, MANDATORY_ETS_CLASSES, MANDATORY_VERDICT_CLASSES,
    MANDATORY_VERDICT_METHODS, METHOD_SCENARIO_FACETS, POSITION_CLASS,
    REQUIRED_CONFIGURATION_METHODS, SUITE_NAME, SUITE_PRECONDITIONS_CLASS,
    SURFACE,
)
from edr_validators import (  # noqa: E402
    Counts, RunMetadata, candidate_image_digest, load_provenance, sha256_file,
    validate_config, validate_ets_provenance, validate_timestamps,
)


def _find_result(path: Path) -> Path:
    if path.is_file():
        return path
    matches = sorted(path.rglob("testng-results.xml")) if path.is_dir() else []
    if len(matches) != 1:
        raise ValueError(f"Expected exactly one testng-results.xml below {path}, found {len(matches)}")
    return matches[0]


def _normalize_status(status: str) -> str:
    upper = status.upper()
    if upper in {"PASS", "PASSED", "SUCCESS"}:
        return "pass"
    if upper in {"FAIL", "FAILED", "FAILURE"}:
        return "fail"
    return "skip" if upper in {"SKIP", "SKIPPED", "IGNORED"} else "canttell"


def _reason(method: ET.Element) -> str | None:
    for pattern in ("./exception/message", ".//reporter-output/line"):
        node = method.find(pattern)
        if node is not None and (text := " ".join("".join(node.itertext()).split())):
            return text[:2000]
    return None


def _classify_method(class_name: str, method_name: str) -> tuple[str, tuple[str, ...], str | None]:
    op = CLASS_MAPPINGS.get(class_name)
    if op is None:
        return "unmapped", ("positive",), f"unmapped ETS class {class_name or '<missing>'}"
    facets = METHOD_SCENARIO_FACETS.get((class_name, method_name), ())
    if not facets:
        return op, ("positive",), f"unmapped ETS method facets {class_name or '<missing>'}#{method_name or '<missing>'}"
    return op, facets, None


def _build_observation(method: ET.Element, info: dict, bindings: dict) -> dict:
    return {
        "capabilityKey": CAPABILITY_KEY, "surface": SURFACE,
        "operation": info["operation"],
        "canonicalClient": f"OGC TEAM Engine / {SUITE_NAME}",
        "clientVersion": ETS_VERSION, "deploymentTarget": "local-docker-diagnostic",
        "result": info["result"], "testId": info["test_id"],
        "testName": info["test_name"], "className": info["class_name"],
        "methodName": info["method_name"],
        "methodSignature": method.get("signature", "") or None,
        "scenarioFacets": list(info["facets"]), "reason": _reason(method),
        **bindings,
    }


def _record_method(method: ET.Element, ctx: dict, state: dict) -> None:
    class_name, test_name = ctx["class_name"], ctx["test_name"]
    method_name = method.get("name", "")
    result = _normalize_status(method.get("status", "UNKNOWN"))
    if method.get("is-config", "false").lower() == "true":
        state["seen_configs"].add((class_name, method_name))
        if result != "pass":
            state["errors"].append(f"configuration method {class_name}#{method_name} was {result}")
        return
    state["seen_methods"].add((class_name, method_name))
    op, facets, err = _classify_method(class_name, method_name)
    if err:
        state["errors"].append(err)
    sig = method.get("signature", "")
    key = (class_name, method_name, sig)
    state["invocations"][key] += 1
    idx = state["invocations"][key]
    base_id = f"{class_name}#{method_name}"
    info = {
        "operation": op, "result": result, "test_name": test_name,
        "class_name": class_name, "method_name": method_name,
        "facets": facets, "test_id": base_id if idx == 1 else f"{base_id}[{idx}]",
    }
    state["observations"].append(_build_observation(method, info, ctx["bindings"]))
    state["totals"].add(result)
    state["class_totals"][class_name].add(result)


def _collect_observations(root: ET.Element, bindings: dict) -> dict:
    state = {
        "observations": [], "totals": Counts(),
        "class_totals": defaultdict(Counts), "errors": [],
        "seen_classes": set(), "seen_methods": set(),
        "seen_configs": set(), "invocations": Counter(),
    }
    for test in root.findall(".//test"):
        test_name = test.get("name", "")
        for class_node in test.findall("./class"):
            class_name = class_node.get("name", "")
            state["seen_classes"].add(class_name)
            ctx = {"test_name": test_name, "class_name": class_name, "bindings": bindings}
            for method in class_node.findall("./test-method"):
                _record_method(method, ctx, state)
    return state


def _check_accounting(root: ET.Element, collected: dict, ets_exit_code: int) -> tuple[dict[str, int], list[str]]:
    errors: list[str] = []
    raw_values: dict[str, int] = {}
    for attr in ("total", "passed", "failed", "skipped", "ignored"):
        try:
            value = int(root.get(attr, "0"))
        except ValueError:
            errors.append(f"TestNG root {attr} count is not an integer")
            value = -1
        if value < 0:
            errors.append(f"TestNG root {attr} count is negative")
        raw_values[attr] = value
    totals: Counts = collected["totals"]
    raw_skipped = raw_values["skipped"] + raw_values["ignored"]
    accounted = raw_values["passed"] + raw_values["failed"] + raw_skipped
    if (
        raw_values["total"] != totals.total
        or accounted != totals.total
        or raw_values["passed"] != totals.passed
        or raw_values["failed"] != totals.failed
        or raw_skipped != totals.skipped
    ):
        errors.append(f"TestNG root totals do not match classified methods: root={raw_values}, observed={asdict(totals)}")
    if ets_exit_code != 0:
        errors.append(f"ETS process exited with nonzero code {ets_exit_code}")
    if totals.total == 0:
        errors.append("ETS emitted zero test verdicts")
    if totals.passed + totals.failed == 0:
        errors.append("ETS emitted an all-skip/CantTell run")
    errors.extend(_check_completeness(collected))
    return raw_values, errors


def _check_completeness(collected: dict) -> list[str]:
    errors: list[str] = []
    if missing := sorted(MANDATORY_ETS_CLASSES - collected["seen_classes"]):
        errors.append("ETS omitted mandatory classes: " + ", ".join(missing))
    if missing_m := sorted(MANDATORY_VERDICT_METHODS - collected["seen_methods"]):
        errors.append("ETS omitted pinned mandatory verdict methods: " + ", ".join(f"{c}#{m}" for c, m in missing_m))
    if missing_c := sorted(REQUIRED_CONFIGURATION_METHODS - collected["seen_configs"]):
        errors.append("ETS omitted pinned configuration methods: " + ", ".join(f"{c}#{m}" for c, m in missing_c))
    if missing_v := sorted(MANDATORY_VERDICT_CLASSES - collected["class_totals"].keys()):
        errors.append("ETS omitted mandatory verdict classes: " + ", ".join(missing_v))
    executed = {(o["className"], o["methodName"]) for o in collected["observations"] if o["result"] in {"pass", "fail"}}
    if unexecuted := sorted(EXECUTED_QUERY_METHODS - executed):
        errors.append("ETS did not execute required query methods: " + ", ".join(f"{c}#{m}" for c, m in unexecuted))
    return errors


def _build_payload(ctx: dict) -> dict:
    totals: Counts = ctx["collected"]["totals"]
    errors: list[str] = ctx["errors"]
    complete = not errors
    green = complete and totals.failed == totals.skipped == totals.canttell == 0
    bindings, meta = ctx["bindings"], ctx["meta"]
    payload = {
        "schema": "honua.cite-diagnostic/v1", "capabilityKey": CAPABILITY_KEY,
        "suite": {"name": SUITE_NAME, "version": ETS_VERSION, "source": ETS_SOURCE, "sourceCommit": ETS_COMMIT, "provenanceDigest": bindings["etsProvenanceDigest"]},
        "status": "incomplete" if not complete else ("diagnostic-green" if green else "diagnostic-red"),
        "candidate": {"sourceSha": bindings["sourceSha"], "producerSourceSha": bindings["producerSourceSha"], "imageDigest": bindings["imageDigest"], "authPolicyRevision": AUTH_POLICY_REVISION},
        "fixture": {"revision": FIXTURE_REVISION, "configDigest": bindings["configRevision"], "configFile": ctx["config_name"]},
        "execution": {"startedAt": meta.started_at, "completedAt": meta.completed_at, "maxAgeSeconds": meta.max_age_seconds, "etsExitCode": meta.ets_exit_code, "runUrl": meta.run_url or None, "resultFile": str(ctx["result_file"]), "resultDigest": bindings["evidenceDigest"]},
        "totals": asdict(totals), "rawTotals": ctx["raw_values"],
        "classTotals": {n: asdict(c) for n, c in sorted(ctx["collected"]["class_totals"].items())},
        "infrastructureErrors": errors, "observations": ctx["collected"]["observations"],
    }
    canonical = json.dumps(payload, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    payload["payloadDigest"] = f"sha256:{hashlib.sha256(canonical).hexdigest()}"
    return payload


def parse_results(paths: dict[str, Path], meta: RunMetadata) -> tuple[dict, int]:
    result_file = _find_result(paths["result"])
    try:
        root = ET.parse(result_file).getroot()
    except (OSError, ET.ParseError) as exc:
        raise ValueError(f"Could not parse TestNG results: {exc}") from exc
    if root.tag != "testng-results":
        raise ValueError(f"Unexpected TestNG root element {root.tag!r}")
    provenance, errors = load_provenance(paths["provenance"])
    config_digest, config_errors = validate_config(paths["config"])
    ets_digest, ets_errors = validate_ets_provenance(meta.ets_provenance_path)
    errors.extend(config_errors + ets_errors + validate_timestamps(meta))
    bindings = {
        "sourceSha": provenance.get("testedHonuaGitSha"),
        "producerSourceSha": provenance.get("checkedOutHonuaGitSha"),
        "imageDigest": candidate_image_digest(provenance),
        "fixtureRevision": FIXTURE_REVISION, "configRevision": config_digest,
        "authPolicyRevision": AUTH_POLICY_REVISION, "etsSourceSha": ETS_COMMIT,
        "etsProvenanceDigest": ets_digest, "evidenceDigest": sha256_file(result_file),
        "evidenceUri": meta.run_url or None,
        "startedAt": meta.started_at, "completedAt": meta.completed_at,
    }
    collected = _collect_observations(root, bindings)
    raw_values, accounting_errors = _check_accounting(root, collected, meta.ets_exit_code)
    errors.extend(collected["errors"] + accounting_errors)
    payload = _build_payload({"collected": collected, "errors": errors, "bindings": bindings, "meta": meta, "config_name": paths["config"].name, "result_file": result_file, "raw_values": raw_values})
    return payload, 0 if not errors else 2


def write_outputs(payload: dict, summary_path: Path, json_path: Path) -> None:
    totals = payload["totals"]
    rate = (100 * totals["passed"] // totals["total"]) if totals["total"] else 0
    rows = [f"| `{n}` | {c['total']} | {c['passed']} | {c['failed']} | {c['skipped']} | {c['canttell']} |" for n, c in payload["classTotals"].items()]
    errors = payload["infrastructureErrors"]
    json_path.parent.mkdir(parents=True, exist_ok=True)
    summary_path.parent.mkdir(parents=True, exist_ok=True)
    json_path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    lines = [
        "# OGC API EDR 1.0 CITE Diagnostic Results", "", "## Summary", "",
        f"- **Status**: {payload['status']}", f"- **Capability Key**: `{payload['capabilityKey']}`",
        f"- **Total Tests**: {totals['total']}", f"- **Executed Tests**: {totals['passed'] + totals['failed']}",
        f"- **Passed**: {totals['passed']}", f"- **Failed**: {totals['failed']}",
        f"- **Skipped**: {totals['skipped']}", f"- **CantTell**: {totals['canttell']}",
        f"- **Success Rate**: {rate}%", "", "## Exact class mapping", "",
        "| ETS class | Total | Passed | Failed | Skipped | CantTell |", "|---|---:|---:|---:|---:|---:|",
        *(rows or ["| _none_ | 0 | 0 | 0 | 0 | 0 |"]), "", "## Provenance", "",
        f"- ETS source commit: `{payload['suite']['sourceCommit']}`",
        f"- ETS provenance digest: `{payload['suite']['provenanceDigest']}`",
        f"- Server source SHA: `{payload['candidate']['sourceSha']}`",
        f"- Producer source SHA: `{payload['candidate']['producerSourceSha']}`",
        f"- Server image digest: `{payload['candidate']['imageDigest']}`",
        f"- Auth policy revision: `{payload['candidate']['authPolicyRevision']}`",
        f"- Fixture revision: `{payload['fixture']['revision']}`",
        f"- Config digest: `{payload['fixture']['configDigest']}`",
        f"- Raw result digest: `{payload['execution']['resultDigest']}`",
        f"- Payload digest: `{payload['payloadDigest']}`", "",
        "## Infrastructure/accounting errors", "", *([f"- {e}" for e in errors] or ["- None"]), "",
    ]
    summary_path.write_text("\n".join(lines), encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    for flag in ("--input", "--provenance", "--config", "--ets-provenance", "--summary", "--json"):
        ap.add_argument(flag, required=True, type=Path)
    ap.add_argument("--ets-exit-code", required=True, type=int)
    ap.add_argument("--started-at", required=True)
    ap.add_argument("--completed-at", required=True)
    ap.add_argument("--run-url", default="")
    ap.add_argument("--max-age-seconds", type=int, default=DEFAULT_MAX_AGE_SECONDS)
    args = ap.parse_args(argv)
    paths = {"result": args.input, "provenance": args.provenance, "config": args.config}
    meta = RunMetadata(args.ets_provenance, args.ets_exit_code, args.started_at, args.completed_at, args.run_url, args.max_age_seconds)
    try:
        payload, exit_code = parse_results(paths, meta)
        write_outputs(payload, args.summary, args.json)
        return exit_code
    except ValueError as exc:
        print(f"OGC API EDR CITE parsing failed: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
