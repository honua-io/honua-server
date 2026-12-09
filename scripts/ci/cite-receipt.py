#!/usr/bin/env python3
"""Write cite.json, the CITE Evidence Report's receipt for one run.

The receipt names what was tested and what came out of it: the server image
(the immutable candidate digest, or the local image id of a source build), the
source sha, the run's own verdict (the outcome of its 'Fail on conformance
issues' step), and each suite's counts from conformance-summary.json.
The status page's freshness is recorded beside the verdict, never inside it: a
run whose suites all pass is a passing run even when docs/cite-status.md is
waiting for its refresh pull request.

Usage:
  cite-receipt.py --summary PATH --output PATH --source-sha SHA --run-url URL
      (--image REF@sha256:DIGEST | --image-id sha256:ID) --verdict-outcome OUTCOME
      --status-page-fresh true|false
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

CONTRACT = "honua.cite-receipt/v1"
SUITE_FIELDS = ("name", "status", "totalTests", "passed", "failed", "skipped", "cantTell")


def receipt(summary: dict[str, Any] | None, run_facts: dict[str, Any]) -> dict[str, Any]:
    """run_facts names the image, source and run, its verdict, and statusPageFresh beside it."""
    suites = [{field: suite.get(field) for field in SUITE_FIELDS} for suite in (summary or {}).get("suites", [])]
    totals = {key: sum(suite.get(key) or 0 for suite in suites)
              for key in ("totalTests", "passed", "failed", "skipped", "cantTell")}
    return {
        "contract": CONTRACT,
        **run_facts,
        "totals": {"suites": len(suites), **totals},
        "suites": suites,
    }


def image_identity(image: str, image_id: str) -> dict[str, str]:
    if image:
        reference, separator, digest = image.partition("@")
        if not separator or not digest.startswith("sha256:"):
            raise ValueError("--image must be an immutable reference: name@sha256:digest")
        return {"image": reference, "imageDigest": digest}
    if not image_id.startswith("sha256:"):
        raise ValueError("--image-id must be the local image id (sha256:...) of a source build")
    return {"image": "source-build", "imageId": image_id}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--summary", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--source-sha", required=True)
    parser.add_argument("--run-url", required=True)
    parser.add_argument("--image", default="")
    parser.add_argument("--image-id", default="")
    parser.add_argument("--verdict-outcome", required=True, help="outcome of the workflow's verdict step")
    parser.add_argument("--status-page-fresh", choices=("true", "false"), required=True)
    args = parser.parse_args(argv)
    try:
        run_facts = {**image_identity(args.image, args.image_id), "sourceSha": args.source_sha, "runUrl": args.run_url,
                     "verdict": "passed" if args.verdict_outcome == "success" else "failed",
                     "statusPageFresh": args.status_page_fresh == "true"}
    except ValueError as error:
        parser.error(str(error))
    summary_path = Path(args.summary)
    summary = json.loads(summary_path.read_text(encoding="utf-8")) if summary_path.is_file() else None
    document = receipt(summary, run_facts)
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    totals = document["totals"]
    print(f"cite.json: {document['verdict']}, {totals['passed']}/{totals['totalTests']} across {totals['suites']} suites; "
          f"status page fresh: {args.status_page_fresh}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
