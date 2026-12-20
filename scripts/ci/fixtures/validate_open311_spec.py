#!/usr/bin/env python3
"""Validate the draft Open311 GeoReport v2 OpenAPI 3.1 contract against WorkTask."""

from __future__ import annotations

import argparse
import copy
import json
import re
import sys
import unittest
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[3]
DEFAULT_SPEC_PATH = ROOT / "docs/developer/api-specs/open311-georeport-v2.json"
WORKTASK_CONTRACTS_PATH = ROOT / "src/Honua.Core/Core/Features/Assets/WorkTaskContracts.cs"

REQUIRED_PATHS = {
    "/discovery",
    "/services.{format}",
    "/services/{service_code}.{format}",
    "/requests.{format}",
    "/requests/{service_request_id}.{format}",
    "/tokens/{token}.{format}",
}
PII_FIELDS = {"first_name", "last_name", "email", "phone"}
STATUS_CONST_RE = re.compile(r'public const string \w+ = "([a-z_]+)";')


def _extract_worktask_statuses(cs_path: Path = WORKTASK_CONTRACTS_PATH) -> set[str]:
    text = cs_path.read_text(encoding="utf-8")
    match = re.search(r"public static class WorkTaskStatus\s*\{(.*?)\}", text, re.DOTALL)
    if not match:
        raise ValueError(f"Could not locate WorkTaskStatus in {cs_path}")
    return set(STATUS_CONST_RE.findall(match.group(1)))


def _check_media_types(paths: dict[str, Any]) -> None:
    for path_name, path_item in paths.items():
        for method, op in path_item.items():
            if method.lower() not in {"get", "post"}:
                continue
            content = op.get("responses", {}).get("200", {}).get("content", {})
            for media in ("application/json", "application/xml"):
                if media not in content:
                    raise ValueError(f"{method.upper()} {path_name} missing {media} response")


def _check_status_map(spec: dict[str, Any], worktask_statuses: set[str] | None) -> None:
    status_map = spec.get("x-honua-worktask-status-map")
    if not isinstance(status_map, dict):
        raise ValueError("spec missing x-honua-worktask-status-map")
    expected_statuses = worktask_statuses if worktask_statuses is not None else _extract_worktask_statuses()
    if set(status_map) != expected_statuses:
        raise ValueError(f"status map keys {sorted(status_map)} do not match WorkTaskStatus {sorted(expected_statuses)}")
    for wt_status, o311_status in status_map.items():
        if o311_status not in {"open", "closed"}:
            raise ValueError(f"invalid Open311 status {o311_status!r} for {wt_status}")


def _check_no_store_headers(paths: dict[str, Any]) -> None:
    for path_key, method in (("/requests.{format}", "post"), ("/tokens/{token}.{format}", "get")):
        header = paths[path_key][method].get("responses", {}).get("200", {}).get("headers", {}).get("Cache-Control", {})
        if header.get("required") is not True or header.get("schema", {}).get("const") != "private, no-store":
            raise ValueError(f"{method.upper()} {path_key} must require Cache-Control: private, no-store")


def validate_spec(spec: dict[str, Any], *, worktask_statuses: set[str] | None = None) -> None:
    if spec.get("openapi") != "3.1.0":
        raise ValueError("spec must declare openapi 3.1.0")
    paths = spec.get("paths")
    if not isinstance(paths, dict):
        raise ValueError("spec must include paths object")
    missing_paths = REQUIRED_PATHS - set(paths)
    if missing_paths:
        raise ValueError(f"missing required Open311 paths: {sorted(missing_paths)}")
    _check_media_types(paths)
    _check_no_store_headers(paths)
    public_schema = spec["components"]["schemas"]["PublicServiceRequest"]
    if public_schema.get("additionalProperties") is not False:
        raise ValueError("PublicServiceRequest must set additionalProperties=false")
    leaked_pii = PII_FIELDS & set(public_schema.get("properties", {}))
    if leaked_pii:
        raise ValueError(f"PublicServiceRequest exposes PII fields: {sorted(leaked_pii)}")
    _check_status_map(spec, worktask_statuses)


class Open311SpecTests(unittest.TestCase):
    def setUp(self) -> None:
        self.spec = json.loads(DEFAULT_SPEC_PATH.read_text(encoding="utf-8"))

    def test_checked_in_spec_matches_worktask_and_open311_rules(self) -> None:
        validate_spec(self.spec)

    def test_rejects_missing_xml_media_type(self) -> None:
        broken = copy.deepcopy(self.spec)
        del broken["paths"]["/discovery"]["get"]["responses"]["200"]["content"]["application/xml"]
        with self.assertRaisesRegex(ValueError, "application/xml"):
            validate_spec(broken)

    def test_rejects_missing_no_store_header_on_post(self) -> None:
        broken = copy.deepcopy(self.spec)
        del broken["paths"]["/requests.{format}"]["post"]["responses"]["200"]["headers"]["Cache-Control"]
        with self.assertRaisesRegex(ValueError, "private, no-store"):
            validate_spec(broken)

    def test_rejects_optional_post_or_missing_token_no_store_header(self) -> None:
        opt_post = copy.deepcopy(self.spec)
        opt_post["paths"]["/requests.{format}"]["post"]["responses"]["200"]["headers"]["Cache-Control"]["required"] = False
        with self.assertRaisesRegex(ValueError, "private, no-store"):
            validate_spec(opt_post)
        no_tok = copy.deepcopy(self.spec)
        del no_tok["paths"]["/tokens/{token}.{format}"]["get"]["responses"]["200"]["headers"]["Cache-Control"]
        with self.assertRaisesRegex(ValueError, "GET /tokens"):
            validate_spec(no_tok)

    def test_rejects_pii_in_public_request_schema(self) -> None:
        broken = copy.deepcopy(self.spec)
        broken["components"]["schemas"]["PublicServiceRequest"]["properties"]["email"] = {"type": "string"}
        with self.assertRaisesRegex(ValueError, "PII"):
            validate_spec(broken)

    def test_rejects_worktask_status_drift(self) -> None:
        broken = copy.deepcopy(self.spec)
        del broken["x-honua-worktask-status-map"]["cancelled"]
        with self.assertRaisesRegex(ValueError, "WorkTaskStatus"):
            validate_spec(broken)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--spec", type=Path, default=DEFAULT_SPEC_PATH)
    parser.add_argument("--test", action="store_true")
    args = parser.parse_args()

    if args.test:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(Open311SpecTests)
        result = unittest.TextTestRunner(verbosity=2).run(suite)
        return 0 if result.wasSuccessful() else 1

    try:
        spec = json.loads(args.spec.read_text(encoding="utf-8"))
        validate_spec(spec)
        print("OK: Open311 GeoReport v2 draft spec matches WorkTask and security invariants.")
        return 0
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
