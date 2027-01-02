#!/usr/bin/env python3
"""Unit tests for scripts/ci/scan-sbom-advisories.py."""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock


def _load_converter():
    path = Path(__file__).with_name("scan-sbom-advisories.py")
    spec = importlib.util.spec_from_file_location("scan_sbom_advisories", path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Unable to load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


conv = _load_converter()


def _write_json(path: str, payload: object) -> str:
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(payload, fh)
    return path


class ReleaseRangeTests(unittest.TestCase):
    def test_release_version_defaults_to_exact_normalized_version(self) -> None:
        self.assertEqual("=2026.1.0", conv.resolve_affected_range(None, "2026.1"))
        self.assertEqual("=2026.1.0-rc.2", conv.resolve_affected_range(None, "2026.1-rc.2"))
        self.assertEqual("=2026.1.3", conv.resolve_affected_range(None, "2026.1.3"))

    def test_explicit_range_normalizes_and_rejects_malformed_tokens(self) -> None:
        self.assertEqual(
            ">=2026.1.0 <2026.2.0-rc.1",
            conv.resolve_affected_range(">=2026.1 <2026.2-rc.1", "2026.1-rc.2"),
        )
        self.assertEqual("2026.1.0-rc.2", conv.normalize_semver("2026.1-rc.2"))
        for bad_range, bad_ver in (
            (None, "2026"),
            ("<=bad", None),
            ("==2026.1.0", None),
            ("<=2026.1..2", None),
        ):
            with self.subTest(bad_range=bad_range, bad_ver=bad_ver), self.assertRaises(ValueError):
                conv.resolve_affected_range(bad_range, bad_ver)


class DigestScopingTests(unittest.TestCase):
    def test_explicit_scanned_digest_excludes_lock_digests(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lock_path = _write_json(
                os.path.join(tmp, "platform-lock.json"),
                {"components": {conv.DEFAULT_COMPONENT: {"artifacts": [{"digest": "sha256:bbbb2222"}]}}},
            )
            self.assertEqual(
                ("sha256:aaaa1111",),
                conv.collect_digests(["ghcr.io/honua-io/honua-server@sha256:aaaa1111"], lock_path),
            )
            self.assertEqual(("sha256:bbbb2222",), conv.collect_digests([], lock_path))


class AdvisoryConversionTests(unittest.TestCase):
    def test_vex_suppression_kev_escalation_markdown_and_dry_run(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            trivy_path = _write_json(os.path.join(tmp, "sbom.trivy.json"), {"Results": [{"Vulnerabilities": [
                {"VulnerabilityID": "CVE-2026-99991", "Severity": "CRITICAL", "PkgName": "openssl",
                 "InstalledVersion": "3.1.0", "FixedVersion": "3.1.5", "Title": "Critical TLS parser overflow"},
                {"VulnerabilityID": "CVE-2026-88888", "Severity": "HIGH", "PkgName": "libicu74",
                 "InstalledVersion": "74.2-1ubuntu3.1",
                 "PkgIdentifier": {"PURL": "pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1"}},
                {"VulnerabilityID": "CVE-2026-77777", "Severity": "MEDIUM", "PkgName": "zlib",
                 "InstalledVersion": "1.2.13"},
                {"VulnerabilityID": "CVE-2026-11111", "Severity": "LOW", "PkgName": "minor-pkg"},
            ]}]})
            vex_path = _write_json(os.path.join(tmp, "vex.json"), {"statements": [{
                "vulnerability": {"name": "CVE-2026-88888"},
                "products": [{"@id": "pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1"}],
                "status": "not_affected", "justification": "vulnerable_code_not_present",
            }]})
            kev_path = _write_json(os.path.join(tmp, "kev.json"), {"vulnerabilities": [{"cveID": "CVE-2026-77777"}]})
            scope = conv.ReleaseScope(
                component=conv.DEFAULT_COMPONENT,
                digests=("sha256:aaaa1111",),
                affected_range=conv.resolve_affected_range(">=2026.1 <2026.1.4", None),
                fixed_version=conv.normalize_semver("2026.1.4"),
                fixed_digest="sha256:cccc3333",
            )
            policy = conv.ScanPolicy(conv.load_vex_index(vex_path), conv.load_kev_cves(kev_path), scope)
            advisories = conv.build_advisories([trivy_path], policy)
            self.assertEqual(2, len(advisories))
            kev_adv, crit_adv = advisories[0], advisories[1]
            self.assertEqual(("CVE-2026-77777", True, "critical"), (kev_adv["cveId"], kev_adv["cisaKev"], kev_adv["severity"]))
            self.assertEqual(["sha256:aaaa1111"], crit_adv["affectedDigests"])
            self.assertEqual(">=2026.1.0 <2026.1.4", crit_adv["affectedVersionRange"])
            self.assertEqual(("2026.1.4", "sha256:cccc3333"), (crit_adv["fixedVersion"], crit_adv["fixedDigest"]))
            md = conv.render_markdown(advisories)
            self.assertIn("CVE-2026-99991", md)
            self.assertNotIn("CVE-2026-88888", md)
            self.assertIn("| YES |", md)
            self.assertIsNone(conv.resolve_dispatch_target(conv.build_arg_parser().parse_args(["--dispatch", "--dry-run"])))

    def test_dedup_preserves_highest_severity_and_kev_regardless_of_order(self) -> None:
        high_plain = {"VulnerabilityID": "CVE-2026-55555", "Severity": "HIGH", "PkgName": "pkg-a",
                      "InstalledVersion": "1.0", "EpssScore": 0.85}
        crit_plain = {"VulnerabilityID": "CVE-2026-55555", "Severity": "CRITICAL", "PkgName": "pkg-b",
                      "InstalledVersion": "2.0", "EpssScore": 0.25}
        high_kev = {"VulnerabilityID": "CVE-2026-55555", "Severity": "HIGH", "PkgName": "pkg-c",
                    "InstalledVersion": "3.0", "CisaKev": True}
        scope = conv.ReleaseScope(component=conv.DEFAULT_COMPONENT, digests=("sha256:aaaa1111",))
        policy = conv.ScanPolicy({}, frozenset(), scope)
        with tempfile.TemporaryDirectory() as tmp:
            p1 = _write_json(os.path.join(tmp, "a.trivy.json"), {"Results": [{"Vulnerabilities": [high_plain, crit_plain]}]})
            adv1 = conv.build_advisories([p1], policy)[0]
            self.assertEqual(("critical", False, True, 0.85), (adv1["severity"], adv1["cisaKev"], adv1["embargoed"], adv1["epssScore"]))
            p2 = _write_json(os.path.join(tmp, "b.trivy.json"), {"Results": [{"Vulnerabilities": [crit_plain, high_kev]}]})
            adv2 = conv.build_advisories([p2], policy)[0]
            self.assertEqual(("critical", True, True), (adv2["severity"], adv2["cisaKev"], adv2["embargoed"]))
            self.assertIn("Listed in CISA KEV.", adv2["summary"])
            p3 = _write_json(os.path.join(tmp, "c.trivy.json"), {"Results": [{"Vulnerabilities": [high_kev, crit_plain]}]})
            adv3 = conv.build_advisories([p3], policy)[0]
            self.assertEqual(("critical", True, True), (adv3["severity"], adv3["cisaKev"], adv3["embargoed"]))
            self.assertIn("Listed in CISA KEV.", adv3["summary"])

    def test_retained_ai_and_geoprocessing_modules_are_never_suppressed_as_not_affected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            trivy_path = _write_json(os.path.join(tmp, "retained.trivy.json"), {"Results": [{"Vulnerabilities": [
                {"VulnerabilityID": "CVE-2026-81001", "Severity": "HIGH", "PkgName": "Honua.Ai",
                 "InstalledVersion": "1.0.0", "FixedVersion": "1.0.1",
                 "PkgIdentifier": {"PURL": "pkg:nuget/Honua.Ai@1.0.0"}},
                {"VulnerabilityID": "CVE-2026-81002", "Severity": "CRITICAL", "PkgName": "Honua.Geoprocessing",
                 "InstalledVersion": "1.0.0", "FixedVersion": "1.0.1",
                 "PkgIdentifier": {"PURL": "pkg:nuget/Honua.Geoprocessing@1.0.0"}},
            ]}]})
            vex_path = _write_json(os.path.join(tmp, "vex.json"), {"statements": [
                {"vulnerability": {"name": "CVE-2026-81001"}, "products": [{"@id": "pkg:nuget/Honua.Ai@1.0.0"}],
                 "status": "not_affected", "justification": "component_not_present"},
                {"vulnerability": {"name": "CVE-2026-81002"}, "products": [{"@id": "pkg:nuget/Honua.Geoprocessing@1.0.0"}],
                 "status": "not_affected", "justification": "component_not_present"},
            ]})
            scope = conv.ReleaseScope(component=conv.DEFAULT_COMPONENT, digests=("sha256:aaaa1111",))
            policy = conv.ScanPolicy(conv.load_vex_index(vex_path), frozenset(), scope)
            advisories = conv.build_advisories([trivy_path], policy)
            self.assertEqual(["CVE-2026-81002", "CVE-2026-81001"], [a["cveId"] for a in advisories])
            self.assertTrue(all(a["vexStatus"] == "affected" for a in advisories))

    def test_a_run_without_a_report_says_nothing_was_scanned(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            summary = Path(tmp) / "summary.md"
            command = ["--trivy-dir", tmp, "--summary-md", str(summary)]
            self.assertEqual(1, conv.main(command))
            self.assertIn("Nothing was scanned", summary.read_text(encoding="utf-8"))
            _write_json(os.path.join(tmp, "clean.trivy.json"), {"Results": []})
            self.assertEqual(0, conv.main(command))
            self.assertIn("No actionable HIGH/CRITICAL", summary.read_text(encoding="utf-8"))

    def test_dispatch_error_omits_advisory_detail(self) -> None:
        advisory = {
            "advisoryId": "ADV-SECRET-2026-1234",
            "cveId": "CVE-2026-1234",
            "component": "honua-server",
        }
        target = conv.DispatchTarget(url="https://support.example/api/v1/security/advisories", operator_key="token")
        response = mock.MagicMock(status=204)
        response.__enter__.return_value = response
        with mock.patch("urllib.request.urlopen", return_value=response):
            with self.assertRaises(RuntimeError) as ctx:
                conv.post_advisories([advisory], target)
        self.assertIn("204", str(ctx.exception))
        for sensitive in ("ADV-SECRET-2026-1234", "CVE-2026-1234"):
            self.assertNotIn(sensitive, str(ctx.exception))


if __name__ == "__main__":
    unittest.main()
