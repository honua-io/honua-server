"""Controls for admitting genuine server-backed MCP transport receipts."""

import copy
import unittest

from scripts.certification.verify_mcp_live_certification import (
    EXPECTED_SKIPPED_CONTRACTS,
    McpVerificationTarget,
    verify,
)


class McpLiveCertificationTests(unittest.TestCase):
    def setUp(self):
        self.source = "a" * 40
        self.base_url = "http://localhost:5000"
        surface = f"honua-mcp standalone → {self.base_url} (live public FeatureServer, no Honua surfaces)"
        self.report = {
            "schemaVersion": 2,
            "protocol": {"targetMode": "standalone", "backend": "live", "honuaTransport": "rest", "surface": surface},
            "provenance": {"suiteGitSha": self.source, "targetUrl": surface},
            "summary": {
                "pass": True, "failures": 0, "contractsFailed": 0, "contractsBlocked": 0,
                "toolsDiscovered": 10, "toolsRoundTripped": 8, "contractsChecked": 1, "contractsPassed": 1,
                "contractsSkipped": 0,
            },
            "contracts": [{"contract": "error-shape", "target": "tools/call", "status": "passed"}],
        }

    def check(self, report, transport="rest"):
        verify(report, McpVerificationTarget(transport=transport, base_url=self.base_url, sdk_source=self.source))

    def test_accepts_both_live_transports(self):
        for transport in ("rest", "grpc-web"):
            with self.subTest(transport=transport):
                report = copy.deepcopy(self.report)
                report["protocol"]["honuaTransport"] = transport
                self.check(report, transport)

    def test_refuses_wrong_target_source_or_outcome(self):
        controls = [
            ("protocol", "targetMode", "offline"),
            ("protocol", "backend", "mock-upstream"),
            ("protocol", "honuaTransport", "grpc-web"),
            ("protocol", "surface", "another server"),
            ("provenance", "targetUrl", "another server"),
            ("provenance", "suiteGitSha", "b" * 40),
            ("summary", "pass", False),
            ("summary", "failures", 1),
            ("summary", "contractsFailed", 1),
            ("summary", "contractsBlocked", 1),
            ("summary", "toolsRoundTripped", 0),
            ("summary", "contractsChecked", 0),
            ("summary", "contractsPassed", 2),
        ]
        for section, key, value in controls:
            with self.subTest(section=section, key=key):
                report = copy.deepcopy(self.report)
                report[section][key] = value
                with self.assertRaises(ValueError):
                    self.check(report)

    def report_with_skips(self, skipped):
        report = copy.deepcopy(self.report)
        report["summary"]["contractsSkipped"] = len(skipped)
        report["contracts"] += [
            {"contract": contract, "target": target, "status": "skipped"} for contract, target in skipped]
        return report

    def test_accepts_the_skips_of_the_standalone_surface(self):
        self.assertEqual(9, len(EXPECTED_SKIPPED_CONTRACTS))
        self.check(self.report_with_skips(sorted(EXPECTED_SKIPPED_CONTRACTS)))

    def test_accepts_fewer_skips_when_a_contract_starts_to_run(self):
        self.check(self.report_with_skips(sorted(EXPECTED_SKIPPED_CONTRACTS)[1:]))

    def test_refuses_an_unexpected_or_repeated_skip(self):
        expected = sorted(EXPECTED_SKIPPED_CONTRACTS)
        for skipped in ([*expected[1:], ("error-shape", "tools/call")], [expected[0], expected[0]]):
            with self.subTest(skipped=skipped), self.assertRaises(ValueError):
                self.check(self.report_with_skips(skipped))

    def test_refuses_a_skip_count_that_differs_from_the_listed_skips(self):
        for count in (0, 8, 10, -1, "9", None):
            report = self.report_with_skips(sorted(EXPECTED_SKIPPED_CONTRACTS))
            report["summary"]["contractsSkipped"] = count
            with self.subTest(count=count), self.assertRaises(ValueError):
                self.check(report)

    def test_refuses_a_contract_list_that_does_not_support_the_summary(self):
        passed = self.report["contracts"][0]
        for contracts in (None, [], ["error-shape"], [{**passed, "status": "failed"}], [passed, passed]):
            with self.subTest(contracts=contracts), self.assertRaises(ValueError):
                self.check({**self.report, "contracts": contracts})

    def test_refuses_missing_report_or_non_exact_source(self):
        with self.assertRaises(ValueError):
            self.check({})
        with self.assertRaises(ValueError):
            verify(self.report, McpVerificationTarget(transport="rest", base_url=self.base_url, sdk_source="trunk"))


if __name__ == "__main__":
    unittest.main()
