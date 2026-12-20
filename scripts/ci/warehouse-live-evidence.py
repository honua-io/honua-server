#!/usr/bin/env python3
"""Emit and validate attested warehouse live evidence artifacts.

The emitter reads a vstest TRX produced by `.github/workflows/warehouse-nightly.yml`,
separates real-warehouse live cases from stand-in wire-compatibility cases, enforces
the positive live sentinel and `missing-credential:` skip invariant, and writes a
`honua.warehouse-live-evidence/v1` JSON artifact.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
from warehouse_live_spec import (  # noqa: E402
    ALLOWED_CLASSIFICATIONS,
    ALLOWED_OUTCOMES,
    ALLOWED_STATUSES,
    CONTRACT,
    MISSING_CREDENTIAL_MARKER,
    PROVIDERS,
    REQUIRED_COUNT_FIELDS,
    REQUIRED_TOP_LEVEL_FIELDS,
    SHA40_RE,
    EvidenceError,
    ProviderSpec,
    TrxCase,
    classify_case,
    clean_optional_metadata,
    format_utc,
    matches_sentinel,
    missing_credentials,
    parse_timestamp,
    parse_trx,
)
from warehouse_live_validate import validate_artifact  # noqa: E402


def _classify_trx_cases(trx_cases: list[TrxCase], spec: ProviderSpec) -> tuple[list[dict[str, str]], list[TrxCase], list[TrxCase]]:
    classified: list[dict[str, str]] = []
    live_cases: list[TrxCase] = []
    stand_in_cases: list[TrxCase] = []
    for case in trx_cases:
        classification = classify_case(case.name, spec)
        classified.append({"name": case.name, "outcome": case.outcome, "classification": classification})
        (live_cases if classification == "live" else stand_in_cases).append(case)
    return classified, live_cases, stand_in_cases


def _resolve_sentinel_status(spec: ProviderSpec, live_cases: list[TrxCase], context: dict[str, Any]) -> tuple[str, str]:
    sentinel_matches = [case for case in live_cases if matches_sentinel(case.name, spec.live_sentinel)]
    if not sentinel_matches:
        raise EvidenceError(f"Live sentinel {spec.live_sentinel} was not discovered in {context['trx_path']}.")
    if len(sentinel_matches) > 1:
        names = [c.name for c in sentinel_matches]
        raise EvidenceError(f"Live sentinel {spec.live_sentinel} matched multiple results in {context['trx_path']}: {names}")
    sentinel = sentinel_matches[0]
    missing = context["missing"]
    if missing:
        if sentinel.outcome != "NotExecuted":
            raise EvidenceError(
                f"Live sentinel {spec.live_sentinel} ran or passed ({sentinel.outcome}) "
                f"despite missing credentials: {', '.join(missing)}"
            )
        has_marker = (
            MISSING_CREDENTIAL_MARKER in sentinel.output_text
            or (not sentinel.output_text and MISSING_CREDENTIAL_MARKER in context["raw_trx"])
        )
        if not has_marker:
            raise EvidenceError(
                f"Credential-absent skip for {spec.live_sentinel} did not emit the {MISSING_CREDENTIAL_MARKER!r} marker."
            )
        return "not-configured", "none"
    if sentinel.outcome != "Passed":
        raise EvidenceError(
            f"Configured live sentinel {spec.live_sentinel} did not pass against "
            f"{spec.expected_engine} (outcome={sentinel.outcome})."
        )
    return "real-warehouse", clean_optional_metadata(context["actual_engine"]) or spec.expected_engine


def _summarize_counts(live_cases: list[TrxCase], stand_in_cases: list[TrxCase], missing: list[str]) -> tuple[int, dict[str, int]]:
    if missing and any(c.outcome in ("Passed", "Failed") for c in live_cases):
        raise EvidenceError(f"One or more live cases executed despite missing credentials: {', '.join(missing)}")
    executed = 0 if missing else sum(1 for c in live_cases if c.outcome in ("Passed", "Failed"))
    counts = {
        "passed": sum(1 for c in live_cases if c.outcome == "Passed"),
        "failed": sum(1 for c in live_cases if c.outcome == "Failed"),
        "skipped": sum(1 for c in live_cases if c.outcome == "NotExecuted"),
        "total": len(live_cases),
        "standInPassed": sum(1 for c in stand_in_cases if c.outcome == "Passed"),
        "standInFailed": sum(1 for c in stand_in_cases if c.outcome == "Failed"),
        "standInSkipped": sum(1 for c in stand_in_cases if c.outcome == "NotExecuted"),
    }
    return executed, counts


def build_artifact(spec: ProviderSpec, trx_path: Path, options: dict[str, Any]) -> dict[str, Any]:
    """Build an attested warehouse live evidence artifact from a TRX and options dict."""
    commit_normalized = str(options["commit"]).strip().lower()
    if not SHA40_RE.match(commit_normalized):
        raise EvidenceError(f"commit must be a 40-character hex SHA, got {options['commit']!r}")
    ttl_days = int(options.get("ttl_days", 7))
    if ttl_days < 1:
        raise EvidenceError(f"ttl-days must be >= 1, got {ttl_days}")
    trx_cases, raw_trx = parse_trx(trx_path)
    missing = missing_credentials(spec, options.get("env", {}))
    classified, live_cases, stand_in_cases = _classify_trx_cases(trx_cases, spec)
    status, resolved_engine = _resolve_sentinel_status(spec, live_cases, {
        "trx_path": trx_path, "raw_trx": raw_trx, "missing": missing, "actual_engine": options.get("actual_engine"),
    })
    executed, counts = _summarize_counts(live_cases, stand_in_cases, missing)
    observed = (options.get("observed_at") or datetime.now(timezone.utc)).astimezone(timezone.utc)
    return {
        "contract": CONTRACT,
        "provider": spec.provider,
        "project": spec.project,
        "evidenceStatus": status,
        "expectedEngine": spec.expected_engine,
        "actualEngine": resolved_engine,
        "engineVersion": clean_optional_metadata(options.get("engine_version")),
        "regionOrSku": clean_optional_metadata(options.get("region_or_sku")),
        "fixtureRevision": clean_optional_metadata(options.get("fixture_revision")),
        "authMode": clean_optional_metadata(options.get("auth_mode")),
        "standInEvidence": spec.stand_in_evidence,
        "standInUsed": False,
        "liveSentinel": spec.live_sentinel,
        "missingCredentials": missing,
        "commit": commit_normalized,
        "runUrl": clean_optional_metadata(options.get("run_url")),
        "observedAt": format_utc(observed),
        "expiresAt": format_utc(observed + timedelta(days=ttl_days)),
        "executedLiveCases": executed,
        "counts": counts,
        "cases": classified,
    }


def render_step_summary(artifact: dict[str, Any]) -> str:
    counts = artifact["counts"]
    lines = [
        f"### {artifact['project']}",
        f"- Passed (live): {counts['passed']}",
        f"- Failed (live): {counts['failed']}",
        f"- Skipped (live): {counts['skipped']}",
    ]
    if counts["standInPassed"] or counts["standInFailed"] or counts["standInSkipped"]:
        lines.append(
            f"- Stand-in (non-live): {counts['standInPassed']} passed, "
            f"{counts['standInFailed']} failed, {counts['standInSkipped']} skipped"
        )
    if counts["skipped"] > 0 and artifact["missingCredentials"]:
        lines.append("- Note: one or more live cases skipped — live credentials for this provider are not configured as repository secrets.")
    lines.extend([
        "#### Evidence classification",
        f"- Live status: {artifact['evidenceStatus']}",
        f"- Executed live cases: {artifact['executedLiveCases']}",
        f"- Actual live engine: {artifact['actualEngine']}",
        f"- Engine version: {artifact['engineVersion'] or 'unset'}",
        f"- Region/SKU: {artifact['regionOrSku'] or 'unset'}",
        f"- Fixture revision: {artifact['fixtureRevision'] or 'unset'}",
        f"- Auth mode: {artifact['authMode'] or 'unset'}",
        f"- Stand-in evidence: {artifact['standInEvidence']}",
        f"- Live sentinel: {artifact['liveSentinel']}",
        f"- Observed at: {artifact['observedAt']}",
        f"- Expires at: {artifact['expiresAt']}",
    ])
    return "\n".join(lines) + "\n"


def _write_emit_outputs(artifact: dict[str, Any], args: argparse.Namespace) -> None:
    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(json.dumps(artifact, indent=2) + "\n", encoding="utf-8")
    if args.summary_out:
        with Path(args.summary_out).open("a", encoding="utf-8") as handle:
            handle.write(render_step_summary(artifact))
    if args.github_output:
        with Path(args.github_output).open("a", encoding="utf-8") as handle:
            handle.write(f"evidence_status={artifact['evidenceStatus']}\n")
            handle.write(f"executed_live_cases={artifact['executedLiveCases']}\n")
            handle.write(f"artifact_path={output_path}\n")


def _cmd_emit(args: argparse.Namespace) -> int:
    spec = PROVIDERS[args.provider]
    observed_at: datetime | None = None
    if args.observed_at:
        try:
            observed_at = parse_timestamp(args.observed_at, "--observed-at")
        except ValueError as exc:
            print(f"error: {exc}", file=sys.stderr)
            return 2
    options = {
        "commit": args.commit, "env": os.environ, "run_url": args.run_url,
        "actual_engine": args.actual_engine, "engine_version": args.engine_version,
        "region_or_sku": args.region_or_sku, "fixture_revision": args.fixture_revision,
        "auth_mode": args.auth_mode, "observed_at": observed_at, "ttl_days": args.ttl_days,
    }
    try:
        artifact = build_artifact(spec, Path(args.trx), options)
    except EvidenceError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    _write_emit_outputs(artifact, args)
    print(
        f"{spec.project}: {artifact['evidenceStatus']}, executedLiveCases={artifact['executedLiveCases']}, "
        f"actualEngine={artifact['actualEngine']}, artifact={args.output}"
    )
    return 0


def _cmd_validate(args: argparse.Namespace) -> int:
    artifact_path = Path(args.artifact)
    if not artifact_path.is_file():
        errors = [f"artifact file does not exist: {artifact_path}"]
    else:
        try:
            payload = json.loads(artifact_path.read_text(encoding="utf-8"))
        except json.JSONDecodeError as exc:
            errors = [f"artifact is not valid JSON: {exc}"]
        else:
            now: datetime | None = None
            if args.now:
                try:
                    now = parse_timestamp(args.now, "--now")
                except ValueError as exc:
                    print(f"error: {exc}", file=sys.stderr)
                    return 2
            errors = validate_artifact(payload, {
                "expected_provider": args.expected_provider, "expected_engine": args.expected_engine,
                "expected_commit": args.expected_commit, "max_age_days": args.max_age_days, "now": now,
            })
    if args.format == "json":
        print(json.dumps({"valid": not errors, "errors": errors}, indent=2))
    elif errors:
        print(f"INVALID warehouse live evidence: {artifact_path}", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
    else:
        print(f"VALID warehouse live evidence: {artifact_path}")
    return 1 if errors else 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    subparsers = parser.add_subparsers(dest="command", required=True)
    emit_p = subparsers.add_parser("emit", help="Emit an attested evidence artifact from a TRX")
    for flag, kwargs in (
        ("--provider", {"choices": sorted(PROVIDERS), "required": True}),
        ("--trx", {"required": True}), ("--output", {"required": True}), ("--commit", {"required": True}),
        ("--run-url", {"default": ""}), ("--actual-engine", {"default": ""}), ("--engine-version", {"default": ""}),
        ("--region-or-sku", {"default": ""}), ("--fixture-revision", {"default": ""}), ("--auth-mode", {"default": ""}),
        ("--ttl-days", {"type": int, "default": 7}), ("--observed-at", {"default": ""}),
        ("--summary-out", {"default": ""}), ("--github-output", {"default": ""}),
    ):
        emit_p.add_argument(flag, **kwargs)
    emit_p.set_defaults(func=_cmd_emit)
    val_p = subparsers.add_parser("validate", help="Validate an attested live evidence artifact")
    for flag, kwargs in (
        ("--artifact", {"required": True}), ("--expected-provider", {"choices": sorted(PROVIDERS), "default": None}),
        ("--expected-engine", {"default": None}), ("--expected-commit", {"default": None}),
        ("--max-age-days", {"type": int, "default": 7}), ("--now", {"default": ""}),
        ("--format", {"choices": ("text", "json"), "default": "text"}),
    ):
        val_p.add_argument(flag, **kwargs)
    val_p.set_defaults(func=_cmd_validate)
    args = parser.parse_args(argv)
    return int(args.func(args))


if __name__ == "__main__":
    sys.exit(main())
