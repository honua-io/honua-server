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


def _complete_testng(
    *,
    overrides: dict[tuple[str, str], tuple[str, str | None]] | None = None,
    omitted_methods: frozenset[tuple[str, str]] = frozenset(),
    omitted_classes: frozenset[str] = frozenset(),
    extra_class_xml: str = "",
    config_status: str = "PASS",
    omit_config_method: tuple[str, str] | None = None,
    root_total_delta: int = 0,
) -> str:
    overrides = overrides or {}
    classes_xml: list[str] = []
    total = passed = failed = skipped = 0

    for class_name in sorted(parser.MANDATORY_VERDICT_CLASSES):
        if class_name in omitted_classes:
            continue
        method_xml: list[str] = []
        if class_name == parser.CONFORMANCE_CLASS and omit_config_method != (
            parser.CONFORMANCE_CLASS,
            "storeRequirementClassesInTestContext",
        ):
            method_xml.append(
                f'<test-method status="{config_status}" '
                'name="storeRequirementClassesInTestContext" is-config="true" />'
            )
        methods = sorted(
            method_name
            for candidate_class, method_name in parser.MANDATORY_VERDICT_METHODS
            if candidate_class == class_name
            and (candidate_class, method_name) not in omitted_methods
        )
        for method_name in methods:
            status, reason = overrides.get((class_name, method_name), ("PASS", None))
            total += 1
            if status == "PASS":
                passed += 1
            elif status == "FAIL":
                failed += 1
            elif status == "SKIP":
                skipped += 1
            if reason:
                method_xml.append(
                    f'<test-method status="{status}" name="{method_name}">'
                    f"<exception><message>{reason}</message></exception></test-method>"
                )
            else:
                method_xml.append(f'<test-method status="{status}" name="{method_name}" />')
        classes_xml.append(f'<class name="{class_name}">{"".join(method_xml)}</class>')

    if parser.SUITE_PRECONDITIONS_CLASS not in omitted_classes:
        precond_xml = ""
        if omit_config_method != (parser.SUITE_PRECONDITIONS_CLASS, "verifyTestSubject"):
            precond_xml = (
                f'<test-method status="{config_status}" '
                'name="verifyTestSubject" is-config="true" />'
            )
        classes_xml.append(
            f'<class name="{parser.SUITE_PRECONDITIONS_CLASS}">{precond_xml}</class>'
        )

    if extra_class_xml:
        classes_xml.append(extra_class_xml)

    return f"""<?xml version="1.0" encoding="UTF-8"?>
<testng-results ignored="0" total="{total + root_total_delta}" passed="{passed}" failed="{failed}" skipped="{skipped}">
  <suite name="ogcapi-edr10-1.4-SNAPSHOT">
    <test name="Core">
      {"".join(classes_xml)}
    </test>
  </suite>
</testng-results>
"""


class EdrDiagnosticTests(unittest.TestCase):
    def _files(
        self,
        root: Path,
        xml: str,
        *,
        provenance_override: dict | None = None,
        ets_commit: str | None = None,
        iut: str = "http://honua-server:8080/edr",
    ) -> tuple[Path, Path, Path, Path]:
        results = root / "raw" / "session"
        results.mkdir(parents=True)
        (results / "testng-results.xml").write_text(xml, encoding="utf-8")
        provenance_data = {
            "testedHonuaGitSha": SHA,
            "checkedOutHonuaGitSha": PRODUCER_SHA,
            "serverImageId": IMAGE,
            "requestedServerImage": None,
        }
        if provenance_override:
            provenance_data.update(provenance_override)
        provenance = root / "provenance.json"
        provenance.write_text(json.dumps(provenance_data), encoding="utf-8")
        config = root / "test-run-props.xml"
        config.write_text(
            f"<properties><entry key='iut'>{iut}</entry>"
            "<entry key='noofcollections'>0</entry></properties>",
            encoding="utf-8",
        )
        ets_prov = root / "ets-provenance.txt"
        ets_prov.write_text(
            f"suite={parser.SUITE_NAME}\n"
            f"version={parser.ETS_VERSION}\n"
            f"commit={ets_commit or parser.ETS_COMMIT}\n",
            encoding="utf-8",
        )
        return root / "raw", provenance, config, ets_prov

    def _parse(
        self,
        paths: tuple[Path, Path, Path, Path],
        *,
        exit_code: int = 0,
        started_at: str = STARTED_AT,
        completed_at: str = COMPLETED_AT,
        now: datetime = NOW,
        max_age_seconds: int = parser.DEFAULT_MAX_AGE_SECONDS,
    ) -> tuple[dict, int]:
        raw, provenance, config, ets_prov = paths
        return parser.parse_results(
            raw,
            provenance,
            config,
            ets_provenance_path=ets_prov,
            ets_exit_code=exit_code,
            started_at=started_at,
            completed_at=completed_at,
            run_url="https://github.com/honua-io/honua-server/actions/runs/42",
            max_age_seconds=max_age_seconds,
            now=now,
        )

    def test_complete_green_run_binds_digests_and_position_cube_resources(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng())
            payload, exit_code = self._parse(paths)

        self.assertEqual(0, exit_code)
        self.assertEqual("diagnostic-green", payload["status"])
        self.assertEqual("serve.ogc-api-edr", payload["capabilityKey"])
        self.assertEqual(parser.ETS_COMMIT, payload["suite"]["sourceCommit"])
        self.assertRegex(payload["suite"]["provenanceDigest"], r"^sha256:[0-9a-f]{64}$")
        self.assertRegex(payload["fixture"]["configDigest"], r"^sha256:[0-9a-f]{64}$")
        self.assertRegex(payload["execution"]["resultDigest"], r"^sha256:[0-9a-f]{64}$")
        self.assertRegex(payload["payloadDigest"], r"^sha256:[0-9a-f]{64}$")
        operations = {obs["operation"] for obs in payload["observations"]}
        self.assertIn("position-query", operations)
        self.assertIn("cube-query", operations)
        sample = payload["observations"][0]
        self.assertEqual("serve.ogc-api-edr", sample["capabilityKey"])
        self.assertEqual(SHA, sample["sourceSha"])
        self.assertEqual(PRODUCER_SHA, sample["producerSourceSha"])
        self.assertEqual(IMAGE, sample["imageDigest"])
        self.assertEqual(parser.AUTH_POLICY_REVISION, sample["authPolicyRevision"])
        self.assertEqual(parser.FIXTURE_REVISION, sample["fixtureRevision"])
        self.assertEqual(parser.ETS_COMMIT, sample["etsSourceSha"])
        self.assertEqual(payload["execution"]["resultDigest"], sample["evidenceDigest"])

    def test_complete_red_run_preserves_findings(self) -> None:
        overrides = {
            (parser.CONFORMANCE_CLASS, "validateConformanceOperationAndResponse"): (
                "FAIL",
                "missing 1.0 conformance URI",
            )
        }
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng(overrides=overrides))
            payload, exit_code = self._parse(paths)

        self.assertEqual(0, exit_code)
        self.assertEqual("diagnostic-red", payload["status"])
        self.assertEqual(1, payload["totals"]["failed"])
        failed_obs = [o for o in payload["observations"] if o["result"] == "fail"]
        self.assertEqual(1, len(failed_obs))
        self.assertEqual("missing 1.0 conformance URI", failed_obs[0]["reason"])

    def test_omitted_position_or_cube_class_fails_closed(self) -> None:
        for missing_class in (parser.POSITION_CLASS, parser.CUBE_CLASS):
            with self.subTest(missing_class=missing_class):
                with tempfile.TemporaryDirectory() as directory:
                    paths = self._files(
                        Path(directory),
                        _complete_testng(omitted_classes=frozenset({missing_class})),
                    )
                    payload, exit_code = self._parse(paths)
                self.assertEqual(2, exit_code)
                self.assertEqual("incomplete", payload["status"])
                self.assertIn(missing_class, " ".join(payload["infrastructureErrors"]))

    def test_missing_pinned_method_fails_closed(self) -> None:
        omitted = frozenset({(parser.CUBE_CLASS, "cubeBboxParameterDefinition")})
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory), _complete_testng(omitted_methods=omitted)
            )
            payload, exit_code = self._parse(paths)

        self.assertEqual(2, exit_code)
        self.assertEqual("incomplete", payload["status"])
        self.assertIn("cubeBboxParameterDefinition", " ".join(payload["infrastructureErrors"]))

    def test_unmapped_class_fails_closed(self) -> None:
        extra = '<class name="org.example.Unknown"><test-method status="PASS" name="m" /></class>'
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory),
                _complete_testng(extra_class_xml=extra, root_total_delta=1),
            )
            payload, exit_code = self._parse(paths)

        self.assertEqual(2, exit_code)
        self.assertIn("unmapped ETS class", " ".join(payload["infrastructureErrors"]))

    def test_root_totals_mismatch_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory), _complete_testng(root_total_delta=2)
            )
            payload, exit_code = self._parse(paths)

        self.assertEqual(2, exit_code)
        self.assertIn("totals do not match", " ".join(payload["infrastructureErrors"]))

    def test_config_method_failure_and_omission_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory), _complete_testng(config_status="FAIL")
            )
            payload, exit_code = self._parse(paths)
        self.assertEqual(2, exit_code)
        self.assertIn("configuration method", " ".join(payload["infrastructureErrors"]))

        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory),
                _complete_testng(
                    omit_config_method=(
                        parser.SUITE_PRECONDITIONS_CLASS,
                        "verifyTestSubject",
                    )
                ),
            )
            payload, exit_code = self._parse(paths)
        self.assertEqual(2, exit_code)
        self.assertIn(
            "omitted pinned configuration methods",
            " ".join(payload["infrastructureErrors"]),
        )

    def test_all_skip_and_nonzero_exit_fail_closed(self) -> None:
        overrides = {m: ("SKIP", "skipped") for m in parser.MANDATORY_VERDICT_METHODS}
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng(overrides=overrides))
            payload, exit_code = self._parse(paths, exit_code=1)

        self.assertEqual(2, exit_code)
        errors = " ".join(payload["infrastructureErrors"])
        self.assertIn("all-skip/CantTell", errors)
        self.assertIn("nonzero code 1", errors)

    def test_stale_inverted_and_naive_timestamps_fail_closed(self) -> None:
        stale_completed = (NOW - timedelta(hours=25)).strftime("%Y-%m-%dT%H:%M:%SZ")
        stale_started = (NOW - timedelta(hours=26)).strftime("%Y-%m-%dT%H:%M:%SZ")
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng())
            payload, exit_code = self._parse(
                paths, started_at=stale_started, completed_at=stale_completed
            )
        self.assertEqual(2, exit_code)
        self.assertIn("stale", " ".join(payload["infrastructureErrors"]))

        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng())
            payload, exit_code = self._parse(
                paths, started_at=COMPLETED_AT, completed_at=STARTED_AT
            )
        self.assertEqual(2, exit_code)
        self.assertIn("precedes", " ".join(payload["infrastructureErrors"]))

        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), _complete_testng())
            payload, exit_code = self._parse(
                paths, started_at="2026-12-20T05:30:00", completed_at=COMPLETED_AT
            )
        self.assertEqual(2, exit_code)
        self.assertIn("timezone", " ".join(payload["infrastructureErrors"]))

    def test_provenance_and_ets_commit_mismatches_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory),
                _complete_testng(),
                provenance_override={
                    "testedHonuaGitSha": "deadbeef",
                    "checkedOutHonuaGitSha": "bad",
                    "serverImageId": "honua-server:latest",
                },
                ets_commit="0" * 40,
            )
            payload, exit_code = self._parse(paths)
        self.assertEqual(2, exit_code)
        errors = " ".join(payload["infrastructureErrors"])
        self.assertIn("tested Honua git SHA", errors)
        self.assertIn("producer git SHA", errors)
        self.assertIn("immutable server image ID", errors)
        self.assertIn("ETS provenance commit", errors)

        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory),
                _complete_testng(),
                provenance_override={
                    "requestedServerImage": f"ghcr.io/honua-io/honua-server@{REQUESTED_DIGEST}",
                    "serverImageRepoDigests": [
                        f"ghcr.io/honua-io/honua-server@{IMAGE}"
                    ],
                },
            )
            payload, exit_code = self._parse(paths)
        self.assertEqual(2, exit_code)
        self.assertIn(
            "requested server image digest does not match",
            " ".join(payload["infrastructureErrors"]),
        )

    def test_invalid_config_iut_and_corrupt_xml_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(
                Path(directory), _complete_testng(), iut="http://honua-server:8080/wfs"
            )
            payload, exit_code = self._parse(paths)
        self.assertEqual(2, exit_code)
        self.assertIn("/edr endpoint", " ".join(payload["infrastructureErrors"]))

        with tempfile.TemporaryDirectory() as directory:
            paths = self._files(Path(directory), "<not-testng/>")
            with self.assertRaises(ValueError):
                self._parse(paths)

    def test_cli_writes_summary_and_json_outputs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            raw, prov, cfg, ets_prov = self._files(root, _complete_testng())
            now = datetime.now(timezone.utc)
            started = (now - timedelta(minutes=2)).strftime("%Y-%m-%dT%H:%M:%SZ")
            completed = (now - timedelta(minutes=1)).strftime("%Y-%m-%dT%H:%M:%SZ")
            summary = root / "cite-edr-summary.md"
            out_json = root / "cite-edr-diagnostic.json"
            proc = subprocess.run(
                [
                    "python3",
                    str(REPO_ROOT / "scripts/conformance/edr/parse_edr_results.py"),
                    "--input",
                    str(raw),
                    "--provenance",
                    str(prov),
                    "--config",
                    str(cfg),
                    "--ets-provenance",
                    str(ets_prov),
                    "--summary",
                    str(summary),
                    "--json",
                    str(out_json),
                    "--ets-exit-code",
                    "0",
                    "--started-at",
                    started,
                    "--completed-at",
                    completed,
                ],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertIn("**Capability Key**: `serve.ogc-api-edr`", summary.read_text())
            data = json.loads(out_json.read_text())
            self.assertEqual("diagnostic-green", data["status"])

    def test_pin_consistency_and_nightly_workflow_contract(self) -> None:
        pin = parser.ETS_COMMIT
        dockerfile = (REPO_ROOT / "docker/cite/ogc-api-edr/Dockerfile.ets").read_text()
        compose = (REPO_ROOT / "docker/cite/ogc-api-edr/compose.yml").read_text()
        props = (
            REPO_ROOT / "docker/cite/ogc-api-edr/config/test-run-props.xml"
        ).read_text()
        workflow = (REPO_ROOT / ".github/workflows/edr10-cite-nightly.yml").read_text()

        self.assertRegex(pin, r"^[0-9a-f]{40}$")
        self.assertIn(f"ARG ETS_COMMIT={pin}", dockerfile)
        self.assertIn(f"ETS_COMMIT: {pin}", compose)
        self.assertIn("Capabilities__Experimental__serve.ogc-api-edr__Enabled: \"true\"", compose)
        self.assertIn("http://honua-server:8080/edr", props)
        self.assertIn("schedule:", workflow)
        self.assertNotIn("pull_request", workflow)
        self.assertIn("diagnostic-only: true", workflow)
        self.assertIn("./scripts/conformance/edr/run-cite-edr-tests.sh", workflow)


if __name__ == "__main__":
    unittest.main()
