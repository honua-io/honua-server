"""Unit tests for GeoTIFF 1.1 CITE config validation, evidence emission, and workflow policy."""

from __future__ import annotations

import copy
import hashlib
import http.server
import json
import os
import stat
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path

import yaml

REPO_ROOT = Path(__file__).resolve().parents[4]
GEOTIFF_DIR = REPO_ROOT / "scripts" / "conformance" / "geotiff"
CONFIG_PATH = GEOTIFF_DIR / "config.json"
EVALUATOR_PATH = GEOTIFF_DIR / "evaluate_geotiff11.py"
NIGHTLY_SCRIPT_PATH = GEOTIFF_DIR / "run-geotiff11-nightly.sh"
DOC_PATH = REPO_ROOT / "docs" / "reference" / "protocols" / "geotiff11-cite-applicability.md"
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "geotiff11-cite-nightly.yml"

sys.path.insert(0, str(GEOTIFF_DIR))
import evaluate_geotiff11 as mod  # noqa: E402

VALID_IMAGE = "ghcr.io/honua-io/honua-server@sha256:" + "a" * 64
VALID_SOURCE_SHA = "b" * 40
VALID_CUT_AT = "2026-12-20T02:00:00Z"


def _testng_xml(counts: tuple[int, int, int, int], extra_status: str | None = None) -> str:
    total, passed, failed, skipped = counts
    methods: list[str] = []
    for idx in range(passed):
        methods.append(f'<test-method name="pass_{idx}" status="PASS"/>')
    for idx in range(failed):
        methods.append(f'<test-method name="fail_{idx}" status="FAIL"/>')
    for idx in range(skipped):
        methods.append(f'<test-method name="skip_{idx}" status="SKIP"/>')
    if extra_status is not None:
        methods.append(f'<test-method name="other_0" status="{extra_status}"/>')
    body = "\n        ".join(methods)
    return (
        f'<testng-results total="{total}" passed="{passed}" failed="{failed}" skipped="{skipped}" ignored="0">\n'
        '  <suite name="geotiff11">\n'
        '    <test name="Core">\n'
        '      <class name="org.opengis.cite.geotiff11.CoreTests">\n'
        f"        {body}\n"
        "      </class>\n"
        "    </test>\n"
        "  </suite>\n"
        "</testng-results>\n"
    )


def _sha256_text(data: bytes) -> str:
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def _populate_results(root: Path, config: dict, xml_text: str) -> None:
    for op in config["operations"]:
        if op["applicability"] != "applicable":
            continue
        op_dir = root / op["id"]
        op_dir.mkdir(parents=True, exist_ok=True)
        tif_bytes = f"II*\x00{op['id']}".encode("utf-8")
        (op_dir / "response.tif").write_bytes(tif_bytes)
        (op_dir / "testng-results.xml").write_text(xml_text, encoding="utf-8")
        recorded = hashlib.sha256(tif_bytes).hexdigest()
        (op_dir / "response.tif.sha256").write_text(f"{recorded}  response.tif\n", encoding="utf-8")


def _write_first_digest(root: Path, config: dict, content: str) -> None:
    first = next(op for op in config["operations"] if op["applicability"] == "applicable")
    (root / first["id"] / "response.tif.sha256").write_text(content, encoding="utf-8")


def _start_stub_tiff_server(seen_paths: list[str]) -> http.server.ThreadingHTTPServer:
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self) -> None:
            seen_paths.append(self.path)
            if "/api/v1/cloud-rasters/" in self.path and self.path.endswith((".tif", ".cog")):
                self.send_response(400)
                self.end_headers()
                self.wfile.write(b"Unsupported tile format. Supported formats: png, jpg, webp.")
                return
            self.send_response(200)
            self.send_header("Content-Type", "image/tiff")
            self.end_headers()
            self.wfile.write(b"II*\x00stub-geotiff")

        def log_message(self, format: str, *args: object) -> None:  # noqa: A002
            return

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def _write_stub_java(bin_dir: Path) -> None:
    script = bin_dir / "java"
    xml_body = _testng_xml((2, 2, 0, 0))
    script.write_text(
        "#!/usr/bin/env bash\n"
        "while [[ $# -gt 0 ]]; do [[ \"$1\" == '-o' ]] && out=\"$2\" && shift 2 || shift; done\n"
        f"mkdir -p \"$out\" && cat <<'XML' > \"$out/testng-results.xml\"\n{xml_body}XML\n",
        encoding="utf-8",
    )
    script.chmod(script.stat().st_mode | stat.S_IXUSR)


class GeoTiff11ConfigTests(unittest.TestCase):
    def test_repo_config_is_valid_and_pinned(self) -> None:
        config, digest = mod.load_validated_config(CONFIG_PATH)
        self.assertTrue(digest.startswith("sha256:"))
        self.assertEqual(config["mode"], "diagnostic")
        self.assertFalse(config["releaseRequired"])
        self.assertRegex(config["ets"]["commitSha"], r"^[0-9a-f]{40}$")
        applicabilities = {op["applicability"] for op in config["operations"]}
        self.assertEqual(applicabilities, {"applicable", "excluded", "not_applicable"})

    def test_rejects_short_or_mutable_ets_sha(self) -> None:
        config, _ = mod.load_validated_config(CONFIG_PATH)
        for bad_sha in ("1.2", "master", "99267bfcbf35", "Z" * 40):
            with self.subTest(bad_sha=bad_sha):
                broken = copy.deepcopy(config)
                broken["ets"]["commitSha"] = bad_sha
                errors = mod.validate_config(broken)
                self.assertTrue(any("commitSha" in err for err in errors))

    def test_rejects_exclusion_without_rationale_and_duplicate_ids(self) -> None:
        config, _ = mod.load_validated_config(CONFIG_PATH)
        broken = copy.deepcopy(config)
        broken["operations"][0]["rationale"] = "   "
        broken["operations"].append(copy.deepcopy(broken["operations"][0]))
        errors = mod.validate_config(broken)
        self.assertTrue(any("rationale" in err for err in errors))
        self.assertTrue(any("duplicate operation id" in err for err in errors))

    def test_rejects_unknown_conformance_class_and_missing_request_template(self) -> None:
        config, _ = mod.load_validated_config(CONFIG_PATH)
        broken = copy.deepcopy(config)
        broken["operations"][0]["conformanceClasses"] = ["NonExistent"]
        broken["operations"][0]["requestTemplate"] = None
        errors = mod.validate_config(broken)
        self.assertTrue(any("unknown conformance class" in err for err in errors))
        self.assertTrue(any("requestTemplate" in err for err in errors))

    def test_cloud_raster_tile_config_and_doc_omit_unsupported_standalone_tiff_routes(self) -> None:
        config, _ = mod.load_validated_config(CONFIG_PATH)
        tile_op = next(op for op in config["operations"] if op["id"] == "cloud-raster.get-tile.tiff")
        self.assertEqual(
            tile_op["requestTemplate"],
            "{baseUrl}/rest/services/{id}/ImageServer/tile/0/0/0?format=tiff",
        )
        self.assertIn("/rest/services/{id}/ImageServer/tile/{level}/{row}/{col}", tile_op["routes"])
        for route in tile_op["routes"]:
            self.assertNotIn("/api/v1/cloud-rasters/", route)
        doc_text = DOC_PATH.read_text(encoding="utf-8")
        self.assertNotIn("/api/v1/cloud-rasters/{id}/tiles/", doc_text)
        self.assertIn("/rest/services/{id}/ImageServer/tile/{level}/{row}/{col}", doc_text)


class GeoTiff11EvidenceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.config, self.config_digest = mod.load_validated_config(CONFIG_PATH)
        self.pinned_sha = self.config["ets"]["commitSha"]
        self.candidate = mod.CandidateIdentity(VALID_IMAGE, VALID_SOURCE_SHA, VALID_CUT_AT)

    def _make_request(self, results_dir: Path | None, observed_sha: str | None = None) -> mod.EvidenceRequest:
        return mod.EvidenceRequest(self.config, self.config_digest, self.candidate, results_dir, observed_sha)

    def test_valid_results_emit_digest_bound_evidence_and_preserve_exclusions(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            output_path = Path(tmp) / "evidence.json"
            xml_text = _testng_xml((2, 2, 0, 0))
            _populate_results(results_dir, self.config, xml_text)
            rc = mod.main([
                "--config", str(CONFIG_PATH),
                "--results-dir", str(results_dir),
                "--observed-ets-sha", self.pinned_sha,
                "--server-image", VALID_IMAGE,
                "--source-sha", VALID_SOURCE_SHA,
                "--candidate-cut-at", VALID_CUT_AT,
                "--output", str(output_path),
            ])
            self.assertEqual(rc, 0)
            evidence = json.loads(output_path.read_text(encoding="utf-8"))

            self.assertTrue(evidence["allApplicablePassed"])
            self.assertEqual(evidence["ets"]["observedCommitSha"], self.pinned_sha)
            self.assertEqual(evidence["configDigest"], self.config_digest)
            self.assertEqual(evidence["candidate"]["serverImage"], VALID_IMAGE)
            by_id = {op["id"]: op for op in evidence["operations"]}
            sample = by_id["wcs20.get-coverage.geotiff"]
            self.assertEqual(sample["verdict"], "pass")
            self.assertEqual(sample["digests"]["rawResultsSha256"], _sha256_text(xml_text.encode("utf-8")))
            self.assertTrue(sample["digests"]["artifactSha256"].startswith("sha256:"))
            excluded = by_id["imageserver.export-image.multidim-slice.tiff"]
            self.assertEqual(excluded["verdict"], "excluded")
            self.assertNotIn("counts", excluded)

    def test_missing_results_never_fabricate_pass(self) -> None:
        evidence = mod.build_evidence(self._make_request(None))
        self.assertFalse(evidence["allApplicablePassed"])
        self.assertEqual(evidence["executionStatus"], "not-run")
        self.assertIsNone(evidence["ets"]["observedCommitSha"])
        self.assertIsNotNone(evidence["unwiredReason"])
        for op in evidence["operations"]:
            if op["applicability"] == "applicable":
                self.assertEqual(op["verdict"], "missing_raw_result")

    def test_unwired_cli_emits_not_run_and_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "evidence.json"
            rc = mod.main(["--config", str(CONFIG_PATH), "--output", str(out)])
            self.assertEqual(rc, 1)
            payload = json.loads(out.read_text(encoding="utf-8"))
            self.assertEqual(payload["executionStatus"], "not-run")
            self.assertFalse(payload["allApplicablePassed"])
            self.assertIsNone(payload["ets"]["observedCommitSha"])
            allowed_rc = mod.main(["--config", str(CONFIG_PATH), "--output", str(out), "--allow-unwired"])
            self.assertEqual(allowed_rc, 0)

    def test_fails_closed_on_test_failure_skip_or_canttell(self) -> None:
        cases = (
            ("failed", _testng_xml((2, 1, 1, 0))),
            ("skipped", _testng_xml((2, 1, 0, 1))),
            ("canttell", _testng_xml((2, 1, 0, 0), extra_status="UNKNOWN")),
        )
        for label, xml_text in cases:
            with self.subTest(label=label), tempfile.TemporaryDirectory() as tmp:
                results_dir = Path(tmp)
                _populate_results(results_dir, self.config, xml_text)
                evidence = mod.build_evidence(self._make_request(results_dir, self.pinned_sha))
                self.assertFalse(evidence["allApplicablePassed"])

    def test_fails_closed_on_accounting_mismatch_and_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp)
            _populate_results(results_dir, self.config, _testng_xml((5, 2, 0, 0)))
            evidence = mod.build_evidence(self._make_request(results_dir, self.pinned_sha))
            self.assertFalse(evidence["allApplicablePassed"])
            first = next(op for op in evidence["operations"] if op["applicability"] == "applicable")
            self.assertTrue(any("accounting mismatch" in err for err in first["errors"]))

        for label, content in (("wrong", "0" * 64 + "  response.tif\n"), ("empty", "")):
            with self.subTest(label=label), tempfile.TemporaryDirectory() as tmp:
                results_dir = Path(tmp)
                _populate_results(results_dir, self.config, _testng_xml((2, 2, 0, 0)))
                _write_first_digest(results_dir, self.config, content)
                evidence = mod.build_evidence(self._make_request(results_dir, self.pinned_sha))
                self.assertFalse(evidence["allApplicablePassed"])
                first = next(op for op in evidence["operations"] if op["applicability"] == "applicable")
                self.assertTrue(any("digest does not match" in err for err in first["errors"]))

    def test_fails_closed_on_ets_sha_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp)
            _populate_results(results_dir, self.config, _testng_xml((2, 2, 0, 0)))
            evidence = mod.build_evidence(self._make_request(results_dir, observed_sha="c" * 40))
            self.assertFalse(evidence["allApplicablePassed"])
            first = next(op for op in evidence["operations"] if op["applicability"] == "applicable")
            self.assertEqual(first["verdict"], "ets_sha_mismatch")

    def test_requires_observed_ets_sha_when_scoring_executed_results(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            _populate_results(results_dir, self.config, _testng_xml((2, 2, 0, 0)))
            for missing in (None, "", "   "):
                with self.subTest(observed_sha=missing), self.assertRaises(ValueError):
                    mod.build_evidence(self._make_request(results_dir, observed_sha=missing))
            base_cmd = [
                sys.executable, str(EVALUATOR_PATH), "--config", str(CONFIG_PATH),
                "--results-dir", str(results_dir), "--server-image", VALID_IMAGE,
                "--source-sha", VALID_SOURCE_SHA, "--candidate-cut-at", VALID_CUT_AT,
            ]
            for extra_args in ([], ["--observed-ets-sha", ""]):
                out = Path(tmp) / f"out-{len(extra_args)}.json"
                proc = subprocess.run([*base_cmd, "--output", str(out), *extra_args], capture_output=True, text=True, check=False)
                self.assertEqual(proc.returncode, 2)
                self.assertFalse(out.exists())

    def test_nightly_script_requires_observed_ets_sha_when_scoring_results(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            jar = Path(tmp) / "ets.jar"
            jar.write_bytes(b"fake")
            cmd = ["bash", str(NIGHTLY_SCRIPT_PATH), "--output-dir", str(Path(tmp) / "out"), "--base-url", "http://127.0.0.1:1", "--ets-jar", str(jar)]
            proc = subprocess.run(cmd, env={**os.environ, "OBSERVED_ETS_SHA": ""}, capture_output=True, text=True, check=False)
            self.assertEqual(proc.returncode, 2)
            self.assertIn("observed-ets-sha", proc.stderr.lower())

    def _run_nightly_against_stub(self, extra_env: dict[str, str]) -> tuple[subprocess.CompletedProcess[str], list[str], dict]:
        seen_paths: list[str] = []
        server = _start_stub_tiff_server(seen_paths)
        try:
            with tempfile.TemporaryDirectory() as tmp:
                tmp_path = Path(tmp)
                jar = tmp_path / "ets.jar"
                jar.write_bytes(b"fake")
                bin_dir = tmp_path / "bin"
                bin_dir.mkdir()
                _write_stub_java(bin_dir)
                out_dir = tmp_path / "out"
                env = {
                    **{k: v for k, v in os.environ.items() if k != "HONUA_GEOTIFF_COG_LAYER_ID"},
                    "PATH": f"{bin_dir}:{os.environ['PATH']}",
                    "SERVER_IMAGE": VALID_IMAGE, "SOURCE_SHA": VALID_SOURCE_SHA,
                    "CANDIDATE_CUT_AT": VALID_CUT_AT, "HONUA_GEOTIFF_COG_ARTIFACT_ID": "artifact-1",
                    **extra_env,
                }
                cmd = [
                    "bash", str(NIGHTLY_SCRIPT_PATH), "--output-dir", str(out_dir),
                    "--base-url", f"http://127.0.0.1:{server.server_port}",
                    "--ets-jar", str(jar), "--observed-ets-sha", self.pinned_sha,
                ]
                proc = subprocess.run(cmd, env=env, capture_output=True, text=True, check=False)
                evidence = json.loads((out_dir / "evidence.json").read_text(encoding="utf-8")) if (out_dir / "evidence.json").is_file() else {}
                return proc, seen_paths, evidence
        finally:
            server.shutdown()
            server.server_close()

    def test_nightly_script_fetches_imageserver_tiff_tile_with_layer_id(self) -> None:
        cases = (
            ("default_layer_id", {"HONUA_GEOTIFF_LAYER_ID": "7", "HONUA_GEOTIFF_CLOUD_RASTER_ID": "99"}, "7"),
            ("cog_layer_override", {"HONUA_GEOTIFF_LAYER_ID": "7", "HONUA_GEOTIFF_COG_LAYER_ID": "12", "HONUA_GEOTIFF_CLOUD_RASTER_ID": "99"}, "12"),
        )
        for label, extra_env, expected_tile_layer in cases:
            with self.subTest(case=label):
                proc, seen_paths, evidence = self._run_nightly_against_stub(extra_env)
                self.assertEqual(proc.returncode, 0, proc.stderr)
                self.assertIn(f"/rest/services/{expected_tile_layer}/ImageServer/tile/0/0/0?format=tiff", seen_paths)
                self.assertNotIn("/rest/services/99/ImageServer/tile/0/0/0?format=tiff", seen_paths)
                self.assertTrue(any(p.startswith("/rest/services/7/ImageServer/exportImage?") for p in seen_paths))
                self.assertTrue(evidence["allApplicablePassed"])

    def test_fails_closed_on_rootless_empty_testng_xml(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp)
            _populate_results(results_dir, self.config, "<testng-results><suite/></testng-results>")
            evidence = mod.build_evidence(self._make_request(results_dir, self.pinned_sha))
            self.assertFalse(evidence["allApplicablePassed"])
            first = next(op for op in evidence["operations"] if op["applicability"] == "applicable")
            self.assertTrue(any("zero executed test methods" in err for err in first["errors"]))

    def test_rejects_unpinned_candidate_identity(self) -> None:
        bad_cases = (
            mod.CandidateIdentity("ghcr.io/honua-io/honua-server:latest", VALID_SOURCE_SHA, VALID_CUT_AT),
            mod.CandidateIdentity(VALID_IMAGE, "abc123", VALID_CUT_AT),
            mod.CandidateIdentity(VALID_IMAGE, VALID_SOURCE_SHA, "2026-12-20T02:00:00"),
        )
        for bad in bad_cases:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                mod.build_evidence(mod.EvidenceRequest(self.config, self.config_digest, bad, None))

    def test_requires_candidate_identity_when_scoring_executed_results(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp)
            _populate_results(results_dir, self.config, _testng_xml((2, 2, 0, 0)))
            with self.assertRaises(ValueError):
                mod.build_evidence(mod.EvidenceRequest(self.config, self.config_digest, None, results_dir, self.pinned_sha))

    def test_write_test_run_props_emits_file_uri_and_includes_doctype(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            props = Path(tmp) / "test-run-props.xml"
            mod.write_test_run_props(Path("/tmp/a&b.tif"), props)
            text = props.read_text(encoding="utf-8")
            self.assertIn('<!DOCTYPE properties SYSTEM "http://java.sun.com/dtd/properties.dtd">', text)
            self.assertIn('<entry key="iut">file:///tmp/a%26b.tif</entry>', text)


class GeoTiff11WorkflowTests(unittest.TestCase):
    def test_workflow_is_nightly_diagnostic_and_out_of_pr_ci(self) -> None:
        doc = yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))
        triggers = doc.get("on") or doc.get(True)
        self.assertNotIn("pull_request", triggers)
        self.assertNotIn("push", triggers)
        self.assertEqual(set(triggers.keys()), {"schedule", "workflow_dispatch", "workflow_call"})
        crons = [entry["cron"] for entry in triggers["schedule"]]
        self.assertEqual(len(crons), 1)
        minute, hour, dom, month, dow = crons[0].split()
        self.assertEqual((dom, month, dow), ("*", "*", "*"))
        start = int(hour) * 60 + int(minute)
        self.assertFalse(12 * 60 <= start < 13 * 60 + 15)
        self.assertFalse(WORKFLOW_PATH.name.startswith("cite-") and WORKFLOW_PATH.name.endswith("-conformance.yml"))


if __name__ == "__main__":
    unittest.main()
