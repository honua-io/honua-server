from __future__ import annotations

import json
import subprocess
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

from scripts.conformance.edr import parse_edr_results as parser


REPO_ROOT = Path(__file__).resolve().parents[4]
SHA = "a" * 40
PRODUCER_SHA = "c" * 40
IMAGE = "sha256:" + "b" * 64
REQUESTED_DIGEST = "sha256:" + "d" * 64
NOW = datetime(2026, 12, 20, 6, 0, 0, tzinfo=timezone.utc)
STARTED_AT = "2026-12-20T05:30:00Z"
COMPLETED_AT = "2026-12-20T05:45:00Z"
RUN_URL = "https://github.com/honua-io/honua-server/actions/runs/42"


def _render_method(class_name: str, method_name: str, overrides: dict) -> tuple[str, str]:
    status, reason = overrides.get((class_name, method_name), ("PASS", None))
    if reason:
        xml = f'<test-method status="{status}" name="{method_name}"><exception><message>{reason}</message></exception></test-method>'
    else:
        xml = f'<test-method status="{status}" name="{method_name}" />'
    return status, xml


def _complete_testng(opts: dict | None = None) -> str:
    cfg = opts or {}
    overrides = cfg.get("overrides", {})
    omitted_methods = cfg.get("omitted_methods", frozenset())
    omitted_classes = cfg.get("omitted_classes", frozenset())
    config_status = cfg.get("config_status", "PASS")
    omit_config = cfg.get("omit_config_method")
    counts = {"total": 0, "PASS": 0, "FAIL": 0, "SKIP": 0}
    classes_xml: list[str] = []
    required_methods = parser.MANDATORY_VERDICT_METHODS | parser.EXECUTED_QUERY_METHODS
    for class_name in sorted({class_name for class_name, _ in required_methods} - omitted_classes):
        items: list[str] = []
        if class_name == parser.CONFORMANCE_CLASS and omit_config != (parser.CONFORMANCE_CLASS, "storeRequirementClassesInTestContext"):
            items.append(f'<test-method status="{config_status}" name="storeRequirementClassesInTestContext" is-config="true" />')
        for _, method_name in sorted(m for m in required_methods if m[0] == class_name and m not in omitted_methods):
            status, xml = _render_method(class_name, method_name, overrides)
            counts["total"] += 1
            if status in counts:
                counts[status] += 1
            items.append(xml)
        classes_xml.append(f'<class name="{class_name}">{"".join(items)}</class>')
    if parser.SUITE_PRECONDITIONS_CLASS not in omitted_classes:
        pre = "" if omit_config == (parser.SUITE_PRECONDITIONS_CLASS, "verifyTestSubject") else f'<test-method status="{config_status}" name="verifyTestSubject" is-config="true" />'
        classes_xml.append(f'<class name="{parser.SUITE_PRECONDITIONS_CLASS}">{pre}</class>')
    if cfg.get("extra_class_xml"):
        classes_xml.append(cfg["extra_class_xml"])
    total = counts["total"] + cfg.get("root_total_delta", 0)
    return (
        f'<?xml version="1.0" encoding="UTF-8"?>'
        f'<testng-results ignored="0" total="{total}" passed="{counts["PASS"]}" failed="{counts["FAIL"]}" skipped="{counts["SKIP"]}">'
        f'<suite name="ogcapi-edr10-1.4-SNAPSHOT"><test name="Core">{"".join(classes_xml)}</test></suite></testng-results>'
    )


class EdrDiagnosticTests(unittest.TestCase):
    def _files(self, root: Path, xml: str, opts: dict | None = None) -> tuple[dict[str, Path], Path]:
        cfg = opts or {}
        results = root / "raw" / "session"
        results.mkdir(parents=True)
        (results / "testng-results.xml").write_text(xml, encoding="utf-8")
        prov_data = {"testedHonuaGitSha": SHA, "checkedOutHonuaGitSha": PRODUCER_SHA, "serverImageId": IMAGE, "requestedServerImage": None}
        prov_data.update(cfg.get("provenance_override", {}))
        provenance = root / "provenance.json"
        provenance.write_text(json.dumps(prov_data), encoding="utf-8")
        config = root / "test-run-props.xml"
        iut = cfg.get("iut", "http://honua-server:8080/edr")
        config.write_text(f"<properties><entry key='iut'>{iut}</entry><entry key='apiDefinition'>{cfg.get('api_definition', iut + '/openapi.json')}</entry><entry key='noofcollections'>{cfg.get('no_of_collections', '100')}</entry></properties>", encoding="utf-8")
        ets_prov = root / "ets-provenance.txt"
        commit = cfg.get("ets_commit", parser.ETS_COMMIT)
        ets_prov.write_text(f"suite={parser.SUITE_NAME}\nversion={parser.ETS_VERSION}\ncommit={commit}\n", encoding="utf-8")
        return {"result": root / "raw", "provenance": provenance, "config": config}, ets_prov

    def _parse(self, bundle: tuple[dict[str, Path], Path], opts: dict | None = None) -> tuple[dict, int]:
        paths, ets_prov = bundle
        cfg = opts or {}
        meta = parser.RunMetadata(
            ets_provenance_path=ets_prov,
            ets_exit_code=cfg.get("exit_code", 0),
            started_at=cfg.get("started_at", STARTED_AT),
            completed_at=cfg.get("completed_at", COMPLETED_AT),
            run_url=RUN_URL,
            now=cfg.get("now", NOW),
        )
        return parser.parse_results(paths, meta)

    def test_complete_green_run_binds_digests_and_position_cube_resources(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng()))
        self.assertEqual(0, exit_code)
        self.assertEqual("diagnostic-green", payload["status"])
        self.assertEqual("serve.ogc-api-edr", payload["capabilityKey"])
        self.assertEqual(parser.ETS_COMMIT, payload["suite"]["sourceCommit"])
        self.assertRegex(payload["payloadDigest"], r"^sha256:[0-9a-f]{64}$")
        operations = {obs["operation"] for obs in payload["observations"]}
        self.assertIn("position-query", operations)
        self.assertIn("cube-query", operations)
        sample = payload["observations"][0]
        self.assertEqual(SHA, sample["sourceSha"])
        self.assertEqual(PRODUCER_SHA, sample["producerSourceSha"])
        self.assertEqual(IMAGE, sample["imageDigest"])
        self.assertEqual(payload["execution"]["resultDigest"], sample["evidenceDigest"])

    def test_complete_red_run_preserves_findings(self) -> None:
        overrides = {(parser.CONFORMANCE_CLASS, "validateConformanceOperationAndResponse"): ("FAIL", "missing 1.0 conformance URI")}
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng({"overrides": overrides})))
        self.assertEqual(0, exit_code)
        self.assertEqual("diagnostic-red", payload["status"])
        self.assertEqual(1, payload["totals"]["failed"])
        failed = [o for o in payload["observations"] if o["result"] == "fail"]
        self.assertEqual("missing 1.0 conformance URI", failed[0]["reason"])

    def test_omitted_position_or_cube_class_fails_closed(self) -> None:
        for missing_class in (parser.POSITION_CLASS, parser.CUBE_CLASS):
            with self.subTest(missing_class=missing_class), tempfile.TemporaryDirectory() as directory:
                xml = _complete_testng({"omitted_classes": frozenset({missing_class})})
                payload, exit_code = self._parse(self._files(Path(directory), xml))
                self.assertEqual(2, exit_code)
                self.assertIn(missing_class, " ".join(payload["infrastructureErrors"]))

    def test_unexecuted_query_method_fails_closed(self) -> None:
        for method in sorted(parser.EXECUTED_QUERY_METHODS):
            for options in ({"overrides": {method: ("SKIP", "no collections")}}, {"omitted_methods": frozenset({method})}):
                with self.subTest(method=method, options=options), tempfile.TemporaryDirectory() as directory:
                    payload, exit_code = self._parse(self._files(Path(directory), _complete_testng(options)))
                    self.assertEqual(2, exit_code)
                    self.assertIn(method[1], " ".join(payload["infrastructureErrors"]))

    def test_missing_pinned_method_and_unmapped_class_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            xml = _complete_testng({"omitted_methods": frozenset({(parser.CUBE_CLASS, "cubeBboxParameterDefinition")})})
            payload, exit_code = self._parse(self._files(Path(directory), xml))
        self.assertEqual(2, exit_code)
        self.assertIn("cubeBboxParameterDefinition", " ".join(payload["infrastructureErrors"]))
        extra = '<class name="org.example.Unknown"><test-method status="PASS" name="m" /></class>'
        with tempfile.TemporaryDirectory() as directory:
            xml = _complete_testng({"extra_class_xml": extra, "root_total_delta": 1})
            payload, exit_code = self._parse(self._files(Path(directory), xml))
        self.assertEqual(2, exit_code)
        self.assertIn("unmapped ETS class", " ".join(payload["infrastructureErrors"]))

    def test_root_totals_mismatch_and_config_failures_fail_closed(self) -> None:
        for opts, expected in (
            ({"root_total_delta": 2}, "totals do not match"),
            ({"config_status": "FAIL"}, "configuration method"),
            ({"omit_config_method": (parser.SUITE_PRECONDITIONS_CLASS, "verifyTestSubject")}, "omitted pinned configuration methods"),
        ):
            with self.subTest(expected=expected), tempfile.TemporaryDirectory() as directory:
                payload, exit_code = self._parse(self._files(Path(directory), _complete_testng(opts)))
                self.assertEqual(2, exit_code)
                self.assertIn(expected, " ".join(payload["infrastructureErrors"]))
        with tempfile.TemporaryDirectory() as directory:
            swapped = _complete_testng().replace('failed="0"', 'failed="1"', 1)
            passed = len(parser.MANDATORY_VERDICT_METHODS | parser.EXECUTED_QUERY_METHODS)
            self.assertIn(f'passed="{passed}"', swapped)
            swapped = swapped.replace(f'passed="{passed}"', f'passed="{passed - 1}"', 1)
            payload, exit_code = self._parse(self._files(Path(directory), swapped))
        self.assertEqual(2, exit_code)
        self.assertIn("totals do not match", " ".join(payload["infrastructureErrors"]))

    def test_all_skip_and_nonzero_exit_fail_closed(self) -> None:
        overrides = {m: ("SKIP", "skipped") for m in parser.MANDATORY_VERDICT_METHODS | parser.EXECUTED_QUERY_METHODS}
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng({"overrides": overrides})), {"exit_code": 1})
        self.assertEqual(2, exit_code)
        errors = " ".join(payload["infrastructureErrors"])
        self.assertIn("all-skip/CantTell", errors)
        self.assertIn("nonzero code 1", errors)

    def test_stale_inverted_and_naive_timestamps_fail_closed(self) -> None:
        cases = (
            ({"started_at": (NOW - timedelta(hours=26)).strftime("%Y-%m-%dT%H:%M:%SZ"), "completed_at": (NOW - timedelta(hours=25)).strftime("%Y-%m-%dT%H:%M:%SZ")}, "stale"),
            ({"started_at": COMPLETED_AT, "completed_at": STARTED_AT}, "precedes"),
            ({"started_at": "2026-12-20T05:30:00", "completed_at": COMPLETED_AT}, "timezone"),
        )
        for opts, expected in cases:
            with self.subTest(expected=expected), tempfile.TemporaryDirectory() as directory:
                payload, exit_code = self._parse(self._files(Path(directory), _complete_testng()), opts)
                self.assertEqual(2, exit_code)
                self.assertIn(expected, " ".join(payload["infrastructureErrors"]))

    def test_provenance_and_ets_commit_mismatches_fail_closed(self) -> None:
        opts = {"provenance_override": {"testedHonuaGitSha": "deadbeef", "checkedOutHonuaGitSha": "bad", "serverImageId": "honua-server:latest"}, "ets_commit": "0" * 40}
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng(), opts))
        self.assertEqual(2, exit_code)
        errors = " ".join(payload["infrastructureErrors"])
        for needle in ("tested Honua git SHA", "producer git SHA", "immutable server image ID", "ETS provenance commit"):
            self.assertIn(needle, errors)
        digest_opts = {"provenance_override": {"requestedServerImage": f"ghcr.io/honua-io/honua-server@{REQUESTED_DIGEST}", "serverImageRepoDigests": [f"ghcr.io/honua-io/honua-server@{IMAGE}"]}}
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng(), digest_opts))
        self.assertEqual(2, exit_code)
        self.assertIn("requested server image digest does not match", " ".join(payload["infrastructureErrors"]))

    def test_invalid_config_iut_and_corrupt_xml_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            payload, exit_code = self._parse(self._files(Path(directory), _complete_testng(), {"iut": "http://honua-server:8080/wfs"}))
        self.assertEqual(2, exit_code)
        self.assertIn("/edr endpoint", " ".join(payload["infrastructureErrors"]))
        for api_definition in ("", "/edr/openapi.json"):
            with self.subTest(api_definition=api_definition), tempfile.TemporaryDirectory() as directory:
                payload, exit_code = self._parse(
                    self._files(Path(directory), _complete_testng(), {"api_definition": api_definition}))
                self.assertEqual(2, exit_code)
                self.assertIn("apiDefinition", " ".join(payload["infrastructureErrors"]))
        for no_of_collections in ("0", "-1", ""):
            with self.subTest(no_of_collections=no_of_collections), tempfile.TemporaryDirectory() as directory:
                payload, exit_code = self._parse(
                    self._files(Path(directory), _complete_testng(), {"no_of_collections": no_of_collections}))
                self.assertEqual(2, exit_code)
                self.assertIn("noofcollections", " ".join(payload["infrastructureErrors"]))
        with tempfile.TemporaryDirectory() as directory, self.assertRaises(ValueError):
            self._parse(self._files(Path(directory), "<not-testng/>"))

    def test_cli_writes_summary_and_json_outputs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            paths, ets_prov = self._files(root, _complete_testng())
            now = datetime.now(timezone.utc)
            summary, out_json = root / "cite-edr-summary.md", root / "cite-edr-diagnostic.json"
            cmd = [
                "python3", str(REPO_ROOT / "scripts/conformance/edr/parse_edr_results.py"),
                "--input", str(paths["result"]), "--provenance", str(paths["provenance"]),
                "--config", str(paths["config"]), "--ets-provenance", str(ets_prov),
                "--summary", str(summary), "--json", str(out_json), "--ets-exit-code", "0",
                "--started-at", (now - timedelta(minutes=2)).strftime("%Y-%m-%dT%H:%M:%SZ"),
                "--completed-at", (now - timedelta(minutes=1)).strftime("%Y-%m-%dT%H:%M:%SZ"),
            ]
            proc = subprocess.run(cmd, check=False, capture_output=True, text=True)
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertIn("**Capability Key**: `serve.ogc-api-edr`", summary.read_text())
            self.assertEqual("diagnostic-green", json.loads(out_json.read_text())["status"])

    def test_pin_consistency_and_nightly_workflow_contract(self) -> None:
        pin = parser.ETS_COMMIT
        dockerfile = (REPO_ROOT / "docker/cite/ogc-api-edr/Dockerfile.ets").read_text()
        compose = (REPO_ROOT / "docker/cite/ogc-api-edr/compose.yml").read_text()
        props = (REPO_ROOT / "docker/cite/ogc-api-edr/config/test-run-props.xml").read_text()
        workflow = (REPO_ROOT / ".github/workflows/edr10-cite-nightly.yml").read_text()
        self.assertRegex(pin, r"^[0-9a-f]{40}$")
        self.assertEqual([f"ARG ETS_COMMIT={pin}"] * 2, [
            line for line in dockerfile.splitlines() if line.startswith("ARG ETS_COMMIT=")])
        self.assertIn(f"ETS_COMMIT: {pin}", compose)
        self.assertIn('Capabilities__Experimental__serve.ogc-api-edr__Enabled: "true"', compose)
        self.assertIn('<entry key="iut">http://honua-server:8080/edr</entry>', props)
        self.assertIn('<entry key="apiDefinition">http://honua-server:8080/edr/openapi.json</entry>', props)
        self.assertIn('<entry key="noofcollections">100</entry>', props)
        self.assertIn("schedule:", workflow)
        self.assertNotIn("pull_request", workflow)
        self.assertIn("diagnostic-only: true", workflow)


if __name__ == "__main__":
    unittest.main()
