# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Regression tests for the client-compat baseline comparator."""

from __future__ import annotations

import importlib.util
from pathlib import Path
import sys


SCRIPT = Path(__file__).parents[3] / "scripts" / "client-compat" / "diff-baselines.py"
SPEC = importlib.util.spec_from_file_location("diff_baselines", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
diff_baselines = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = diff_baselines
SPEC.loader.exec_module(diff_baselines)


def test_passing_status_does_not_hide_numeric_regressions():
    baseline = {"measured_count": 10, "measured_delta": 0.001}
    assert not diff_baselines.measurement_regression(baseline, dict(baseline))
    assert not diff_baselines.measurement_regression(baseline, {**baseline, "measured_delta": 0})
    for value in (9, 11, None, True, "10", float("nan"), float("inf")):
        assert diff_baselines.measurement_regression(baseline, {**baseline, "measured_count": value})
    for value in (0.002, -0.002, None, False, "0", float("nan"), float("inf")):
        assert diff_baselines.measurement_regression(baseline, {**baseline, "measured_delta": value})


def test_measurement_regression_reaches_strict_diff_classification():
    key = ("gdal", "exports")
    baseline = {key: {"results": [{"test_case_id": "export", "status": "pass", "measured_count": 2}]}}
    current = {key: {"results": [{"test_case_id": "export", "status": "pass", "measured_count": 1}]}}
    changes = diff_baselines.diff(baseline, current)
    assert len(changes) == 1 and changes[0].classification == "regression"
    assert "measured_count changed" in changes[0].notes


def test_delta_tolerance_is_explicit_finite_and_nonnegative():
    baseline = {"measured_delta": 0, "measured_delta_tolerance": 0.01}
    assert not diff_baselines.measurement_regression(baseline, {"measured_delta": -0.01})
    assert diff_baselines.measurement_regression(baseline, {"measured_delta": 0.011})
    for value in (-1, True, None, float("nan"), float("inf")):
        assert diff_baselines.measurement_regression(
            {**baseline, "measured_delta_tolerance": value}, {"measured_delta": 0})


def test_index_results_includes_lane_extensions() -> None:
    envelope = {
        "results": [{"test_case_id": "CERT-CONN-01", "status": "pass"}],
        "extensions": [{"test_case_id": "NB-OWS-WFS-100-01", "status": "fail"}],
    }

    indexed = diff_baselines.index_results(envelope)

    assert set(indexed) == {"CERT-CONN-01", "NB-OWS-WFS-100-01"}
    assert indexed["NB-OWS-WFS-100-01"]["status"] == "fail"


def test_exact_client_registry_stays_joined_to_documented_extensions():
    import fnmatch
    import json
    import re

    root = SCRIPT.parents[2]
    registry = json.loads((root / "docs/gis/data/client-certification-matrix.v1.json").read_text())
    declared = {row["id"] for row in registry["testCases"]}
    markdown = (root / "docs/gis/CROSS_CLIENT_CERTIFICATION_MATRIX.md").read_text()
    documented = set(re.findall(r"^\| ((?:CERT|JS|EL|DSK|CLI|BI|NB)-[A-Z0-9-]*\d) \|", markdown, re.M))
    assert declared == documented
    lane = next(row for row in registry["lanes"] if row["id"] == "js")
    automated = {case_id for case_id in declared if any(fnmatch.fnmatchcase(case_id, pattern) for pattern in lane["automated"])}
    assert "JS-EXT-OL-WFS-GETFEATURE-01" in automated


def test_allow_missing_baselines_enforces_current_evidence_and_failures():
    import json
    import subprocess
    import tempfile

    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        baselines = root / "baselines"
        current = root / "current"
        baselines.mkdir()
        current.mkdir()
        pairs = root / "expected-pairs.json"
        pairs.write_text(json.dumps({"expected_pairs": [{"client_lane": "gdal", "protocol": "wfs"}]}))
        gap = root / "gap.md"
        envelope = {
            "client_lane": "gdal",
            "protocol": "wfs",
            "results": [{"test_case_id": "CERT-CONN-01", "status": "pass"}],
        }
        (current / "gdal-wfs.cert.json").write_text(json.dumps(envelope))
        ok = subprocess.run(
            [sys.executable, str(SCRIPT), "--baselines", str(baselines), "--current", str(current),
             "--expected-pairs", str(pairs), "--gap-report", str(gap),
             "--allow-missing-baselines", "--strict"],
            capture_output=True, text=True, check=False,
        )
        assert ok.returncode == 0, ok.stderr

        envelope["results"][0]["status"] = "fail"
        (current / "gdal-wfs.cert.json").write_text(json.dumps(envelope))
        failed = subprocess.run(
            [sys.executable, str(SCRIPT), "--baselines", str(baselines), "--current", str(current),
             "--expected-pairs", str(pairs), "--gap-report", str(gap),
             "--allow-missing-baselines", "--strict"],
            capture_output=True, text=True, check=False,
        )
        assert failed.returncode == 1


def test_a_lane_that_skips_more_than_its_allowance_fails():
    import json
    import tempfile

    with tempfile.TemporaryDirectory() as directory:
        manifest = Path(directory) / "lanes.json"
        manifest.write_text(json.dumps({"lanes": {"gdal": {"client_lane": "cli", "skip_allowance": 1}}}))
        envelope = {"results": [{"test_case_id": "CERT-CONN-01", "status": "skip"},
                                {"test_case_id": "CERT-CONN-02", "status": "pass"}]}
        assert diff_baselines.skip_allowance_breaches({("cli", "wfs"): envelope}, manifest) == []

        envelope["results"][1]["status"] = "skip"
        assert diff_baselines.skip_allowance_breaches({("cli", "wfs"): envelope}, manifest) == [
            "cli: 2 skipped case(s), allowance 1"]
        assert diff_baselines.skip_allowance_breaches({("unlisted", "wfs"): envelope}, manifest) == [
            "unlisted: 2 skipped case(s), allowance 0"]


def _run_diff(root: Path, expected_pairs_path: Path, extra_args: list[str]) -> object:
    import json
    import subprocess

    baselines = root / "baselines"
    current = root / "current"
    baselines.mkdir(exist_ok=True)
    current.mkdir(exist_ok=True)
    envelope = {
        "client_lane": "gdal",
        "protocol": "wfs",
        "results": [{"test_case_id": "CERT-CONN-01", "status": "pass"}],
    }
    (baselines / "gdal-wfs.cert.json").write_text(json.dumps(envelope))
    (current / "gdal-wfs.cert.json").write_text(json.dumps(envelope))
    return subprocess.run(
        [
            sys.executable, str(SCRIPT),
            "--baselines", str(baselines),
            "--current", str(current),
            "--expected-pairs", str(expected_pairs_path),
            "--gap-report", str(root / "gap.md"),
            *extra_args,
        ],
        capture_output=True, text=True, check=False,
    )


def test_strict_mode_fails_on_missing_or_unreadable_expected_pairs_manifest():
    import tempfile

    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        missing = _run_diff(root, root / "does-not-exist.json", ["--strict"])
        assert missing.returncode != 0
        assert "::error::" in missing.stderr

        unreadable_dir = root / "not-a-file"
        unreadable_dir.mkdir()
        unreadable = _run_diff(root, unreadable_dir, ["--strict"])
        assert unreadable.returncode != 0
        assert "::error::" in unreadable.stderr


def test_strict_mode_fails_on_invalid_json_expected_pairs_manifest():
    import tempfile

    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        manifest = root / "expected-pairs.json"
        manifest.write_text("{not valid json")
        result = _run_diff(root, manifest, ["--strict"])
        assert result.returncode != 0
        assert "::error::" in result.stderr


def test_strict_mode_fails_on_malformed_expected_pairs_structure_or_entries():
    import json
    import tempfile

    bad_payloads = [
        [],
        {},
        {"expected_pairs": "not-a-list"},
        {"expected_pairs": ["not-an-object"]},
        {"expected_pairs": [{"client_lane": "gdal"}]},
        {"expected_pairs": [{"client_lane": "   ", "protocol": "wfs"}]},
        {"expected_pairs": [{"client_lane": 123, "protocol": "wfs"}]},
    ]
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        manifest = root / "expected-pairs.json"
        for payload in bad_payloads:
            manifest.write_text(json.dumps(payload))
            result = _run_diff(root, manifest, ["--strict"])
            assert result.returncode != 0, f"expected strict failure for payload {payload!r}"
            assert "::error::" in result.stderr


def test_non_strict_mode_tolerates_missing_or_invalid_expected_pairs_manifest():
    import json
    import tempfile

    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        missing = _run_diff(root, root / "does-not-exist.json", [])
        assert missing.returncode == 0, missing.stderr

        manifest = root / "expected-pairs.json"
        manifest.write_text("{not valid json")
        invalid = _run_diff(root, manifest, [])
        assert invalid.returncode == 0, invalid.stderr
        assert "::warning::" in invalid.stderr

        manifest.write_text(json.dumps({"expected_pairs": []}))
        empty_strict = _run_diff(root, manifest, ["--strict"])
        assert empty_strict.returncode == 0, empty_strict.stderr


if __name__ == "__main__":
    import unittest
    suite = unittest.TestSuite(unittest.FunctionTestCase(value) for name, value in list(globals().items())
                               if name.startswith("test_"))
    sys.exit(not unittest.TextTestRunner().run(suite).wasSuccessful())
