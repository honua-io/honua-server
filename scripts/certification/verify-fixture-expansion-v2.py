#!/usr/bin/env python3
"""Verify the 2027.1 canonical fixture expansion spec (tranche 2 of #3435).

Checks that ``docs/gis/data/client-certification-fixture-expansion.v2.json``:
- binds to the frozen 2026.1 v1 manifest without altering its denominator,
- carries a matching content-addressed ``specRevision`` digest,
- covers all five tranche-2 scenario families (crs-axis, limits,
  range-conditional-http, auth-denial, recovery),
- maps every case to a real capability key and exact maturity from
  ``docs/gis/data/capability-matrix.v1.json`` without promoting maturity,
- explicitly declares applicable and governed not-applicable protocols, and
- keeps deferred capabilities non-promotable by fixture presence alone.

Usage:
    python3 scripts/certification/verify-fixture-expansion-v2.py
    python3 scripts/certification/verify-fixture-expansion-v2.py --print-revision
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import sys
from pathlib import Path

ROOT_MARKER = "Honua.sln"
EXPANSION_RELATIVE_PATH = "docs/gis/data/client-certification-fixture-expansion.v2.json"
V1_MANIFEST_RELATIVE_PATH = "docs/gis/data/client-certification-fixture.v1.json"
CAPABILITY_MATRIX_RELATIVE_PATH = "docs/gis/data/capability-matrix.v1.json"
EXPANSION_MANIFEST_ID = "honua.client-certification-fixture-expansion/v2"
V1_MANIFEST_ID = "honua.client-certification-fixture/v1"
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
CASE_ID_RE = re.compile(r"^FIX2-[A-Z]+-\d{2}$")
REQUIRED_FAMILIES = frozenset(
    {
        "crs-axis",
        "limits",
        "range-conditional-http",
        "auth-denial",
        "recovery",
    }
)
REQUIRED_DEFERRED = frozenset(
    {"copc", "kerchunk", "warehouse", "raster-expansion", "scene-3d"}
)
TRACKING_PREFIX = "https://github.com/honua-io/"


def canonical_json_digest(value: object) -> str:
    encoded = json.dumps(
        value, sort_keys=True, separators=(",", ":"), ensure_ascii=False
    ).encode("utf-8")
    return "sha256:" + hashlib.sha256(encoded).hexdigest()


def repository_root(start: Path) -> Path:
    current = start.resolve()
    for candidate in (current, *current.parents):
        if (candidate / ROOT_MARKER).is_file():
            return candidate
    raise SystemExit(f"unable to locate {ROOT_MARKER} above {start}")


def _verify_base_fixture(manifest: dict, root: Path) -> tuple[list[str], set[str]]:
    problems: list[str] = []
    base = manifest.get("baseFixture")
    if not isinstance(base, dict):
        return ["baseFixture must be an object"], set()

    v1_path = root / base.get("path", V1_MANIFEST_RELATIVE_PATH)
    if not v1_path.is_file():
        return [f"baseFixture path does not exist: {base.get('path')}"], set()

    v1 = json.loads(v1_path.read_text(encoding="utf-8"))
    if v1.get("status") != "frozen":
        problems.append("base v1 manifest status must remain 'frozen'")
    if v1.get("manifestId") != V1_MANIFEST_ID:
        problems.append(f"base v1 manifestId must be {V1_MANIFEST_ID}")
    if base.get("manifestId") != V1_MANIFEST_ID:
        problems.append(f"baseFixture.manifestId must be {V1_MANIFEST_ID}")
    for field in ("fixtureRevision", "serverConfigRevision", "authPolicyRevision"):
        if base.get(field) != v1.get(field):
            problems.append(
                f"baseFixture.{field} drift: expansion={base.get(field)} v1={v1.get(field)}"
            )
    v1_case_ids = {case["id"] for case in v1.get("cases", [])}
    return problems, v1_case_ids


def _verify_tolerance(expected: dict, case_id: str) -> list[str]:
    if "tolerance" not in expected or expected["tolerance"] is None:
        return []
    tol = expected["tolerance"]
    if not isinstance(tol, dict):
        return [f"cases[{case_id}]: expectedResult.tolerance must be an object"]
    value = tol.get("value")
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return [f"cases[{case_id}]: tolerance.value must be a finite number"]
    if not math.isfinite(value) or value < 0:
        return [f"cases[{case_id}]: tolerance.value must be finite and non-negative"]
    if not tol.get("unit"):
        return [f"cases[{case_id}]: tolerance.unit must be non-empty"]
    return []


def verify(manifest: dict, root: Path) -> list[str]:
    problems: list[str] = []
    if manifest.get("manifestId") != EXPANSION_MANIFEST_ID:
        problems.append(f"manifestId must be {EXPANSION_MANIFEST_ID}")
    if manifest.get("targetRelease") != "2027.1":
        problems.append("targetRelease must be '2027.1'")
    if manifest.get("status") != "draft":
        problems.append("status must remain 'draft' until live evidence promotes cases")
    if not str(manifest.get("trackingIssue", "")).startswith(TRACKING_PREFIX):
        problems.append("trackingIssue must point at a honua-io tracking issue")

    base_problems, v1_case_ids = _verify_base_fixture(manifest, root)
    problems.extend(base_problems)

    spec = manifest.get("spec")
    if not isinstance(spec, dict):
        return problems + ["spec must be an object"]

    expected_revision = canonical_json_digest(spec)
    recorded_revision = manifest.get("specRevision", "")
    if not DIGEST_RE.fullmatch(recorded_revision):
        problems.append("specRevision must be a sha256:<64 hex> digest")
    elif recorded_revision != expected_revision:
        problems.append(
            f"specRevision drift: manifest={recorded_revision} recomputed={expected_revision}"
        )

    families_list = spec.get("scenarioFamilies", [])
    families: dict[str, str] = {}
    for entry in families_list:
        fam_id = entry.get("id", "")
        if fam_id in families:
            problems.append(f"scenarioFamilies: duplicate id {fam_id}")
        if not entry.get("scenarioFacetId") or not entry.get("description"):
            problems.append(f"scenarioFamilies[{fam_id}]: missing facet or description")
        families[fam_id] = entry.get("scenarioFacetId", "")

    missing_families = sorted(REQUIRED_FAMILIES - set(families))
    if missing_families:
        problems.append(f"missing required scenario families: {missing_families}")

    reasons = {
        entry.get("id", ""): entry.get("reason", "")
        for entry in spec.get("notApplicableReasons", [])
    }
    for reason_id, reason_text in reasons.items():
        if not reason_id or not reason_text:
            problems.append(f"notApplicableReasons: invalid entry {reason_id!r}")

    matrix_path = root / CAPABILITY_MATRIX_RELATIVE_PATH
    if not matrix_path.is_file():
        return problems + [f"missing capability matrix: {CAPABILITY_MATRIX_RELATIVE_PATH}"]
    matrix = json.loads(matrix_path.read_text(encoding="utf-8"))
    capabilities = {row["key"]: row for row in matrix.get("capabilities", [])}

    cases = spec.get("cases", [])
    seen_case_ids: set[str] = set()
    family_counts: dict[str, int] = {fam: 0 for fam in families}
    for case in cases:
        case_id = case.get("id", "")
        if not CASE_ID_RE.fullmatch(case_id):
            problems.append(f"cases: invalid case id format {case_id!r}")
        if case_id in seen_case_ids:
            problems.append(f"cases: duplicate case id {case_id}")
        if case_id in v1_case_ids:
            problems.append(f"cases: {case_id} collides with frozen v1 case id")
        seen_case_ids.add(case_id)

        family = case.get("family", "")
        if family not in families:
            problems.append(f"cases[{case_id}]: unknown family {family!r}")
        else:
            family_counts[family] += 1
            if case.get("scenarioFacetId") != families[family]:
                problems.append(
                    f"cases[{case_id}]: scenarioFacetId does not match family {family}"
                )

        for required_field in ("description", "deterministicGenerator"):
            if not isinstance(case.get(required_field), str) or not case[required_field].strip():
                problems.append(f"cases[{case_id}]: missing {required_field}")

        expected = case.get("expectedResult")
        if not isinstance(expected, dict) or not expected.get("invariant"):
            problems.append(f"cases[{case_id}]: expectedResult.invariant is required")
        else:
            problems.extend(_verify_tolerance(expected, case_id))

        cap_key = case.get("owningCapabilityKey", "")
        cap_row = capabilities.get(cap_key)
        if cap_row is None:
            problems.append(f"cases[{case_id}]: unknown capability key {cap_key!r}")
        else:
            if case.get("owningCapabilityMaturity") != cap_row["maturity"]:
                problems.append(
                    f"cases[{case_id}]: owningCapabilityMaturity drift for {cap_key}: "
                    f"spec={case.get('owningCapabilityMaturity')} matrix={cap_row['maturity']}"
                )
            if case.get("owningCapabilityStatus") != cap_row["status"]:
                problems.append(
                    f"cases[{case_id}]: owningCapabilityStatus drift for {cap_key}: "
                    f"spec={case.get('owningCapabilityStatus')} matrix={cap_row['status']}"
                )

        if case.get("promotesMaturity") is not False:
            problems.append(f"cases[{case_id}]: promotesMaturity must be false")

        applicable = case.get("applicableProtocols")
        not_applicable = case.get("notApplicableProtocols")
        if not isinstance(applicable, list) or not applicable:
            problems.append(f"cases[{case_id}]: applicableProtocols must be non-empty")
            applicable_set: set[str] = set()
        else:
            applicable_set = set(applicable)
        if not isinstance(not_applicable, dict):
            problems.append(f"cases[{case_id}]: notApplicableProtocols must be an object")
            na_set: set[str] = set()
        else:
            na_set = set(not_applicable)
            for proto, reason_id in not_applicable.items():
                if reason_id not in reasons:
                    problems.append(
                        f"cases[{case_id}]: protocol {proto!r} uses ungoverned N/A reason {reason_id!r}"
                    )
        overlap = applicable_set & na_set
        if overlap:
            problems.append(
                f"cases[{case_id}]: protocols both applicable and N/A: {sorted(overlap)}"
            )

    for fam, count in family_counts.items():
        if count == 0:
            problems.append(f"scenario family {fam!r} has zero cases")

    guard = spec.get("promotionGuard")
    if not isinstance(guard, dict):
        problems.append("spec.promotionGuard must be an object")
    else:
        if guard.get("mayPromoteDeferredCapabilities") is not False:
            problems.append("promotionGuard.mayPromoteDeferredCapabilities must be false")
        if guard.get("retroactivelyModifiesV1Denominator") is not False:
            problems.append("promotionGuard.retroactivelyModifiesV1Denominator must be false")
        deferred = guard.get("deferredCapabilities", {})
        if not isinstance(deferred, dict):
            problems.append("promotionGuard.deferredCapabilities must be an object")
        else:
            missing_deferred = sorted(REQUIRED_DEFERRED - set(deferred))
            if missing_deferred:
                problems.append(
                    f"promotionGuard missing deferred capabilities: {missing_deferred}"
                )
            for name, entry in deferred.items():
                if not isinstance(entry, dict) or entry.get("promotionPermittedByFixture") is not False:
                    problems.append(
                        f"promotionGuard.deferredCapabilities[{name}] must set promotionPermittedByFixture=false"
                    )

    return problems


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=None)
    parser.add_argument("--manifest", type=Path, default=None)
    parser.add_argument("--print-revision", action="store_true")
    args = parser.parse_args(argv)

    root = args.root or repository_root(Path(__file__).parent)
    manifest_path = args.manifest or (root / EXPANSION_RELATIVE_PATH)
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        print(f"FAIL {manifest_path}: {exc}", file=sys.stderr)
        return 2

    if args.print_revision:
        print(canonical_json_digest(manifest["spec"]))
        return 0

    problems = verify(manifest, root)
    if problems:
        print(f"FAIL {len(problems)} fixture-expansion-v2 problem(s):", file=sys.stderr)
        for problem in problems:
            print(f"  - {problem}", file=sys.stderr)
        return 1

    print(f"OK   {EXPANSION_RELATIVE_PATH}")
    print(f"     specRevision {manifest['specRevision']}")
    print(
        f"     families {len(manifest['spec']['scenarioFamilies'])}, "
        f"cases {len(manifest['spec']['cases'])}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
