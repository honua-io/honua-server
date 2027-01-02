#!/usr/bin/env python3
"""Write cite.json, the CITE Evidence Report's receipt for one run.

The receipt names what was tested and what came out of it: the server image
(the immutable candidate digest, or the local image id of a source build), the
tested container architecture, the source sha, the run's own verdict (the
outcome of its 'Fail on conformance issues' step plus arm64 coverage when
running against a candidate image), and each suite's counts and documented
scope limitations from conformance-summary.json.
The status page's freshness is recorded beside the verdict, never inside it: a
run whose suites all pass is a passing run even when docs/cite-status.md is
waiting for its refresh pull request.

Usage:
  cite-receipt.py --summary PATH --output PATH --source-sha SHA --run-url URL
      (--image REF@sha256:DIGEST | --image-id sha256:ID) --architecture ARCH
      [--candidate] --verdict-outcome OUTCOME --status-page-fresh true|false
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

CONTRACT = "honua.cite-receipt/v1"
SUITE_FIELDS = ("name", "status", "totalTests", "passed", "failed", "skipped", "cantTell")
CANDIDATE_REQUIRED_ARCHITECTURE = "arm64"
ARCHITECTURE_ALIASES = {
    "amd64": "amd64",
    "x86_64": "amd64",
    "x64": "amd64",
    "arm64": "arm64",
    "aarch64": "arm64",
}
SUITE_SCOPE_LIMITATIONS: dict[str, dict[str, Any]] = {
    "WCS 2.0": {
        "profile": "core",
        "scope": "core-only",
        "excludedExtensions": [
            "xml-post-soap",
            "gml-coverage-output",
            "wcps-processing",
            "scaling",
            "interpolation",
            "range-subsetting",
            "crs-extension-beyond-native",
            "eo-wcs",
        ],
        "source": "docker/cite/shared/scripts/execute-wcs20-tests.sh",
    },
}


def normalize_architecture(value: str) -> str:
    normalized = ARCHITECTURE_ALIASES.get(value.strip().lower())
    if not normalized:
        raise ValueError(f"--architecture must be amd64 or arm64 (got {value!r})")
    return normalized


def _suite_entry(suite: dict[str, Any]) -> dict[str, Any]:
    entry = {field: suite.get(field) for field in SUITE_FIELDS}
    scope = SUITE_SCOPE_LIMITATIONS.get(str(entry.get("name") or ""))
    if scope:
        entry["scope"] = scope
    return entry


def receipt(summary: dict[str, Any] | None, run_facts: dict[str, Any]) -> dict[str, Any]:
    """run_facts names the image, architecture, source and run, its verdict, and statusPageFresh beside it."""
    suites = [_suite_entry(suite) for suite in (summary or {}).get("suites", [])]
    totals = {key: sum(suite.get(key) or 0 for suite in suites)
              for key in ("totalTests", "passed", "failed", "skipped", "cantTell")}
    limitations = {
        entry["name"]: entry["scope"]
        for entry in suites
        if "scope" in entry
    }
    document: dict[str, Any] = {
        "contract": CONTRACT,
        **run_facts,
        "totals": {"suites": len(suites), **totals},
        "suites": suites,
    }
    if limitations:
        document["suiteScopeLimitations"] = limitations
    return document


def image_identity(image: str, image_id: str) -> dict[str, str]:
    if image:
        reference, separator, digest = image.partition("@")
        if not separator or not digest.startswith("sha256:"):
            raise ValueError("--image must be an immutable reference: name@sha256:digest")
        return {"image": reference, "imageDigest": digest}
    if not image_id.startswith("sha256:"):
        raise ValueError("--image-id must be the local image id (sha256:...) of a source build")
    return {"image": "source-build", "imageId": image_id}


def build_run_facts(args: argparse.Namespace) -> dict[str, Any]:
    architecture = normalize_architecture(args.architecture)
    candidate_mode = bool(args.candidate or args.image)
    arm64_covered = not candidate_mode or architecture == CANDIDATE_REQUIRED_ARCHITECTURE
    verdict = "passed" if args.verdict_outcome == "success" and arm64_covered else "failed"
    facts: dict[str, Any] = {
        **image_identity(args.image, args.image_id),
        "architecture": architecture,
        "candidateMode": candidate_mode,
        "sourceSha": args.source_sha,
        "runUrl": args.run_url,
        "verdict": verdict,
        "statusPageFresh": args.status_page_fresh == "true",
    }
    if candidate_mode:
        facts["requiredArchitectures"] = [CANDIDATE_REQUIRED_ARCHITECTURE]
    if not arm64_covered:
        facts["verdictReason"] = f"candidate CITE receipt requires {CANDIDATE_REQUIRED_ARCHITECTURE} coverage"
    return facts


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--summary", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--source-sha", required=True)
    parser.add_argument("--run-url", required=True)
    parser.add_argument("--image", default="")
    parser.add_argument("--image-id", default="")
    parser.add_argument("--architecture", required=True, help="tested container architecture (amd64 or arm64)")
    parser.add_argument("--candidate", action="store_true", help="enforce release-candidate arm64 coverage")
    parser.add_argument("--verdict-outcome", required=True, help="outcome of the workflow's verdict step")
    parser.add_argument("--status-page-fresh", choices=("true", "false"), required=True)
    args = parser.parse_args(argv)
    try:
        run_facts = build_run_facts(args)
    except ValueError as error:
        parser.error(str(error))
    summary_path = Path(args.summary)
    summary = json.loads(summary_path.read_text(encoding="utf-8")) if summary_path.is_file() else None
    document = receipt(summary, run_facts)
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    totals = document["totals"]
    print(f"cite.json: {document['verdict']} ({document['architecture']}), "
          f"{totals['passed']}/{totals['totalTests']} across {totals['suites']} suites; "
          f"status page fresh: {args.status_page_fresh}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
