import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "parse_sta10_results.py"
BASELINE = json.loads((ROOT / "sta10-baseline.json").read_text(encoding="utf-8"))

SPEC = importlib.util.spec_from_file_location("parse_sta10_results", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

STA10_GROUPS = [
    (
        "Conformance Level 1",
        "org.opengis.cite.sta10.sensingCore.Capability1Tests",
        [
            "checkResourcePaths",
            "checkServiceRootUri",
            "readEntitiesAndCheckResponse",
            "readEntityAndCheckResponse",
            "readNonexistentEntity",
            "readPropertyOfEntityAndCheckResponse",
        ],
    ),
    (
        "Conformance Level 2",
        "org.opengis.cite.sta10.createUpdateDelete.Capability2Tests",
        [
            "createEntities",
            "createEntitiesWithDeepInsert",
            "createInvalidEntities",
            "createInvalidEntitiesWithDeepInsert",
            "deleteEntities",
            "deleteNoneexistentEntities",
            "invalidPatchEntities",
            "patchEntities",
        ],
    ),
    (
        "Conformance Level 3",
        "org.opengis.cite.sta10.filteringExtension.Capability3Tests",
        [
            "checkQueriesPriorityOrdering",
            "readEntitiesWithCountQO",
            "readEntitiesWithExpandQO",
            "readEntitiesWithFilterQO",
            "readEntitiesWithOrderbyQO",
            "readEntitiesWithSelectQO",
            "readEntitiesWithSkipQO",
            "readEntitiesWithTopQO",
        ],
    ),
]

UPSTREAM_DEFECT_OVERRIDES = {
    "org.opengis.cite.sta10.filteringExtension.Capability3Tests#checkQueriesPriorityOrdering": (
        "FAIL",
        "java.lang.AssertionError",
        'An Exception occurred during testing!:\nJSONObject["result"] is not a string (class java.lang.Integer : 6).',
    ),
    "org.opengis.cite.sta10.filteringExtension.Capability3Tests#readEntitiesWithFilterQO": (
        "FAIL",
        "java.lang.IllegalArgumentException",
        'Invalid format: "null"',
    ),
}


def _render_method(method: str, entry: tuple[str, str | None, str | None]) -> str:
    status, exc_cls, exc_msg = entry
    exc_block = (
        f'<exception class="{exc_cls}"><message><![CDATA[{exc_msg or ""}]]></message></exception>'
        if exc_cls is not None
        else ""
    )
    return f'<test-method name="{method}" status="{status}">{exc_block}</test-method>'


def _render_suite(
    overrides: dict[str, tuple[str, str | None, str | None]],
    failing_config_level: str | None = None,
) -> str:
    counts = {"PASS": 0, "FAIL": 0, "SKIP": 0}
    tests_xml: list[str] = []
    for test_name, class_name, methods in STA10_GROUPS:
        cfg_status = "FAIL" if failing_config_level == test_name else "PASS"
        method_xml = [f'<test-method is-config="true" name="obtainTestSubject" status="{cfg_status}" />']
        for method in methods:
            entry = overrides.get(f"{class_name}#{method}", ("PASS", None, None))
            counts["PASS" if entry[0] == "PASS" else "FAIL" if entry[0] == "FAIL" else "SKIP"] += 1
            method_xml.append(_render_method(method, entry))
        tests_xml.append(f'<test name="{test_name}"><class name="{class_name}">{"".join(method_xml)}</class></test>')
    total = sum(counts.values())
    return (
        '<?xml version="1.0" encoding="UTF-8"?>'
        f'<testng-results ignored="0" total="{total}" passed="{counts["PASS"]}" failed="{counts["FAIL"]}" skipped="{counts["SKIP"]}">'
        f'<suite name="sta10-1.5">{"".join(tests_xml)}</suite></testng-results>'
    )


def build_xml(overrides: dict[str, tuple[str, str | None, str | None]] | None = None) -> str:
    return _render_suite(overrides or {})


def build_xml_with_level2_config_failure(
    overrides: dict[str, tuple[str, str | None, str | None]] | None = None,
) -> str:
    return _render_suite(overrides or {}, failing_config_level="Conformance Level 2")


class Sta10ParserTests(unittest.TestCase):
    def evaluate(self, xml_text: str, profile: str = "default") -> dict:
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "testng-results.xml"
            xml_path.write_text(xml_text, encoding="utf-8")
            parsed = MODULE.parse_testng(xml_path)
            return MODULE.evaluate(MODULE.EvalRequest(parsed=parsed, profile=profile, baseline=BASELINE))

    def test_default_profile_passes_with_exact_known_upstream_defects(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES), profile="default")
        self.assertTrue(report["passed"])
        self.assertEqual(
            report["evaluated"],
            {"total": 20, "passed": 20, "failed": 0, "knownUpstreamFailed": 2, "skipped": 0, "canttell": 0},
        )
        self.assertEqual(report["raw"], {"total": 22, "passed": 20, "failed": 2, "skipped": 0, "canttell": 0})
        self.assertEqual(len(report["knownUpstreamDefects"]), 2)
        summary = MODULE.render_summary(report, MODULE.RenderMeta("http://honua/sta/v1.1", "v1", "test"))
        self.assertIn("- **Known Upstream Failures**: 2", summary)
        self.assertIn("2 documented upstream ETS failure", summary)

    def test_default_profile_fails_closed_when_known_defect_has_different_error(self) -> None:
        overrides = dict(UPSTREAM_DEFECT_OVERRIDES)
        overrides["org.opengis.cite.sta10.filteringExtension.Capability3Tests#checkQueriesPriorityOrdering"] = (
            "FAIL",
            "java.lang.AssertionError",
            "The query order of execution is not correct. The expected count is 6, but the service returned 9",
        )
        report = self.evaluate(build_xml(overrides), profile="default")
        self.assertFalse(report["passed"])
        self.assertEqual(report["evaluated"]["failed"], 1)
        self.assertEqual(len(report["unexpectedFailures"]), 1)

    def test_default_profile_fails_when_required_test_regresses(self) -> None:
        overrides = dict(UPSTREAM_DEFECT_OVERRIDES)
        overrides["org.opengis.cite.sta10.createUpdateDelete.Capability2Tests#patchEntities"] = (
            "FAIL",
            "java.lang.AssertionError",
            "PATCH failed",
        )
        report = self.evaluate(build_xml(overrides), profile="default")
        self.assertFalse(report["passed"])
        self.assertEqual(report["evaluated"]["failed"], 1)

    def test_cud_profile_passes_levels_1_and_2_when_level_3_skipped(self) -> None:
        overrides = {
            f"org.opengis.cite.sta10.filteringExtension.Capability3Tests#{m}": ("SKIP", None, None)
            for m in STA10_GROUPS[2][2]
        }
        report = self.evaluate(build_xml(overrides), profile="cud")
        self.assertTrue(report["passed"])
        self.assertEqual(
            report["evaluated"],
            {"total": 14, "passed": 14, "failed": 0, "knownUpstreamFailed": 0, "skipped": 0, "canttell": 0},
        )

    def test_strict_profile_requires_all_22_tests(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES), profile="strict")
        self.assertFalse(report["passed"])
        self.assertEqual(report["evaluated"]["failed"], 2)
        self.assertEqual(report["evaluated"]["knownUpstreamFailed"], 0)

        all_green = self.evaluate(build_xml(), profile="strict")
        self.assertTrue(all_green["passed"])
        self.assertEqual(all_green["evaluated"]["passed"], 22)
        self.assertEqual(all_green["evaluated"]["knownUpstreamFailed"], 0)

    def test_strict_profile_fails_when_baseline_required_tests_are_missing(self) -> None:
        truncated_xml = (
            '<?xml version="1.0" encoding="UTF-8"?>'
            '<testng-results ignored="0" total="1" passed="1" failed="0" skipped="0">'
            '<suite name="sta10-1.5">'
            '<test name="Conformance Level 1">'
            '<class name="org.opengis.cite.sta10.sensingCore.Capability1Tests">'
            '<test-method name="checkResourcePaths" status="PASS" />'
            '</class></test></suite></testng-results>'
        )
        report = self.evaluate(truncated_xml, profile="strict")
        self.assertFalse(report["passed"])
        self.assertTrue(any("Missing baseline required tests:" in err for err in report["errors"]))

    def test_config_failure_in_selected_level_fails_closed(self) -> None:
        report = self.evaluate(build_xml_with_level2_config_failure(UPSTREAM_DEFECT_OVERRIDES), profile="default")
        self.assertFalse(report["passed"])
        self.assertTrue(any("obtainTestSubject" in err for err in report["errors"]))

    def test_profile_disposition_reports_sta10_subset_and_refuses_version_relabeling(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES), profile="default")
        disposition = report["profileDisposition"]
        self.assertEqual(disposition["etsSpecVersion"], "1.0")
        self.assertEqual(disposition["targetEndpointVersion"], "1.1")
        self.assertFalse(disposition["certifiesTargetVersion"])
        self.assertTrue(disposition["provesCompatibilitySubset"])

        mislabeled = json.loads(json.dumps(BASELINE))
        mislabeled["profileDisposition"]["certifiesTargetVersion"] = True
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "testng-results.xml"
            xml_path.write_text(build_xml(UPSTREAM_DEFECT_OVERRIDES), encoding="utf-8")
            parsed = MODULE.parse_testng(xml_path)
            bad = MODULE.evaluate(MODULE.EvalRequest(parsed=parsed, profile="default", baseline=mislabeled))
        self.assertFalse(bad["passed"])
        self.assertTrue(any("cannot certify STA 1.1" in err for err in bad["errors"]))


if __name__ == "__main__":
    unittest.main()
