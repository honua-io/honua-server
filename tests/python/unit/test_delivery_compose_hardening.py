#!/usr/bin/env python3
"""Regression checks for delivery scripts, workflows, compose configs, and runtime helpers."""

from __future__ import annotations

import asyncio
import importlib.util
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import yaml


ROOT = Path(__file__).resolve().parents[3]


def load_module(name: str, rel_path: str):
    import sys

    spec = importlib.util.spec_from_file_location(name, ROOT / rel_path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def load_yaml(rel_path: str) -> dict:
    return yaml.safe_load((ROOT / rel_path).read_text(encoding="utf-8"))


class DeliveryComposeHardeningTests(unittest.TestCase):
    def test_collect_evidence_requires_non_empty_server_gates_and_evidence(self) -> None:
        script = ROOT / "scripts/release/collect-evidence.sh"
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            out = base / "out.json"
            empty_reg = base / "empty-reg.json"
            empty_reg.write_text(json.dumps({"integration": [], "sdk": [], "repositoryLanes": []}), encoding="utf-8")
            res = subprocess.run([str(script), "--registry", str(empty_reg), "--output", str(out)], capture_output=True, text=True)
            self.assertEqual(res.returncode, 0, res.stderr)
            criteria = {c["id"]: c["conclusion"] for c in json.loads(out.read_text(encoding="utf-8"))["releaseLaneCriteria"]}
            self.assertEqual(criteria["release-candidate-image-compatibility"], "missing")
            self.assertEqual(criteria["release-evidence-pack"], "missing")

            missing_reg = base / "missing-reg.json"
            missing_reg.write_text(
                json.dumps(
                    {
                        "integration": [{"id": "server-core", "name": "Core", "owningRepo": "honua-server", "requirement": "Core"}],
                        "sdk": [{"id": "sdk-py", "name": "Py", "owningRepo": "honua-sdk-python", "requirement": "SDK"}],
                        "repositoryLanes": [],
                    }
                ),
                encoding="utf-8",
            )
            int_ok = base / "int.ndjson"
            int_ok.write_text(json.dumps({"id": "server-core", "conclusion": "success"}) + "\n", encoding="utf-8")
            res = subprocess.run(
                [str(script), "--registry", str(missing_reg), "--integration", str(int_ok), "--output", str(out)],
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            criteria = {c["id"]: c["conclusion"] for c in json.loads(out.read_text(encoding="utf-8"))["releaseLaneCriteria"]}
            self.assertEqual(criteria["release-evidence-pack"], "missing")

            sdk_ok = base / "sdk.ndjson"
            sdk_ok.write_text(json.dumps({"id": "sdk-py", "conclusion": "success"}) + "\n", encoding="utf-8")
            res = subprocess.run(
                [
                    str(script),
                    "--registry",
                    str(missing_reg),
                    "--integration",
                    str(int_ok),
                    "--sdk",
                    str(sdk_ok),
                    "--output",
                    str(out),
                ],
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            criteria = {c["id"]: c["conclusion"] for c in json.loads(out.read_text(encoding="utf-8"))["releaseLaneCriteria"]}
            self.assertEqual(criteria["release-evidence-pack"], "success")

    def test_build_release_manifest_rejects_test_off_trunk_tags(self) -> None:
        script = ROOT / "scripts/release/build-release-manifest.sh"
        with tempfile.TemporaryDirectory() as tmp:
            ev = Path(tmp) / "ev.json"
            ev.write_text("{}", encoding="utf-8")
            res = subprocess.run(
                [
                    str(script),
                    "--evidence",
                    str(ev),
                    "--release-id",
                    "test-rc",
                    "--channel",
                    "rc",
                    "--image-repository",
                    "ghcr.io/honua-io/honua-server",
                    "--image-tag",
                    "test-off-trunk-abc1234",
                    "--image-digest",
                    "sha256:" + "a" * 64,
                    "--observed-at",
                    "2026-12-22T00:00:00Z",
                    "--output",
                    str(Path(tmp) / "manifest.json"),
                ],
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("test-off-trunk", res.stderr)

    @unittest.skipUnless(shutil.which("gcc"), "gcc required")
    def test_secret_entrypoint_strips_crlf_and_quotes_password(self) -> None:
        src = ROOT / "docker/runtime/secret-entrypoint.c"
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            binary = tmp_path / "secret-entrypoint"
            subprocess.run(["gcc", "-Wall", "-Wextra", "-O2", "-o", str(binary), str(src)], check=True)
            pw_file = tmp_path / "pw"
            pw_file.write_bytes(b"p@ss;word'with=eq\r\n")
            secret_file = tmp_path / "secret"
            secret_file.write_bytes(b"hello-world\r\n")
            env = {
                "PATH": os.environ["PATH"],
                "ConnectionStrings__DefaultConnection": "Host=db;Username=u",
                "HONUA_DATABASE_PASSWORD_FILE": str(pw_file),
                "HONUA_SECRET_FILE__MY_KEY": str(secret_file),
            }
            res = subprocess.run(
                [str(binary), "python3", "-c", "import json, os; print(json.dumps({'conn': os.environ['ConnectionStrings__DefaultConnection'], 'key': os.environ['MY_KEY']}))"],
                env=env,
                capture_output=True,
                text=True,
                check=True,
            )
            data = json.loads(res.stdout)
            self.assertEqual(data["key"], "hello-world")
            self.assertEqual(data["conn"], "Host=db;Username=u;Password='p@ss;word''with=eq'")

    def test_dockerfile_lambda_aot_checks_trim_warnings(self) -> None:
        text = (ROOT / "docker/Dockerfile.lambda.aot").read_text(encoding="utf-8")
        self.assertIn(
            "sh scripts/docker/check-aot-package-trim-warnings.sh /tmp/aot-publish.log "
            "src/Honua.Server/aot-package-trim-warning-allowlist.txt",
            text,
        )

    def test_soak_compose_omits_redundant_aspnetcore_urls(self) -> None:
        compose = load_yaml("docker/compose/docker-compose.soak.yml")
        self.assertNotIn("ASPNETCORE_URLS", compose["services"]["honua"]["environment"])

    def test_scale_test_compose_and_prometheus_scrape_auth(self) -> None:
        compose = load_yaml("docker/scale-test/compose.yml")
        for service in ("honua", "honua_canary"):
            self.assertNotIn("HONUA_INSTANCE_ID", compose["services"][service]["environment"])
        volumes = compose["services"]["prometheus"]["volumes"]
        self.assertTrue(any("/etc/prometheus/secrets/honua-scrape-key:ro" in v for v in volumes))

        prom = load_yaml("docker/scale-test/prometheus/scale-test.yml")
        honua_job = next(j for j in prom["scrape_configs"] if j["job_name"] == "honua")
        self.assertEqual(
            honua_job["http_headers"]["X-API-Key"]["files"],
            ["/etc/prometheus/secrets/honua-scrape-key"],
        )

    def test_auto_merge_ready_paginates_guards_title_and_checks_startup_failure(self) -> None:
        wf = load_yaml(".github/workflows/auto-merge-ready.yml")
        steps = wf["jobs"]["enable"]["steps"]
        trunk_step = next(s for s in steps if s.get("id") == "trunk")
        enable_step = next(s for s in steps if s.get("name") == "Enable auto-merge for the live pull request")
        self.assertIn("'startup_failure'", trunk_step["with"]["script"])
        self.assertIn("(run.display_title || '').startsWith(prefix)", trunk_step["with"]["script"])
        self.assertIn("per_page: 100, page", trunk_step["with"]["script"])
        self.assertIn("'startup_failure'", enable_step["with"]["script"])

    def test_runner_label_lint_cancels_pull_request_target(self) -> None:
        wf = load_yaml(".github/workflows/runner-label-lint.yml")
        self.assertEqual(
            wf["concurrency"]["cancel-in-progress"],
            "${{ github.event_name == 'pull_request_target' }}",
        )

    def test_trunk_signal_watchdog_includes_ci_routed_and_paginates(self) -> None:
        wf = load_yaml(".github/workflows/trunk-signal-watchdog.yml")
        steps = wf["jobs"]["watch"]["steps"]
        check_step = steps[0]["with"]["script"]
        alarm_step = steps[1]["with"]["script"]
        self.assertIn("per_page: 100, page", check_step)
        self.assertIn("['CI full', 'CI routed ']", alarm_step)
        self.assertIn("per_page: 100, page", alarm_step)
        self.assertNotRegex(alarm_step, r"per_page:\s*10\b")

    def test_install_images_attests_before_publishing_tags(self) -> None:
        wf = load_yaml(".github/workflows/install-images.yml")
        job = next(
            j
            for j in wf["jobs"].values()
            if any(s.get("name") == "Publish tags from the scanned digest" for s in j.get("steps", []))
        )
        names = [s.get("name") for s in job["steps"]]
        self.assertLess(
            names.index("Attest the image index"),
            names.index("Publish tags from the scanned digest"),
        )

    def test_immutable_container_tags_skips_attestation_manifests(self) -> None:
        mod = load_module("immutable_container_tags", "scripts/ci/immutable-container-tags.py")
        payload = {
            "linux/amd64": {"config": {"Labels": {mod.VERSION_LABEL: "2026.1.0-rc.2"}}},
            "linux/arm64": {"config": {"Labels": {mod.VERSION_LABEL: "2026.1.0-rc.2"}}},
            "unknown/unknown": {"config": {"Labels": {}}},
            "manifests": [
                {
                    "platform": {"os": "unknown", "architecture": "unknown"},
                    "annotations": {"vnd.docker.reference.type": "attestation-manifest"},
                    "config": {"Labels": {}},
                }
            ],
        }
        with patch.object(mod.subprocess, "run") as run:
            run.return_value.stdout = json.dumps(payload)
            self.assertEqual(mod.image_labels("image@digest", mod.VERSION_LABEL), {"2026.1.0-rc.2"})

    def test_cross_server_consume_nightly_asserts_trx_executed(self) -> None:
        wf = load_yaml(".github/workflows/cross-server-consume-nightly.yml")
        steps = wf["jobs"]["consume"]["steps"]
        assert_step = next(s for s in steps if s.get("name") == "Assert cross-server consume tests executed")
        self.assertIn("scripts/ci/assert-trx-executed.py", assert_step["run"])
        self.assertIn("cross-server-consume.trx", assert_step["run"])

    def test_geotiff11_validates_candidate_identity_before_live_install(self) -> None:
        wf = load_yaml(".github/workflows/geotiff11-cite-nightly.yml")
        steps = wf["jobs"]["geotiff11-diagnostic"]["steps"]
        names = [s.get("name") for s in steps]
        self.assertLess(
            names.index("Validate candidate identity inputs"),
            names.index("Install Java 17, Maven, and libtiff-tools"),
        )
        validate_step = next(s for s in steps if s.get("name") == "Validate candidate identity inputs")
        self.assertIn("validate_candidate_identity", validate_step["run"])

    def test_import_fidelity_governance_checks_positive_and_rejection_messages(self) -> None:
        wf = load_yaml(".github/workflows/import-fidelity-scorecard-governance.yml")
        steps = wf["jobs"]["validate-import-fidelity-scorecard"]["steps"]
        by_name = {s.get("name"): s.get("run", "") for s in steps}
        self.assertIn(
            "No parity regressions detected against baseline.",
            by_name["Smoke test import-fidelity regression gate (baseline passes against itself)"],
        )
        self.assertIn(
            "Detected parity regressions against baseline:",
            by_name["Smoke test import-fidelity regression gate (regressed scorecard is rejected)"],
        )
        self.assertIn(
            "Performance-parity gate FAILED",
            by_name["Smoke test perf-parity gate (fail fixture must be rejected)"],
        )

    def test_client_receipt_verifier_validates_not_applicable_on_multitest_cell(self) -> None:
        test_mod = load_module("test_verify_receipts", "scripts/certification/test_verify_client_certification_receipts.py")
        req = test_mod.requirement(test_ids=["case-a"])
        # Unmapped common-core not_applicable rows (e.g. CERT-RNDR-*) are emitted by cert_envelope.py
        # and must not fail valid release receipts.
        with_unmapped_na = test_mod.envelope()
        with_unmapped_na["results"] = [
            {**with_unmapped_na["results"][0], "test_case_id": "case-a", "status": "pass"},
            {**with_unmapped_na["results"][0], "test_case_id": "CERT-RNDR-01", "status": "not_applicable"},
        ]
        verdict = test_mod.only_verdict([req], [("a.cert.json", with_unmapped_na)])
        self.assertEqual(verdict["result"], "pass")

        # A not_applicable result claiming a governed test_id must still pass revision validation.
        mismatched = test_mod.envelope()
        mismatched["fixture_revision"] = "other-fixture-revision"
        mismatched["results"] = [
            {**mismatched["results"][0], "test_case_id": "case-a", "status": "not_applicable"},
        ]
        verdict = test_mod.only_verdict([req], [("b.cert.json", mismatched)])
        self.assertEqual(verdict["result"], "fail")
        self.assertIn("revision-mismatch", test_mod.blocker_codes(verdict))

        # A not_applicable result claiming two governed rows must fail ambiguous-resolution.
        req_two = test_mod.requirement(operation="other-op", test_ids=["case-a"])
        ambiguous = test_mod.envelope()
        ambiguous["results"] = [
            {**ambiguous["results"][0], "test_case_id": "case-a", "status": "not_applicable"},
        ]
        verdicts = test_mod.module.verify_release(
            test_mod.requirements_document(req, req_two),
            [("c.cert.json", ambiguous)],
            test_mod.candidate(),
        )
        self.assertEqual(verdicts[0]["result"], "fail")
        self.assertIn("ambiguous-resolution", test_mod.blocker_codes(verdicts[0]))

    def test_mcp_live_certification_bounds_contracts_skipped(self) -> None:
        mod = load_module("verify_mcp", "scripts/certification/verify_mcp_live_certification.py")
        source = "a" * 40
        base_url = "http://localhost:5000"
        surface = f"honua-mcp standalone → {base_url} (live public FeatureServer, no Honua surfaces)"
        ok_report = {
            "schemaVersion": 2,
            "protocol": {"targetMode": "standalone", "backend": "live", "honuaTransport": "rest", "surface": surface},
            "provenance": {"suiteGitSha": source, "targetUrl": surface},
            "summary": {
                "pass": True,
                "failures": 0,
                "contractsFailed": 0,
                "contractsBlocked": 0,
                "contractsSkipped": 8,
                "toolsDiscovered": 10,
                "toolsRoundTripped": 8,
                "contractsChecked": 1,
                "contractsPassed": 1,
            },
        }
        mod.verify(ok_report, transport="rest", base_url=base_url, sdk_source=source)
        for bad_skip in (99, 9, -1, True, "2"):
            report = json.loads(json.dumps(ok_report))
            report["summary"]["contractsSkipped"] = bad_skip
            with self.subTest(bad_skip=bad_skip), self.assertRaises(ValueError):
                mod.verify(report, transport="rest", base_url=base_url, sdk_source=source)

    def test_post_apply_validation_invokes_platform_defaults(self) -> None:
        text = (ROOT / "scripts/cloud/run-cloud-post-apply-validation.sh").read_text(encoding="utf-8")
        self.assertIn("\napply_platform_capability_defaults\n", text)

    def test_wcs20_runner_wraps_compose_in_timeout(self) -> None:
        text = (ROOT / "scripts/conformance/cite/run-cite-wcs20-tests.sh").read_text(encoding="utf-8")
        self.assertIn('timeout "$CITE_TIMEOUT" $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" --profile test up', text)

    def test_cite_runners_restore_test_params_xml_and_avoid_unescaped_sed(self) -> None:
        for rel in ("scripts/conformance/cite/run-cite-tests.sh", "scripts/conformance/cite/run-cite-tiles-tests.sh"):
            text = (ROOT / rel).read_text(encoding="utf-8")
            self.assertNotIn("sed -i", text)
            self.assertIn("TEST_PARAMS_BACKUP", text)
            self.assertIn('backup_tmp="$(mktemp)"', text)
            self.assertIn("xml.sax.saxutils import escape", text)

    def test_package_quickstart_preserves_dotted_version_suffix(self) -> None:
        text = (ROOT / "scripts/docker/package_quickstart.py").read_text(encoding="utf-8")
        self.assertIn('args.output.parent / f"{args.output.name}.tar.gz"', text)
        self.assertNotIn("with_suffix('.tar.gz')", text)

    def test_drive_soak_recovery_drill_has_timeout(self) -> None:
        import sys
        import types

        stubs = {}
        for dep in ("httpx",):
            if dep not in sys.modules:
                stubs[dep] = types.ModuleType(dep)
                stubs[dep].AsyncClient = object
                sys.modules[dep] = stubs[dep]
        try:
            mod = load_module("drive_soak", "scripts/soak/drive_soak.py")
        finally:
            for dep in stubs:
                sys.modules.pop(dep, None)
        driver = object.__new__(mod.SoakDriver)
        driver.args = type(
            "Args",
            (),
            {"compose_file": "compose.yml", "compose_service": "honua", "recovery_timeout": 5},
        )()
        driver.base_url = "http://localhost:5000"
        with patch.object(
            mod.subprocess,
            "run",
            side_effect=subprocess.TimeoutExpired(cmd=["docker"], timeout=5),
        ) as run_mock:
            asyncio.run(driver.run_recovery_drill(None))
            self.assertEqual(run_mock.call_args.kwargs.get("timeout"), 5)
        self.assertEqual(driver.recovery["status"], "failed")
        self.assertIn("timed out", driver.recovery["reason"])


if __name__ == "__main__":
    unittest.main()
