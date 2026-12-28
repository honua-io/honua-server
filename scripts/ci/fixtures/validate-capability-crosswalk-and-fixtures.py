#!/usr/bin/env python3
"""Validate SDK provides/consumes crosswalk and capability profile fixtures against live repo definitions."""

from __future__ import annotations

import copy
import importlib.util
import json
import re
import sys
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
KEYS_PATH = REPO_ROOT / "docs" / "gis" / "data" / "capability-keys.v1.json"
MANIFEST_CW_PATH = REPO_ROOT / "docs" / "gis" / "data" / "capability-manifest-crosswalk.v1.json"
MATRIX_PATH = REPO_ROOT / "docs" / "gis" / "data" / "capability-matrix.v1.json"
MATRIX_SCRIPT = REPO_ROOT / "scripts" / "ci" / "generate-capability-matrix.py"
SDK_CW_PATH = REPO_ROOT / "docs" / "gis" / "data" / "sdk-capability-crosswalk.v1.json"
PROFILES_PATH = REPO_ROOT / "scripts" / "ci" / "fixtures" / "capabilities-raster-gp-profiles.v1.json"
EXTENDED_PROFILES_PATH = REPO_ROOT / "scripts" / "ci" / "fixtures" / "capabilities-3d-warehouse-operate-profiles.v1.json"
REASON_CODES_CS = REPO_ROOT / "src" / "Honua.Core" / "Core" / "Features" / "Capabilities" / "CapabilityReasonCodes.cs"
UNAVAILABLE_CODES_CS = REPO_ROOT / "src" / "Honua.Core" / "Core" / "Features" / "Capabilities" / "CapabilityUnavailableCodes.cs"
MATURITY_CS = REPO_ROOT / "src" / "Honua.Core" / "Core" / "Features" / "Capabilities" / "CapabilityMaturity.cs"

VALID_CONSUME_STATUSES = frozenset({"consumed", "partial", "not-consumed"})
VALID_EVIDENCE_STATUSES = frozenset({"verified", "missing", "stale", "not-required"})
SECRET_HINT_RE = re.compile(r"(password=|secret=|token=|postgres://|postgresql://|apikey=|stacktrace)", re.IGNORECASE)
CONST_STR_RE = re.compile(r'public\s+const\s+string\s+(\w+)\s*=\s*"([^"]+)"')
ENUM_MEMBER_RE = re.compile(r"^\s*([A-Z][A-Za-z0-9_]*)\s*=\s*-?\d+\s*,?", re.MULTILINE)


def load_live_references() -> dict[str, set[str] | dict[str, dict]]:
    cap_keys = {c["key"] for c in json.loads(KEYS_PATH.read_text(encoding="utf-8"))["capabilities"]}
    manifest_entries = {
        e["manifestId"]: e
        for e in json.loads(MANIFEST_CW_PATH.read_text(encoding="utf-8"))["entries"]
    }
    manifest_ids = set(manifest_entries.keys())
    reason_codes = set(dict(CONST_STR_RE.findall(REASON_CODES_CS.read_text(encoding="utf-8"))).values())
    unavailable_consts = dict(CONST_STR_RE.findall(UNAVAILABLE_CODES_CS.read_text(encoding="utf-8")))
    if "ErrorCode" in unavailable_consts:
        reason_codes.add(unavailable_consts["ErrorCode"])
    dependencies = {val for name, val in unavailable_consts.items() if name.endswith("Dependency")}
    maturities = set(ENUM_MEMBER_RE.findall(MATURITY_CS.read_text(encoding="utf-8")))
    return {
        "capabilityKeys": cap_keys,
        "manifestIds": manifest_ids,
        "manifestEntries": manifest_entries,
        "reasonCodes": reason_codes,
        "dependencies": dependencies,
        "maturities": maturities,
    }


def _check_ref_pair(label: str, entry: dict, refs: dict[str, set[str]]) -> list[str]:
    errors: list[str] = []
    key = entry.get("capabilityKey")
    manifest_id = entry.get("manifestId")
    if key not in refs["capabilityKeys"]:
        errors.append(f"{label}: unknown capabilityKey {key!r}")
    if manifest_id is not None and manifest_id not in refs["manifestIds"]:
        errors.append(f"{label}: unknown manifestId {manifest_id!r}")
    return errors


def _validate_sdk_block(sdk_name: str, sdk: dict, refs: dict[str, set[str]]) -> list[str]:
    errors: list[str] = []
    provides = sdk.get("provides") or []
    consumes = sdk.get("consumes") or []
    if not provides or not consumes:
        return [f"sdk.{sdk_name}: provides and consumes must both be non-empty"]
    provided_pairs: set[tuple[str, str | None]] = set()
    for entry in provides:
        errors.extend(_check_ref_pair(f"sdk.{sdk_name}.provides", entry, refs))
        pair = (entry.get("capabilityKey"), entry.get("manifestId"))
        if pair in provided_pairs:
            errors.append(f"sdk.{sdk_name}.provides: duplicate pair {pair!r}")
        provided_pairs.add(pair)
    consumed_pairs: set[tuple[str, str | None]] = set()
    for entry in consumes:
        errors.extend(_check_ref_pair(f"sdk.{sdk_name}.consumes", entry, refs))
        pair = (entry.get("capabilityKey"), entry.get("manifestId"))
        if pair in consumed_pairs:
            errors.append(f"sdk.{sdk_name}.consumes: duplicate pair {pair!r}")
        consumed_pairs.add(pair)
        if pair not in provided_pairs:
            errors.append(f"sdk.{sdk_name}.consumes: {pair!r} is not listed in provides")
        status = entry.get("status")
        if status not in VALID_CONSUME_STATUSES:
            errors.append(f"sdk.{sdk_name}.consumes: invalid status {status!r}")
        if status != "consumed" and not str(entry.get("note", "")).strip():
            errors.append(f"sdk.{sdk_name}.consumes: {pair!r} ({status}) requires a note")
    if not any(c.get("status") in {"partial", "not-consumed"} for c in consumes):
        errors.append(f"sdk.{sdk_name}: expected at least one explicit provides-vs-consumes distinction")
    return errors


def validate_sdk_crosswalk(doc: dict, refs: dict[str, set[str]]) -> list[str]:
    errors: list[str] = []
    if not doc.get("schemaVersion"):
        errors.append("sdk crosswalk missing schemaVersion")
    sdks = doc.get("sdks")
    if not isinstance(sdks, dict):
        return errors + ["sdk crosswalk missing sdks object"]
    expected_sdks = {"dotnet", "python", "javascript"}
    if not expected_sdks.issubset(sdks.keys()):
        errors.append(f"sdk crosswalk missing SDKs: {sorted(expected_sdks - set(sdks.keys()))}")
    for name, block in sdks.items():
        errors.extend(_validate_sdk_block(name, block, refs))
    return errors


def _validate_availability(pid: str, avail: dict, refs: dict[str, set[str]]) -> list[str]:
    state = avail.get("state")
    reason = avail.get("reasonCode")
    if state == "available":
        return [f"{pid}: available profile must not declare reasonCode {reason!r}"] if reason is not None else []
    if state == "unavailable":
        return [f"{pid}: unavailable profile has unknown reasonCode {reason!r}"] if reason not in refs["reasonCodes"] else []
    return [f"{pid}: invalid availability.state {state!r}"]


def _validate_profile(profile: dict, refs: dict[str, set[str]]) -> list[str]:
    pid = profile.get("profileId", "")
    missing = [axis for axis in ("definition", "availability", "maturity", "certification") if axis not in profile]
    if missing:
        return [f"{pid}: missing axis {axis!r}" for axis in missing]
    definition = profile["definition"]
    errors = _check_ref_pair(f"{pid}.definition", definition, refs)
    manifest_id = definition.get("manifestId")
    manifest_entries = refs.get("manifestEntries") or {}
    if manifest_id is not None and manifest_id in manifest_entries:
        expected = manifest_entries[manifest_id]
        expected_cap = expected.get("capability")
        if expected_cap and definition.get("capabilityKey") != expected_cap:
            errors.append(
                f"{pid}.definition: manifestId {manifest_id!r} maps to capability {expected_cap!r}, "
                f"not {definition.get('capabilityKey')!r}"
            )
        expected_kind = expected.get("kind")
        if expected_kind and definition.get("kind") != expected_kind:
            errors.append(
                f"{pid}.definition: manifestId {manifest_id!r} has kind {expected_kind!r}, "
                f"not {definition.get('kind')!r}"
            )
    if profile["maturity"] not in refs["maturities"]:
        errors.append(f"{pid}: unknown maturity {profile['maturity']!r}")
    if profile["certification"].get("evidenceStatus") not in VALID_EVIDENCE_STATUSES:
        errors.append(f"{pid}: invalid certification.evidenceStatus {profile['certification'].get('evidenceStatus')!r}")
    errors.extend(_validate_availability(pid, profile["availability"], refs))
    if SECRET_HINT_RE.search(json.dumps(profile)):
        errors.append(f"{pid}: potential secret/connection-string leak detected")
    return errors


def validate_profiles(
    doc: dict,
    refs: dict[str, set[str] | dict[str, dict]],
    required_domains: tuple[str, ...] = ("raster", "gp"),
) -> list[str]:
    errors: list[str] = []
    if not doc.get("schemaVersion"):
        errors.append("profiles fixture missing schemaVersion")
    profiles = doc.get("profiles")
    if not isinstance(profiles, list) or not profiles:
        return errors + ["profiles fixture must contain a non-empty profiles list"]
    seen_ids: set[str] = set()
    states_by_domain: dict[str, set[str]] = {}
    for profile in profiles:
        pid = profile.get("profileId", "")
        if not pid or pid in seen_ids:
            errors.append(f"invalid or duplicate profileId: {pid!r}")
            continue
        seen_ids.add(pid)
        errors.extend(_validate_profile(profile, refs))
        domain = profile.get("domain")
        state = (profile.get("availability") or {}).get("state")
        if domain and state:
            states_by_domain.setdefault(domain, set()).add(state)
    for domain in required_domains:
        if states_by_domain.get(domain) != {"available", "unavailable"}:
            errors.append(f"domain {domain!r} must include both available and unavailable profiles")
    if not any(
        p.get("maturity") == "Implemented" and (p.get("certification") or {}).get("evidenceStatus") != "verified"
        for p in profiles
    ):
        errors.append("expected at least one Implemented profile without verified certification")
    return errors


def _load_matrix_module():
    spec = importlib.util.spec_from_file_location("generate_capability_matrix", MATRIX_SCRIPT)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Unable to load {MATRIX_SCRIPT}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _build_live_matrix() -> dict:
    matrix_mod = _load_matrix_module()
    return matrix_mod.build_matrix(matrix_mod.load_live_sources())


def validate_shared_projection(matrix: dict, refs: dict[str, set[str] | dict[str, dict]]) -> list[str]:
    matrix_mod = _load_matrix_module()
    errors = list(matrix_mod.validate_release_evidence(matrix))
    manifest_entries = refs.get("manifestEntries") or {}
    projected = {
        entry["manifestId"]: entry
        for entry in matrix.get("manifestProjection") or []
        if isinstance(entry, dict) and entry.get("manifestId")
    }
    for manifest_id, expected in sorted(manifest_entries.items()):
        actual = projected.get(manifest_id)
        if actual is None:
            errors.append(f"capability-matrix.manifestProjection: missing manifestId {manifest_id!r}")
            continue
        if actual.get("capabilityKey") != expected.get("capability"):
            errors.append(
                f"capability-matrix.manifestProjection[{manifest_id}]: capabilityKey "
                f"{actual.get('capabilityKey')!r} != crosswalk {expected.get('capability')!r}"
            )
        if actual.get("kind") != expected.get("kind") or actual.get("category") != expected.get("category"):
            errors.append(f"capability-matrix.manifestProjection[{manifest_id}]: kind/category mismatch with crosswalk")
    extra_ids = sorted(set(projected) - set(manifest_entries))
    errors.extend(f"capability-matrix.manifestProjection: unexpected manifestId {mid!r}" for mid in extra_ids)
    return errors


class CapabilityCrosswalkAndProfilesTests(unittest.TestCase):
    def setUp(self) -> None:
        self.refs = load_live_references()
        self.sdk_cw = json.loads(SDK_CW_PATH.read_text(encoding="utf-8"))
        self.profiles = json.loads(PROFILES_PATH.read_text(encoding="utf-8"))
        self.extended_profiles = json.loads(EXTENDED_PROFILES_PATH.read_text(encoding="utf-8"))
        self.matrix = _build_live_matrix()

    def test_live_shared_projection_and_ga_evidence_are_valid(self) -> None:
        self.assertEqual(validate_shared_projection(self.matrix, self.refs), [])

    def test_shared_projection_rejects_unknown_required_cell_and_missing_manifest_id(self) -> None:
        broken = copy.deepcopy(self.matrix)
        wms = next(c for c in broken["capabilities"] if c["key"] == "serve.wms")
        wms["interop"][0]["freshness"] = {"state": "unknown", "ageDays": None, "runDate": None}
        broken["manifestProjection"] = [
            e for e in broken["manifestProjection"] if e["manifestId"] != "jobs.runner"
        ]
        errors = validate_shared_projection(broken, self.refs)
        self.assertTrue(any("required interop cell" in e for e in errors))
        self.assertTrue(any("missing manifestId 'jobs.runner'" in e for e in errors))

    def test_live_sdk_crosswalk_is_valid(self) -> None:
        self.assertEqual(validate_sdk_crosswalk(self.sdk_cw, self.refs), [])

    def test_live_raster_and_gp_profiles_are_valid(self) -> None:
        self.assertEqual(validate_profiles(self.profiles, self.refs), [])
        known_deps = self.refs["dependencies"]
        used_known_deps = {
            p["availability"]["dependency"]
            for p in self.profiles["profiles"]
            if p["availability"].get("dependency") in known_deps
        }
        self.assertTrue({"system-database", "job-queue", "long-lived-host", "workflow-definition-store"}.issubset(used_known_deps))

    def test_live_3d_warehouse_and_operate_profiles_are_valid(self) -> None:
        self.assertEqual(
            validate_profiles(
                self.extended_profiles,
                self.refs,
                required_domains=("3d", "warehouse", "operate"),
            ),
            [],
        )
        known_deps = self.refs["dependencies"]
        used_known_deps = {
            p["availability"]["dependency"]
            for p in self.extended_profiles["profiles"]
            if p["availability"].get("dependency") in known_deps
        }
        self.assertIn("system-database", used_known_deps)
        covered_keys = {p["definition"]["capabilityKey"] for p in self.extended_profiles["profiles"]}
        self.assertTrue(
            {
                "serve.3d-tiles-scene",
                "serve.i3s-scene",
                "scene.catalog",
                "scene.bim-ingest",
                "provider.snowflake",
                "provider.databricks",
                "provider.redshift",
                "admin.control-plane",
                "operations.proposals",
                "ops.health",
                "ops.observability",
            }.issubset(covered_keys)
        )

    def test_extended_profiles_reject_missing_domain_and_crosswalk_mismatch(self) -> None:
        broken = copy.deepcopy(self.extended_profiles)
        broken["profiles"] = [p for p in broken["profiles"] if p["domain"] != "warehouse"]
        for p in broken["profiles"]:
            if p["profileId"] == "operate.status.configured":
                p["definition"]["capabilityKey"] = "ops.health"
                p["definition"]["kind"] = "ProtocolOperation"
        errors = validate_profiles(broken, self.refs, required_domains=("3d", "warehouse", "operate"))
        self.assertTrue(any("domain 'warehouse'" in e for e in errors))
        self.assertTrue(any("maps to capability 'admin.control-plane'" in e for e in errors))
        self.assertTrue(any("has kind 'Feature'" in e for e in errors))

    def test_extended_profiles_reject_bad_reason_bad_maturity_and_secret_leak(self) -> None:
        broken = copy.deepcopy(self.extended_profiles)
        broken["profiles"][1]["availability"]["reasonCode"] = "invented-reason"
        broken["profiles"][1]["maturity"] = "SuperGA"
        broken["profiles"][1]["scenario"] = "postgresql://user:pass@db/main"
        errors = validate_profiles(broken, self.refs, required_domains=("3d", "warehouse", "operate"))
        self.assertTrue(any("unknown reasonCode" in e for e in errors))
        self.assertTrue(any("unknown maturity" in e for e in errors))
        self.assertTrue(any("secret/connection-string" in e for e in errors))

    def test_sdk_crosswalk_rejects_unknown_key_and_unprovided_consume(self) -> None:
        broken = copy.deepcopy(self.sdk_cw)
        broken["sdks"]["python"]["consumes"][0]["capabilityKey"] = "does.not-exist"
        errors = validate_sdk_crosswalk(broken, self.refs)
        self.assertTrue(any("unknown capabilityKey" in e for e in errors))
        self.assertTrue(any("not listed in provides" in e for e in errors))

    def test_sdk_crosswalk_rejects_unknown_manifest_id(self) -> None:
        broken = copy.deepcopy(self.sdk_cw)
        broken["sdks"]["dotnet"]["provides"][0]["manifestId"] = "fake.manifest"
        errors = validate_sdk_crosswalk(broken, self.refs)
        self.assertTrue(any("unknown manifestId" in e for e in errors))

    def test_profiles_reject_bad_reason_bad_maturity_and_secret_leak(self) -> None:
        broken = copy.deepcopy(self.profiles)
        broken["profiles"][1]["availability"]["reasonCode"] = "invented-reason"
        broken["profiles"][1]["maturity"] = "SuperGA"
        broken["profiles"][1]["scenario"] = "postgres://user:pass@db/main"
        errors = validate_profiles(broken, self.refs)
        self.assertTrue(any("unknown reasonCode" in e for e in errors))
        self.assertTrue(any("unknown maturity" in e for e in errors))
        self.assertTrue(any("secret/connection-string" in e for e in errors))

    def test_profiles_require_reason_on_unavailable_and_none_on_available(self) -> None:
        broken = copy.deepcopy(self.profiles)
        broken["profiles"][0]["availability"]["reasonCode"] = "license-required"
        broken["profiles"][1]["availability"]["reasonCode"] = None
        errors = validate_profiles(broken, self.refs)
        self.assertTrue(any("available profile must not declare reasonCode" in e for e in errors))
        self.assertTrue(any("unknown reasonCode" in e for e in errors))


def main(argv: list[str] | None = None) -> int:
    args = argv if argv is not None else sys.argv[1:]
    if args == ["--test"]:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(CapabilityCrosswalkAndProfilesTests)
        return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1
    refs = load_live_references()
    errors = validate_sdk_crosswalk(json.loads(SDK_CW_PATH.read_text(encoding="utf-8")), refs)
    errors.extend(validate_profiles(json.loads(PROFILES_PATH.read_text(encoding="utf-8")), refs))
    errors.extend(
        validate_profiles(
            json.loads(EXTENDED_PROFILES_PATH.read_text(encoding="utf-8")),
            refs,
            required_domains=("3d", "warehouse", "operate"),
        )
    )
    errors.extend(validate_shared_projection(_build_live_matrix(), refs))
    if errors:
        for err in errors:
            print(f"error: {err}", file=sys.stderr)
        return 1
    print("OK: SDK crosswalk, profile fixtures, shared projection, and GA release evidence match live definitions.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
