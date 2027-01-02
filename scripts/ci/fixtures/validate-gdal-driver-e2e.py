#!/usr/bin/env python3
"""Verify .github/workflows/gdal-driver-e2e.yml reports real step outcomes in its evidence summary."""

from __future__ import annotations

import os
import subprocess
import tempfile
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github/workflows/gdal-driver-e2e.yml"


def check_summary_case(script: str, tmp: str, outcomes: tuple[str, str, str], expected: tuple[str, str, str]) -> None:
    o1, o2, o3 = outcomes
    e1, e2, e3 = expected
    run_env = {
        "PATH": os.environ["PATH"],
        "GDAL_IMAGE": "ghcr.io/osgeo/gdal:ubuntu-small-3.10.0",
        "GDAL_E2E_SEED_SOURCE": "tests/seed/client-compat-v1.sql",
        "GDAL_E2E_BASE_URL": "http://localhost:5000",
        "GDAL_E2E_OAPIF_PATH": "/ogc/features",
        "GDAL_E2E_COLLECTION_ID": "0",
        "OGRINFO_OUTCOME": o1,
        "OGR2OGR_OUTCOME": o2,
        "VALIDATE_GPKG_OUTCOME": o3,
    }
    subprocess.run(["bash", "-e", "-c", script], cwd=tmp, env=run_env, check=True)
    rendered = (Path(tmp) / "artifacts/test-results/gdal/summary.md").read_text(encoding="utf-8")
    for label in (e1, e2, e3):
        assert label in rendered, f"Expected {label!r} for {outcomes}:\n{rendered}"
    if outcomes != ("success", "success", "success"):
        assert "FAIL" in rendered or "SKIPPED" in rendered, rendered
        assert "listed the seeded collection" not in rendered, rendered
        assert "round-tripped the collection to GeoPackage with matching feature count" not in rendered, rendered


def main() -> int:
    wf = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    steps = {s.get("name"): s for s in wf["jobs"]["gdal-e2e"]["steps"] if s.get("name")}
    summary = steps["Write evidence summary"]
    env = summary.get("env") or {}
    for key in ("OGRINFO_OUTCOME", "OGR2OGR_OUTCOME", "VALIDATE_GPKG_OUTCOME"):
        assert key in env, f"Write evidence summary missing env.{key}"
        assert "steps." in str(env[key]) and ".outcome" in str(env[key]), (
            f"env.{key} must reference steps.<id>.outcome, got {env[key]!r}"
        )

    assert steps["Validate GeoPackage round-trip fidelity"].get("id"), (
        "Validate GeoPackage round-trip fidelity must have an id"
    )
    script = summary["run"].replace("${{ steps.source-count.outputs.count }}", "10")
    cases = [
        (("success", "success", "success"), ("PASS", "PASS", "PASS")),
        (("failure", "skipped", "skipped"), ("FAIL", "SKIPPED", "SKIPPED")),
        (("success", "failure", "skipped"), ("PASS", "FAIL", "SKIPPED")),
    ]
    with tempfile.TemporaryDirectory() as tmp:
        for outcomes, expected in cases:
            check_summary_case(script, tmp, outcomes, expected)

    print("gdal-driver-e2e summary outcome check ok.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
