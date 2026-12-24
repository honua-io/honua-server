#!/usr/bin/env python3
"""Reject offline, wrong-target, or unsuccessful MCP transport evidence."""

import argparse
import json
import re
from dataclasses import dataclass
from pathlib import Path


# (contract, target) pairs that do not run against the standalone read-only surface.
EXPECTED_SKIPPED_CONTRACTS = frozenset({
    ("list-pagination", "tools"),
    ("list-pagination", "resources"),
    ("auth-unauthenticated", "tools/call"),
    ("auth-unauthenticated", "resources/read"),
    ("mutating-round-trip", "honua_edit_features"),
    ("mutating-permission-denied", "honua_edit_features"),
    ("async-job-lifecycle", "honua_execute_plan"),
    ("query-pagination", "honua_query_features"),
    ("roster-parity", "tools/list"),
})


@dataclass(frozen=True)
class McpVerificationTarget:
    transport: str
    base_url: str
    sdk_source: str


def _verify_identity(report: dict, target: McpVerificationTarget) -> None:
    if target.transport not in {"rest", "grpc-web"} or not re.fullmatch(r"[0-9a-f]{40}", target.sdk_source):
        raise ValueError("Expected a supported transport and exact SDK source SHA")
    expected_surface = f"honua-mcp standalone → {target.base_url} (live public FeatureServer, no Honua surfaces)"
    protocol = report.get("protocol", {})
    provenance = report.get("provenance", {})
    expected = {
        "targetMode": "standalone",
        "backend": "live",
        "honuaTransport": target.transport,
        "surface": expected_surface,
    }
    if report.get("schemaVersion") != 2 or any(protocol.get(key) != value for key, value in expected.items()):
        raise ValueError("MCP report must identify this live SDK transport and server target")
    if provenance.get("suiteGitSha") != target.sdk_source or provenance.get("targetUrl") != expected_surface:
        raise ValueError("MCP provenance must identify the selected SDK checkout and live server")


def _verify_summary(summary: dict) -> None:
    if summary.get("pass") is not True or any(
        summary.get(key) != 0 for key in ("failures", "contractsFailed", "contractsBlocked")
    ):
        raise ValueError("MCP certification failed or has blocked contracts")
    for key in ("toolsDiscovered", "toolsRoundTripped", "contractsChecked", "contractsPassed"):
        if type(summary.get(key)) is not int or summary[key] <= 0:
            raise ValueError(f"MCP report has no actual {key} evidence")
    if summary["contractsPassed"] != summary["contractsChecked"]:
        raise ValueError("MCP checked contracts must all pass; skipped contracts are counted separately")


def _verify_contracts(report: dict) -> None:
    contracts = report.get("contracts")
    if not isinstance(contracts, list) or not all(isinstance(entry, dict) for entry in contracts):
        raise ValueError("MCP report must list its contracts")
    if any(entry.get("status") not in ("passed", "skipped") for entry in contracts):
        raise ValueError("MCP report must list every contract as passed or skipped")
    skipped = [(entry.get("contract"), entry.get("target")) for entry in contracts if entry["status"] == "skipped"]
    summary = report["summary"]
    if (summary["contractsPassed"], summary.get("contractsSkipped")) != (len(contracts) - len(skipped), len(skipped)):
        raise ValueError("MCP report summary must count the passed and skipped contracts it lists")
    unexpected = [pair for pair in skipped if pair not in EXPECTED_SKIPPED_CONTRACTS]
    if unexpected or len(set(skipped)) != len(skipped):
        raise ValueError(f"MCP report skipped unexpected or repeated contracts: {unexpected or skipped}")


def verify(report: dict, target: McpVerificationTarget) -> None:
    _verify_identity(report, target)
    _verify_summary(report.get("summary", {}))
    _verify_contracts(report)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--transport", required=True, choices=["rest", "grpc-web"])
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--sdk-source", required=True)
    args = parser.parse_args()
    target = McpVerificationTarget(
        transport=args.transport,
        base_url=args.base_url,
        sdk_source=args.sdk_source,
    )
    verify(json.loads(args.report.read_text()), target)
    print(f"Verified live {args.transport} MCP certification at SDK {args.sdk_source}")


if __name__ == "__main__":
    main()
