#!/usr/bin/env python3
"""Reject offline, wrong-target, or unsuccessful MCP transport evidence."""

import argparse
import json
import re
from dataclasses import dataclass
from pathlib import Path


DEFAULT_MAX_CONTRACTS_SKIPPED = 8


@dataclass(frozen=True)
class McpVerificationTarget:
    transport: str
    base_url: str
    sdk_source: str
    max_skipped: int = DEFAULT_MAX_CONTRACTS_SKIPPED


def _verify_identity(report: dict, target: McpVerificationTarget) -> None:
    if target.max_skipped < 0:
        raise ValueError("max_skipped must be non-negative")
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


def _verify_summary(summary: dict, max_skipped: int) -> None:
    if summary.get("pass") is not True or any(
        summary.get(key) != 0 for key in ("failures", "contractsFailed", "contractsBlocked")
    ):
        raise ValueError("MCP certification failed or has blocked contracts")
    for key in ("toolsDiscovered", "toolsRoundTripped", "contractsChecked", "contractsPassed"):
        if type(summary.get(key)) is not int or summary[key] <= 0:
            raise ValueError(f"MCP report has no actual {key} evidence")
    if summary["contractsPassed"] != summary["contractsChecked"]:
        raise ValueError("MCP checked contracts must all pass; skipped contracts are counted separately")
    skipped = summary.get("contractsSkipped", 0)
    if type(skipped) is not int or skipped < 0:
        raise ValueError("MCP report contractsSkipped must be a non-negative integer")
    if skipped > max_skipped:
        raise ValueError(
            f"MCP report skipped {skipped} contract(s), exceeding allowed bound (max {max_skipped})"
        )


def verify(report: dict, target: McpVerificationTarget) -> None:
    _verify_identity(report, target)
    _verify_summary(report.get("summary", {}), target.max_skipped)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--transport", required=True, choices=["rest", "grpc-web"])
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--sdk-source", required=True)
    parser.add_argument("--max-skipped", type=int, default=DEFAULT_MAX_CONTRACTS_SKIPPED)
    args = parser.parse_args()
    target = McpVerificationTarget(
        transport=args.transport,
        base_url=args.base_url,
        sdk_source=args.sdk_source,
        max_skipped=args.max_skipped,
    )
    verify(json.loads(args.report.read_text()), target)
    print(f"Verified live {args.transport} MCP certification at SDK {args.sdk_source}")


if __name__ == "__main__":
    main()
