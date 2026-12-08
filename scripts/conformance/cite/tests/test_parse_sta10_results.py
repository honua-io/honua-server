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
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


def build_xml(overrides: dict[str, tuple[str, str | None, str | None]] | None = None, *, config_fail: bool = False) -> str:
    overrides = overrides or {}
    groups = [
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

    passed = failed = skipped = 0
    tests_xml = []
    for test_name, class_name, methods in groups:
        method_xml = []
        cfg_status = "FAIL" if (config_fail and test_name == "Conformance Level 2") else "PASS"
        method_xml.append(
            f'<test-method is-config="true" name="obtainTestSubject" status="{cfg_status}" />'
        )
        for method in methods:
            key = f"{class_name}#{method}"
            status, exc_cls, exc_msg = overrides.get(key, ("PASS", None, None))
            if status == "PASS":
                passed += 1
            elif status == "FAIL":
                failed += 1
            else:
                skipped += 1
            exc_block = ""
            if exc_cls is not None:
                exc_block = f'<exception class="{exc_cls}"><message><![CDATA[{exc_msg or ""}]]></message></exception>'
            method_xml.append(
                f'<test-method name="{method}" status="{status}">{exc_block}</test-method>'
            )
        tests_xml.append(
            f'<test name="{test_name}"><class name="{class_name}">{"".join(method_xml)}</class></test>'
        )

    total = passed + failed + skipped
    return (
        f'<?xml version="1.0" encoding="UTF-8"?>'
        f'<testng-results ignored="0" total="{total}" passed="{passed}" failed="{failed}" skipped="{skipped}">'
        f'<suite name="sta10-1.5">{"".join(tests_xml)}</suite></testng-results>'
    )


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


class Sta10ParserTests(unittest.TestCase):
    def evaluate(self, xml_text: str, profile: str = "default") -> dict:
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "testng-results.xml"
            xml_path.write_text(xml_text, encoding="utf-8")
            result_file, methods, raw, errors = MODULE.parse_testng(xml_path)
            return MODULE.evaluate(result_file, methods, raw, errors, profile, BASELINE)

    def test_default_profile_passes_with_exact_known_upstream_defects(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES), profile="default")
        self.assertTrue(report["passed"])
        self.assertEqual(report["evaluated"], {"total": 20, "passed": 20, "failed": 0, "skipped": 0, "canttell": 0})
        self.assertEqual(report["raw"], {"total": 22, "passed": 20, "failed": 2, "skipped": 0, "canttell": 0})
        self.assertEqual(len(report["knownUpstreamDefects"]), 2)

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
            for m in (
                "checkQueriesPriorityOrdering",
                "readEntitiesWithCountQO",
                "readEntitiesWithExpandQO",
                "readEntitiesWithFilterQO",
                "readEntitiesWithOrderbyQO",
                "readEntitiesWithSelectQO",
                "readEntitiesWithSkipQO",
                "readEntitiesWithTopQO",
            )
        }
        report = self.evaluate(build_xml(overrides), profile="cud")
        self.assertTrue(report["passed"])
        self.assertEqual(report["evaluated"], {"total": 14, "passed": 14, "failed": 0, "skipped": 0, "canttell": 0})

    def test_strict_profile_requires_all_22_tests(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES), profile="strict")
        self.assertFalse(report["passed"])
        self.assertEqual(report["evaluated"]["failed"], 2)

        all_green = self.evaluate(build_xml(), profile="strict")
        self.assertTrue(all_green["passed"])
        self.assertEqual(all_green["evaluated"]["passed"], 22)

    def test_config_failure_in_selected_level_fails_closed(self) -> None:
        report = self.evaluate(build_xml(UPSTREAM_DEFECT_OVERRIDES, config_fail=True), profile="default")
        self.assertFalse(report["passed"])
        self.assertTrue(any("obtainTestSubject" in err for err in report["errors"]))


if __name__ == "__main__":
    unittest.main()
