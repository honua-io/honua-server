#!/usr/bin/env python3
"""Verify the 2027.1 canonical fixture expansion spec.

Checks that ``docs/gis/data/client-certification-fixture-expansion.v2.json``:
- binds to the frozen 2026.1 v1 manifest without altering its denominator,
- carries a matching content-addressed ``specRevision`` digest,
- covers all nine 2027.1 scenario families (crs-axis, limits,
  range-conditional-http, auth-denial, recovery, geometry-topology,
  schema-edit-sync, raster-dem-multidim, scene-3d),
- explicitly enumerates all required 3D scene facets without implying them
  and keeps Azure owned outside the denominator,
- maps every case to a real capability key and its exact maturity levels from
  ``docs/gis/data/capability-matrix.v1.json`` without promoting maturity,
- explicitly declares applicable and governed not-applicable protocols, and
- keeps deferred capabilities non-promotable by fixture presence alone.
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
        "geometry-topology",
        "schema-edit-sync",
        "raster-dem-multidim",
        "scene-3d",
    }
)
REQUIRED_DEFERRED = frozenset(
    {"copc", "kerchunk", "warehouse", "raster-expansion", "scene-3d"}
)
REQUIRED_SCENE3D_FACETS = {
    "treeOrigins": frozenset({"generated", "imported"}),
    "deliveryModes": frozenset({"public", "protected"}),
    "storageBackends": frozenset({"local", "s3"}),
    "servingFormats": frozenset({"3d-tiles", "i3s", "quantized-mesh", "unclassified"}),
    "contentKinds": frozenset({"root-tileset", "nested-tileset", "glb", "textures", "pnts", "unclassified"}),
    "httpDeliveryChecks": frozenset({"range", "head", "conditional", "cache", "revision-replacement"}),
    "negativeChecks": frozenset(
        {
            "malformed-archives",
            "unsafe-archives",
            "access-session-scope",
            "access-session-refresh",
            "access-session-redirect",
            "access-session-leak",
        }
    ),
    "accountingSummaries": frozenset({"source-bytes", "output-bytes", "object-count"}),
}
AZURE_OWNER_ISSUE = "https://github.com/honua-io/honua-server/issues/3456"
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


def _verify_header(manifest: dict) -> list[str]:
    problems: list[str] = []
    if manifest.get("manifestId") != EXPANSION_MANIFEST_ID:
        problems.append(f"manifestId must be {EXPANSION_MANIFEST_ID}")
    if manifest.get("targetRelease") != "2027.1":
        problems.append("targetRelease must be '2027.1'")
    if manifest.get("status") != "draft":
        problems.append("status must remain 'draft' until live evidence promotes cases")
    if not str(manifest.get("trackingIssue", "")).startswith(TRACKING_PREFIX):
        problems.append("trackingIssue must point at a honua-io tracking issue")
    return problems


def _verify_base_fixture(manifest: dict, root: Path) -> tuple[list[str], set[str]]:
    base = manifest.get("baseFixture")
    if not isinstance(base, dict):
        return ["baseFixture must be an object"], set()
    v1_path = root / base.get("path", V1_MANIFEST_RELATIVE_PATH)
    if not v1_path.is_file():
        return [f"baseFixture path does not exist: {base.get('path')}"], set()
    problems: list[str] = []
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
    return problems, {case["id"] for case in v1.get("cases", [])}


def _verify_revision(manifest: dict, spec: dict) -> list[str]:
    expected = canonical_json_digest(spec)
    recorded = manifest.get("specRevision", "")
    if not DIGEST_RE.fullmatch(recorded):
        return ["specRevision must be a sha256:<64 hex> digest"]
    if recorded != expected:
        return [f"specRevision drift: manifest={recorded} recomputed={expected}"]
    return []


def _verify_families(spec: dict) -> tuple[dict[str, str], list[str]]:
    families: dict[str, str] = {}
    problems: list[str] = []
    for entry in spec.get("scenarioFamilies", []):
        fam_id = entry.get("id", "")
        if fam_id in families:
            problems.append(f"scenarioFamilies: duplicate id {fam_id}")
        if not entry.get("scenarioFacetId") or not entry.get("description"):
            problems.append(f"scenarioFamilies[{fam_id}]: missing facet or description")
        families[fam_id] = entry.get("scenarioFacetId", "")
    missing = sorted(REQUIRED_FAMILIES - set(families))
    if missing:
        problems.append(f"missing required scenario families: {missing}")
    return families, problems


def _verify_reasons(spec: dict) -> tuple[dict[str, str], list[str]]:
    reasons = {
        entry.get("id", ""): entry.get("reason", "")
        for entry in spec.get("notApplicableReasons", [])
    }
    problems = [
        f"notApplicableReasons: invalid entry {rid!r}"
        for rid, text in reasons.items()
        if not rid or not text
    ]
    return reasons, problems


def _verify_tolerance(expected: dict, case_id: str) -> list[str]:
    tol = expected.get("tolerance")
    if tol is None:
        return []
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


def _verify_case_capability(case: dict, capabilities: dict[str, dict]) -> list[str]:
    case_id = case.get("id", "")
    cap_key = case.get("owningCapabilityKey", "")
    cap_row = capabilities.get(cap_key)
    problems: list[str] = []
    if cap_row is None:
        problems.append(f"cases[{case_id}]: unknown capability key {cap_key!r}")
    else:
        levels = sorted(cap_row["maturity"])
        if case.get("owningCapabilityMaturity") != levels:
            problems.append(
                f"cases[{case_id}]: owningCapabilityMaturity drift for {cap_key}: "
                f"spec={case.get('owningCapabilityMaturity')} matrix={levels}"
            )
        if case.get("owningCapabilityStatus") != cap_row["status"]:
            problems.append(
                f"cases[{case_id}]: owningCapabilityStatus drift for {cap_key}: "
                f"spec={case.get('owningCapabilityStatus')} matrix={cap_row['status']}"
            )
    if case.get("promotesMaturity") is not False:
        problems.append(f"cases[{case_id}]: promotesMaturity must be false")
    return problems


def _verify_case_protocols(case: dict, reasons: dict[str, str]) -> list[str]:
    case_id = case.get("id", "")
    problems: list[str] = []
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
    return problems


def _verify_case(case: dict, seen_ids: frozenset[str], ctx: dict) -> list[str]:
    case_id = case.get("id", "")
    problems: list[str] = []
    if not CASE_ID_RE.fullmatch(case_id):
        problems.append(f"cases: invalid case id format {case_id!r}")
    if case_id in seen_ids:
        problems.append(f"cases: duplicate case id {case_id}")
    if case_id in ctx["v1_case_ids"]:
        problems.append(f"cases: {case_id} collides with frozen v1 case id")
    family = case.get("family", "")
    if family not in ctx["families"]:
        problems.append(f"cases[{case_id}]: unknown family {family!r}")
    elif case.get("scenarioFacetId") != ctx["families"][family]:
        problems.append(f"cases[{case_id}]: scenarioFacetId does not match family {family}")
    for field in ("description", "deterministicGenerator"):
        if not isinstance(case.get(field), str) or not case[field].strip():
            problems.append(f"cases[{case_id}]: missing {field}")
    expected = case.get("expectedResult")
    if not isinstance(expected, dict) or not expected.get("invariant"):
        problems.append(f"cases[{case_id}]: expectedResult.invariant is required")
    else:
        problems.extend(_verify_tolerance(expected, case_id))
    problems.extend(_verify_case_capability(case, ctx["capabilities"]))
    problems.extend(_verify_case_protocols(case, ctx["reasons"]))
    return problems


def _verify_cases(cases: list[dict], ctx: dict) -> list[str]:
    problems: list[str] = []
    seen_ids: set[str] = set()
    counts = {fam: 0 for fam in ctx["families"]}
    for case in cases:
        problems.extend(_verify_case(case, frozenset(seen_ids), ctx))
        seen_ids.add(case.get("id", ""))
        fam = case.get("family", "")
        if fam in counts:
            counts[fam] += 1
    for fam, count in counts.items():
        if count == 0:
            problems.append(f"scenario family {fam!r} has zero cases")
    return problems


def _verify_promotion_guard(guard: object) -> list[str]:
    if not isinstance(guard, dict):
        return ["spec.promotionGuard must be an object"]
    problems: list[str] = []
    if guard.get("mayPromoteDeferredCapabilities") is not False:
        problems.append("promotionGuard.mayPromoteDeferredCapabilities must be false")
    if guard.get("retroactivelyModifiesV1Denominator") is not False:
        problems.append("promotionGuard.retroactivelyModifiesV1Denominator must be false")
    deferred = guard.get("deferredCapabilities", {})
    if not isinstance(deferred, dict):
        return problems + ["promotionGuard.deferredCapabilities must be an object"]
    missing = sorted(REQUIRED_DEFERRED - set(deferred))
    if missing:
        problems.append(f"promotionGuard missing deferred capabilities: {missing}")
    for name, entry in deferred.items():
        if not isinstance(entry, dict) or entry.get("promotionPermittedByFixture") is not False:
            problems.append(
                f"promotionGuard.deferredCapabilities[{name}] must set promotionPermittedByFixture=false"
            )
    return problems


def _verify_scene3d_facet_lists(matrix: dict) -> list[str]:
    problems: list[str] = []
    for field, required in REQUIRED_SCENE3D_FACETS.items():
        values = matrix.get(field)
        valid_list = isinstance(values, list) and all(isinstance(v, str) and v for v in values)
        if not valid_list:
            problems.append(f"scene3dFacetMatrix.{field} must be a non-empty string list")
            continue
        missing = sorted(required - set(values))
        if missing:
            problems.append(f"scene3dFacetMatrix.{field} missing required facets: {missing}")
    return problems


def _verify_scene3d_facets(matrix: object) -> list[str]:
    if not isinstance(matrix, dict):
        return ["spec.scene3dFacetMatrix must be an object"]
    problems = _verify_scene3d_facet_lists(matrix)
    if matrix.get("profilePresencePromotesMaturity") is not False:
        problems.append("scene3dFacetMatrix.profilePresencePromotesMaturity must be false")
    if "azure" in (matrix.get("storageBackends") or []):
        problems.append("scene3dFacetMatrix.storageBackends must not include azure (owned by #3456)")
    excluded = matrix.get("excludedStorageBackends")
    azure_entry = excluded.get("azure") if isinstance(excluded, dict) else None
    if not isinstance(azure_entry, dict) or azure_entry.get("ownerIssue") != AZURE_OWNER_ISSUE:
        problems.append(f"scene3dFacetMatrix.excludedStorageBackends.azure must cite {AZURE_OWNER_ISSUE}")
    return problems


def verify(manifest: dict, root: Path) -> list[str]:
    problems = _verify_header(manifest)
    base_problems, v1_case_ids = _verify_base_fixture(manifest, root)
    problems.extend(base_problems)
    spec = manifest.get("spec")
    if not isinstance(spec, dict):
        return problems + ["spec must be an object"]
    problems.extend(_verify_revision(manifest, spec))
    families, fam_problems = _verify_families(spec)
    reasons, reason_problems = _verify_reasons(spec)
    problems.extend(fam_problems)
    problems.extend(reason_problems)
    matrix_path = root / CAPABILITY_MATRIX_RELATIVE_PATH
    if not matrix_path.is_file():
        return problems + [f"missing capability matrix: {CAPABILITY_MATRIX_RELATIVE_PATH}"]
    matrix = json.loads(matrix_path.read_text(encoding="utf-8"))
    ctx = {
        "v1_case_ids": v1_case_ids,
        "families": families,
        "reasons": reasons,
        "capabilities": {row["key"]: row for row in matrix.get("capabilities", [])},
    }
    problems.extend(_verify_cases(spec.get("cases", []), ctx))
    problems.extend(_verify_promotion_guard(spec.get("promotionGuard")))
    problems.extend(_verify_scene3d_facets(spec.get("scene3dFacetMatrix")))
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
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
