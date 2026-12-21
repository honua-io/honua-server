#!/usr/bin/env python3
"""Exact nightly producer-run identity for the CNG conformance lane.

The identity rules live in scripts/certification/nightly_producer_run.py; this
binds them to the reviewed `cng-conformance.yml` workflow. Run as a script it
performs the same admission check, so the lane can refuse a malformed dispatch
before it spends forty minutes building and validating.
"""
from __future__ import annotations

import os
import sys
from collections.abc import Mapping
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "certification"))
import nightly_producer_run  # noqa: E402

REPOSITORY = nightly_producer_run.REPOSITORY
WORKFLOW = "cng-conformance.yml"
DISPATCH_ENV = "HONUA_NIGHTLY_DISPATCH_ID"
PRODUCER_RUN_FIELDS = nightly_producer_run.PRODUCER_RUN_FIELDS


def producer_run(dispatch_id: str | None, environ: Mapping[str, str] | None = None) -> dict | None:
    """Return the exact five-field producer run, or None when not nightly-dispatched."""
    return nightly_producer_run.producer_run(dispatch_id, WORKFLOW, environ)


def main() -> int:
    try:
        identity = producer_run(os.environ.get(DISPATCH_ENV, ""))
    except ValueError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    print("not nightly-dispatched; no producer_run" if identity is None
          else f"nightly producer_run: {identity}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
