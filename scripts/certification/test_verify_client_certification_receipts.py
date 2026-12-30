"""Tests for the bounded 2026.1 external-client certification verdict.

Two kinds of evidence live here.

*Real fixture, independently computed expectation.* The contract-tier and
release-tier suites run against the committed frozen mirror
(``certification/client-protocol-requirements.v1.json``) and the committed baseline
envelopes under ``tests/baselines/client-compat/``. The expected verdict is not a
snapshot of what the verifier prints: it is recomputed here from the raw governed
denominator fields and the raw ``expected-pairs.json`` contract, and asserted cell
by cell, including the exact client versions and surfaces involved.

*Constructed receipts for every fail-closed path.* One test per reason code, each
built from a receipt that satisfies every other rule, so a test that goes green
proves the named rule is the thing that failed.
"""
from __future__ import annotations

import copy
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

VERIFIER = Path(__file__).with_name("verify-client-certification-receipts.py")
_SPEC = importlib.util.spec_from_file_location("verify_client_certification_receipts", VERIFIER)
assert _SPEC and _SPEC.loader
module = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(module)

ROOT = module.repository_root(VERIFIER.parent)
MIRROR = json.loads((ROOT / module.REQUIREMENTS_RELATIVE_PATH).read_text(encoding="utf-8"))
EXPECTED_PAIRS = json.loads(
    (ROOT / "tests/baselines/client-compat/expected-pairs.json").read_text(encoding="utf-8"))

CANDIDATE_SHA = "a" * 40
PRODUCER_SHA = "c" * 40
CANDIDATE_DIGEST = "sha256:" + "b" * 64


def candidate(**overrides) -> dict:
    value = {
        "source_sha": CANDIDATE_SHA,
        "image_digest": CANDIDATE_DIGEST,
        "cut_at": module.parse_timestamp("2026-09-01T00:00:00Z", "cut_at"),
        "producer_source_sha": PRODUCER_SHA,
    }
    value.update(overrides)
    return value


def requirement(**overrides) -> dict:
    """One governed row, shaped exactly like the denominator's rows."""
    value = {
        "capability_key": "serve.ogc-api-features",
        "surface": "ogc-features",
        "operation": "collections",
        "maturity": "supported",
        "canonical_client": "OWSLib",
        "client_lane": "py-owslib",
        "client_version": "0.36.0",
        "deployment_target": "local-docker",
        "required_tier": "nightly",
        "licensed": False,
        "addressable_by_client": True,
        "scenario_facets": ["positive"],
        "contract_revision": "config-v1",
        "auth_policy_revision": "anonymous-v1",
        "fixture_revision": "docker/client-compat/seed.sql@{source_sha}",
        "test_ids": ["CERT-DISC-01"],
        "receiptBinding": {
            "status": "implemented",
            "producerBinding": {"status": "present", "producer": None,
                                "reasonCode": None, "reason": None},
            "denominatorJoin": {"status": "joinable", "testIds": ["CERT-DISC-01"],
                                "reasonCode": None, "reason": None},
        },
    }
    value.update(overrides)
    return value


def requirements_document(*rows) -> dict:
    return {
        "schema": module.SCHEMA,
        "revision": "test-revision.1",
        "requirements_source_revision": "d" * 40,
        "requirements_source_denominator_revision": "test-denominator.1",
        "receiptContract": copy.deepcopy(MIRROR["receiptContract"]),
        "requirements": [copy.deepcopy(row) for row in rows],
    }


def full_requirements_document(*rows) -> dict:
    return {
        "schema": "honua.protocol-certification-requirements/v1",
        "requirements": [
            {key: copy.deepcopy(value) for key, value in row.items() if key != "receiptBinding"}
            for row in rows
        ],
    }


def envelope(**overrides) -> dict:
    """A receipt that satisfies every governed rule for ``requirement()``."""
    value = {
        "schema_version": "1.0",
        "run_id": "20260902T101500Z",
        "run_date": "2026-09-02T10:15:00Z",
        "server_commit": CANDIDATE_SHA,
        "producer_source_sha": PRODUCER_SHA,
        "image_digest": CANDIDATE_DIGEST,
        "fixture_revision": f"docker/client-compat/seed.sql@{CANDIDATE_SHA}",
        "server_config_revision": "config-v1",
        "auth_policy_revision": "anonymous-v1",
        "client_id": "OWSLib",
        "runner_lane": "py-owslib",
        "client_version": "0.36.0",
        "protocol": "ogc-features",
        "protocol_version": "1.0",
        "protocol_profile": "core",
        "environment": "local-docker",
        "deployment_target": "local-docker",
        "results": [{
            "test_case_id": "CERT-DISC-01",
            "status": "pass",
            "notes": "OWSLib discovered the governed collection.",
            "performed_by": "OWSLib",
            "request_url": "https://candidate.test/collections",
            "exercised_capabilities": ["positive"],
        }],
    }
    value.update(overrides)
    return value


def only_verdict(rows, receipts, **candidate_overrides) -> dict:
    verdicts = module.verify_release(
        requirements_document(*rows), receipts, candidate(**candidate_overrides))
    assert len(verdicts) == 1, verdicts
    return verdicts[0]


def blocker_codes(verdict: dict) -> list[str]:
    return [blocker["reason_code"] for blocker in verdict["blockers"]]


class ReleaseJoinTests(unittest.TestCase):
    def test_a_fully_governed_receipt_passes(self):
        verdict = only_verdict([requirement()], [("py-owslib-ogc-features.cert.json", envelope())])
        self.assertEqual("pass", verdict["result"])
        self.assertEqual([], verdict["blockers"])
        self.assertEqual(
            "ogc-features|collections|OWSLib|0.36.0|local-docker", verdict["cell"])

    def test_cli_refuses_a_failed_observation_after_a_valid_pass(self):
        # Exercise the actual JSON-file -> CLI -> process exit/report boundary.
        # This is a verifier fixture, not a claim that an external client ran.
        # The expected result follows from two conflicting observations of one
        # exact cell; it is not copied from the verifier's current output.
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            receipts = root / "receipts"
            receipts.mkdir()
            requirements_path = root / "requirements.json"
            requirements_path.write_text(json.dumps(requirements_document(requirement())), encoding="utf-8")
            raw = envelope()
            raw["extensions"] = [{**raw["results"][0], "status": "fail"}]
            (receipts / "conflicting.cert.json").write_text(json.dumps(raw), encoding="utf-8")
            report_path = root / "report.json"
            completed = subprocess.run([
                sys.executable, str(VERIFIER), "--mode", "release",
                "--requirements", str(requirements_path), "--receipts", str(receipts),
                "--source-sha", CANDIDATE_SHA, "--image-digest", CANDIDATE_DIGEST,
                "--producer-source-sha", PRODUCER_SHA, "--cut-at", "2026-09-01T00:00:00Z",
                "--output", str(report_path),
            ], capture_output=True, text=True, check=False)
            self.assertEqual(1, completed.returncode, completed.stdout + completed.stderr)
            report = json.loads(report_path.read_text(encoding="utf-8"))
            self.assertEqual({"pass": 0, "fail": 1, "skip": 0}, report["summary"]["byResult"])
            self.assertFalse(report["summary"]["green"])
            self.assertEqual("cell-failed", report["cells"][0]["reason_code"])
            self.assertEqual(CANDIDATE_SHA, report["candidate"]["source_sha"])
            self.assertEqual(CANDIDATE_DIGEST, report["candidate"]["image_digest"])
            self.assertEqual("OWSLib", report["cells"][0]["canonical_client"])
            self.assertEqual("0.36.0", report["cells"][0]["client_version"])
            self.assertEqual("local-docker", report["cells"][0]["deployment_target"])
    def test_extension_results_can_satisfy_a_governed_cell(self):
        # NB-* extension IDs live in a separate array; the governed consumer reads
        # both, so a denominator row bound to one must resolve here too.
        raw = envelope(results=[], extensions=[{
            "test_case_id": "CERT-DISC-01", "status": "pass",
            "performed_by": "OWSLib", "request_url": "https://candidate.test/collections",
            "exercised_capabilities": ["positive"],
        }])
        verdict = only_verdict([requirement()], [("py-owslib-ogc-features.cert.json", raw)])
        self.assertEqual("pass", verdict["result"])


class FailClosedTests(unittest.TestCase):
    def assert_blocked(self, code: str, receipts, rows=None, **candidate_overrides):
        verdict = only_verdict(rows or [requirement()], receipts, **candidate_overrides)
        self.assertIn(code, blocker_codes(verdict), verdict)
        self.assertNotEqual("pass", verdict["result"])
        return verdict

    def test_missing_receipt_is_a_skip_not_a_pass(self):
        verdict = self.assert_blocked("missing-envelope", [])
        self.assertEqual("skip", verdict["result"])

    def test_wrong_lane_does_not_satisfy_the_cell(self):
        raw = envelope(runner_lane="py-geopandas")
        self.assert_blocked("missing-envelope", [("other.cert.json", raw)])

    def test_wrong_client_version_does_not_satisfy_the_cell(self):
        raw = envelope(client_version="0.35.0")
        self.assert_blocked("missing-envelope", [("other.cert.json", raw)])

    def test_wrong_surface_does_not_satisfy_the_cell(self):
        raw = envelope(protocol="wfs")
        self.assert_blocked("missing-envelope", [("other.cert.json", raw)])

    def test_a_skipped_cell_fails_closed(self):
        raw = envelope(results=[{
            **envelope()["results"][0], "status": "skip", "request_url": None}])
        verdict = self.assert_blocked("cell-skipped", [("a.cert.json", raw)])
        self.assertEqual("skip", verdict["result"])

    def test_unfiltered_wfs_extension_cannot_replace_required_filtering(self):
        filtering = requirement(surface="wfs", operation="filter", test_ids=["CERT-QFLT-01"])
        retrieval = requirement(surface="wfs", operation="unfiltered", test_ids=["JS-EXT-OL-WFS-GETFEATURE-01"])
        raw = envelope(protocol="wfs", results=[{
            **envelope()["results"][0], "test_case_id": "CERT-QFLT-01", "status": "skip"}], extensions=[{
            **envelope()["results"][0], "test_case_id": "JS-EXT-OL-WFS-GETFEATURE-01", "status": "pass"}])
        verdicts = module.verify_release(requirements_document(filtering, retrieval), [("wfs.cert.json", raw)], candidate())
        by_operation = {row["operation"]: row for row in verdicts}
        self.assertEqual("pass", by_operation["unfiltered"]["result"])
        self.assertNotEqual("pass", by_operation["filter"]["result"])
        self.assertIn("cell-skipped", blocker_codes(by_operation["filter"]))

    def test_a_failed_cell_fails(self):
        raw = envelope(results=[{**envelope()["results"][0], "status": "fail"}])
        verdict = self.assert_blocked("cell-failed", [("a.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])

    def test_a_source_built_server_cannot_certify(self):
        raw = envelope(image_digest="local-build")
        self.assert_blocked("source-built-candidate", [("a.cert.json", raw)])

    def test_an_unresolvable_server_commit_is_source_built(self):
        raw = envelope(server_commit="1.0.0+local")
        self.assert_blocked("source-built-candidate", [("a.cert.json", raw)])

    def test_a_different_image_digest_is_a_mismatch(self):
        raw = envelope(image_digest="sha256:" + "e" * 64)
        self.assert_blocked("candidate-digest-mismatch", [("a.cert.json", raw)])

    def test_a_different_server_commit_is_a_mismatch(self):
        raw = envelope(server_commit="f" * 40)
        self.assert_blocked("candidate-sha-mismatch", [("a.cert.json", raw)])

    def test_an_untrusted_producer_sha_is_rejected(self):
        raw = envelope(producer_source_sha="9" * 40)
        self.assert_blocked("producer-sha-mismatch", [("a.cert.json", raw)])

    def test_an_observation_before_the_cut_is_stale(self):
        raw = envelope(run_date="2026-08-31T23:59:59Z")
        self.assert_blocked("stale-observation", [("a.cert.json", raw)])

    def test_a_foreign_fixture_revision_is_rejected(self):
        raw = envelope(fixture_revision="sha256:" + "1" * 64)
        self.assert_blocked("revision-mismatch", [("a.cert.json", raw)])

    def test_a_foreign_auth_policy_revision_is_rejected(self):
        raw = envelope(auth_policy_revision="anonymous-v2")
        self.assert_blocked("revision-mismatch", [("a.cert.json", raw)])

    def test_a_missing_envelope_binding_is_named(self):
        raw = envelope()
        del raw["auth_policy_revision"]
        verdict = self.assert_blocked("receipt-field-missing", [("a.cert.json", raw)])
        self.assertIn("auth_policy_revision", verdict["blockers"][0]["reason"])

    def test_the_hyphenated_not_applicable_token_is_not_governed(self):
        # The lanes write "not-applicable"; the governed vocabulary is
        # "not_applicable". The consumer rejects the whole receipt rather than
        # reinterpreting the token, so this must never be silently tolerated.
        raw = envelope(results=[{**envelope()["results"][0], "status": "not-applicable"}])
        self.assert_blocked("status-not-governed", [("a.cert.json", raw)])

    def test_a_result_without_request_provenance_is_rejected(self):
        raw = envelope(results=[{
            key: value for key, value in envelope()["results"][0].items()
            if key != "request_url"}])
        self.assert_blocked("provenance-missing", [("a.cert.json", raw)])

    def test_a_generic_probe_cannot_stand_in_for_the_client(self):
        raw = envelope(results=[{**envelope()["results"][0], "performed_by": "curl"}])
        self.assert_blocked("provenance-missing", [("a.cert.json", raw)])

    def test_a_credentialled_request_url_is_rejected(self):
        raw = envelope(results=[{
            **envelope()["results"][0], "request_url": "https://u:p@candidate.test/collections"}])
        self.assert_blocked("provenance-missing", [("a.cert.json", raw)])

    def test_a_pass_cannot_claim_facets_it_did_not_exercise(self):
        row = requirement(scenario_facets=["positive", "invalid-credential"])
        self.assert_blocked("facets-not-exercised", [("a.cert.json", envelope())], rows=[row])

    def test_two_producers_claiming_one_cell_are_ambiguous(self):
        receipts = [("a.cert.json", envelope()), ("b.cert.json", envelope())]
        verdict = self.assert_blocked("ambiguous-cell", receipts)
        self.assertEqual("fail", verdict["result"])

    def test_rejected_receipt_claiming_same_cell_as_admitted_pass_fails_closed(self):
        base = envelope()["results"][0]
        cases = (
            ("stale-observation", envelope(run_date="2026-08-31T23:59:59Z")),
            ("candidate-digest-mismatch", envelope(image_digest="sha256:" + "e" * 64)),
            ("provenance-missing", envelope(results=[{**base, "performed_by": "curl"}])),
            ("status-not-governed", envelope(results=[{**base, "status": "not-applicable"}])),
            ("malformed-envelope", envelope(results="not-a-list")),
            ("unresolved-result", envelope(results=[{**base, "test_case_id": "UNKNOWN-CASE-01"}])),
        )
        for code, bad in cases:
            for pair in ([("a.cert.json", envelope()), ("b.cert.json", bad)],
                         [("b.cert.json", bad), ("a.cert.json", envelope())]):
                with self.subTest(code=code, first=pair[0][0]):
                    verdict = only_verdict([requirement()], pair)
                    self.assertEqual("fail", verdict["result"])
                    self.assertTrue({code, "ambiguous-cell"}.issubset(blocker_codes(verdict)))

    def test_rejected_receipt_for_other_identity_does_not_block_admitted_pass(self):
        for identity in ({"client_version": "0.35.0"}, {"deployment_target": "cloud-aws"}):
            with self.subTest(identity=identity):
                bad = envelope(**identity, image_digest="sha256:" + "e" * 64)
                verdict = only_verdict([requirement()], [("a.cert.json", envelope()), ("o.cert.json", bad)])
                self.assertEqual(("pass", []), (verdict["result"], verdict["blockers"]))

    def test_rejected_receipt_for_sibling_cell_in_same_tuple_does_not_fail_unrelated_pass(self):
        shared = dict(client_lane="gdal", surface="ogc", client_version="3.8.4")
        cov = requirement(canonical_client="GDAL", operation="coverage", test_ids=["cert/gdal/cov"], **shared)
        feat = requirement(canonical_client="GDAL/OGR", operation="features", test_ids=["cert/ogr/feat"], **shared)
        base = envelope()["results"][0]
        good = envelope(client_id="GDAL/OGR", runner_lane="gdal", protocol="ogc", client_version="3.8.4",
                        results=[{**base, "test_case_id": "cert/ogr/feat", "performed_by": "GDAL/OGR"}])
        bad = envelope(client_id="GDAL", runner_lane="gdal", protocol="ogc", client_version="3.8.4",
                       image_digest="sha256:" + "e" * 64,
                       results=[{**base, "test_case_id": "cert/gdal/cov", "performed_by": "GDAL"}])
        by_op = {v["operation"]: v for v in module.verify_release(
            requirements_document(cov, feat), [("ogr.cert.json", good), ("cov.cert.json", bad)], candidate())}
        self.assertEqual(("fail", ["candidate-digest-mismatch"]), (by_op["coverage"]["result"], blocker_codes(by_op["coverage"])))
        self.assertEqual(("pass", []), (by_op["features"]["result"], by_op["features"]["blockers"]))

    def test_a_row_without_test_ids_can_never_be_joined(self):
        row = requirement(test_ids=[])
        row["receiptBinding"]["denominatorJoin"] = {
            "status": "unjoinable", "testIds": [],
            "reasonCode": "denominator-has-no-test-ids", "reason": "no test_ids"}
        verdict = self.assert_blocked(
            "denominator-unjoinable", [("a.cert.json", envelope())], rows=[row])
        self.assertEqual("skip", verdict["result"])

    def test_every_defect_is_reported_not_just_the_first(self):
        raw = envelope(image_digest="sha256:" + "e" * 64, auth_policy_revision="anonymous-v2")
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])
        self.assertEqual(
            ["candidate-digest-mismatch", "revision-mismatch"], sorted(blocker_codes(verdict)))


class WholeReceiptAdmissionTests(unittest.TestCase):
    """The consumer refuses an entire receipt on one bad row; so does this."""

    def test_a_valid_result_cannot_be_salvaged_from_a_rejected_receipt(self):
        # The receipt carries a perfectly good result for the governed cell *and* a
        # second result with an ungoverned status. Joining only the matching result
        # would certify the cell from evidence the consumer would have thrown away.
        raw = envelope(results=[
            envelope()["results"][0],
            {**envelope()["results"][0], "test_case_id": "CERT-CONN-01",
             "status": "not-applicable"},
        ])
        row = requirement(test_ids=["CERT-DISC-01", "CERT-CONN-01"])
        verdict = only_verdict([row], [("a.cert.json", raw)])

        self.assertEqual("fail", verdict["result"])
        self.assertIn("status-not-governed", blocker_codes(verdict))
        self.assertIn("the whole receipt was refused", verdict["blockers"][0]["reason"])

    def test_an_off_candidate_receipt_is_refused_before_any_cell_joins(self):
        raw = envelope(image_digest="sha256:" + "e" * 64)
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])

        self.assertEqual("fail", verdict["result"])
        self.assertIn("candidate-digest-mismatch", blocker_codes(verdict))

    def test_admission_reports_every_defect_in_the_receipt(self):
        raw = envelope(image_digest="sha256:" + "e" * 64, auth_policy_revision="anonymous-v2")
        _, rejected = module.admit_receipts(
            requirements_document(requirement()), [("a.cert.json", raw)], candidate())

        codes = sorted(defect.partition(": ")[0] for defect in rejected["a.cert.json"])
        self.assertEqual(["candidate-digest-mismatch", "revision-mismatch"], codes)

    def test_an_unresolved_result_rejects_the_whole_receipt(self):
        # The local mirror cannot assume the full denominator admits this result.
        # The governed consumer requires exactly one match for every observation.
        raw = envelope(results=[
            envelope()["results"][0],
            {"test_case_id": "CERT-QFLT-01", "status": "pass", "performed_by": "OWSLib",
             "request_url": "https://candidate.test/items?limit=1",
             "exercised_capabilities": ["positive"]},
        ])
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])
        self.assertIn("unresolved-result", blocker_codes(verdict))

    def test_conflicting_observations_cannot_hide_behind_a_pass(self):
        # Independent contract: any failure dominates; otherwise any skip blocks
        # a pass. Multiple passing tests for one operation are legitimate. Array
        # order, test ID aliases and array placement cannot choose the verdict.
        for status in ("pass", "fail", "skip"):
            for reverse in (False, True):
                for extension in (False, True):
                    for alias in (False, True):
                        with self.subTest(status=status, reverse=reverse, extension=extension, alias=alias):
                            row = requirement(test_ids=["CERT-DISC-01", "CERT-CONN-01"])
                            raw = envelope()
                            first = raw["results"][0]
                            second = {**first, "status": status,
                                      "test_case_id": "CERT-CONN-01" if alias else "CERT-DISC-01"}
                            observations = [second, first] if reverse else [first, second]
                            raw["results"] = observations[:1] if extension else observations
                            raw["extensions"] = observations[1:] if extension else []
                            verdict = only_verdict([row], [("a.cert.json", raw)])
                            self.assertEqual(status, verdict["result"])
                            codes = [] if status == "pass" else [
                                "cell-failed" if status == "fail" else "cell-skipped"]
                            self.assertEqual(codes, blocker_codes(verdict))

    def test_malformed_extensions_reject_the_whole_receipt_without_crashing(self):
        for value in (None, 7, {}, "not-an-array"):
            with self.subTest(value=value):
                verdict = only_verdict([requirement()], [("a.cert.json", envelope(extensions=value))])
                self.assertEqual("fail", verdict["result"])
                self.assertIn("malformed-envelope", blocker_codes(verdict))

    def test_inapplicable_result_still_requires_a_test_id(self):
        raw = envelope(extensions=[{"status": "not_applicable"}])
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])
        self.assertIn("malformed-envelope", blocker_codes(verdict))

    def test_plain_http_cannot_substantiate_a_tls_facet(self):
        row = requirement(scenario_facets=["positive", "tls"])
        raw = envelope()
        raw["results"][0].update(request_url="http://candidate.test/collections",
                                  exercised_capabilities=["positive", "tls"])
        verdict = only_verdict([row], [("a.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])
        self.assertIn("provenance-missing", blocker_codes(verdict))
        raw["results"][0]["request_url"] = "https://candidate.test/collections"
        self.assertEqual("pass", only_verdict([row], [("a.cert.json", raw)])["result"])

    def test_malformed_request_url_rejects_the_whole_receipt_without_crashing(self):
        raw = envelope()
        raw["results"][0]["request_url"] = "https://[invalid/collections"
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])
        self.assertIn("provenance-missing", blocker_codes(verdict))

    def test_a_result_claiming_two_governed_rows_is_ambiguous(self):
        rows = [
            requirement(),
            requirement(operation="items", capability_key="serve.ogc-api-features.items"),
        ]
        _, rejected = module.admit_receipts(
            requirements_document(*rows), [("a.cert.json", envelope())], candidate())

        self.assertIn("a.cert.json", rejected)
        self.assertTrue(any(
            defect.startswith("ambiguous-resolution") for defect in rejected["a.cert.json"]))


class DeploymentTargetTests(unittest.TestCase):
    def test_a_receipt_from_another_execution_context_cannot_certify(self):
        raw = envelope(deployment_target="cloud-aws")
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])

        self.assertEqual("fail", verdict["result"])
        self.assertEqual(["deployment-target-mismatch"], blocker_codes(verdict))
        self.assertIn("cloud-aws", verdict["blockers"][0]["reason"])

    def test_a_receipt_that_omits_its_target_is_not_admitted(self):
        raw = envelope()
        del raw["deployment_target"]
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])

        self.assertEqual("skip", verdict["result"])
        self.assertIn("missing-envelope", blocker_codes(verdict))
        admitted, rejected = module.admit_receipts(
            requirements_document(requirement()), [("a.cert.json", raw)], candidate())
        self.assertEqual([], admitted)
        self.assertTrue(any(value.startswith("receipt-field-missing:") for value in rejected["a.cert.json"]))

    def test_rejected_other_version_or_target_does_not_claim_this_cell(self):
        for identity in ({"client_version": "0.35.0"}, {"deployment_target": "cloud-aws"}):
            with self.subTest(identity=identity):
                raw = envelope(**identity)
                raw["extensions"] = [{**raw["results"][0], "test_case_id": "UNBOUND"}]
                verdict = only_verdict([requirement()], [("other.cert.json", raw)])
                self.assertEqual("skip", verdict["result"])
                self.assertEqual(["missing-envelope"], blocker_codes(verdict))


class FullDenominatorTests(unittest.TestCase):
    def setUp(self):
        self.bounded = requirement()
        self.extra = requirement(operation="items", test_ids=["CERT-QFLT-01"])
        self.raw = envelope()
        self.raw["extensions"] = [{**self.raw["results"][0], "test_case_id": "CERT-QFLT-01"}]

    def verdict(self, full, raw=None):
        return module.verify_release(
            requirements_document(self.bounded), [("full.cert.json", raw or self.raw)],
            candidate(), full)[0]

    def test_valid_full_profile_receipt_can_certify_its_bounded_cell(self):
        full = full_requirements_document(self.bounded, self.extra)
        verdict = self.verdict(full)
        self.assertEqual("pass", verdict["result"])
        self.assertEqual([], verdict["blockers"])

    def test_cli_validates_a_full_profile_receipt_and_reports_only_bounded_cells(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name, document in (
                ("bounded.json", requirements_document(self.bounded)),
                ("full.json", full_requirements_document(self.bounded, self.extra)),
                ("profile.cert.json", self.raw),
            ):
                (root / name).write_text(json.dumps(document), encoding="utf-8")
            completed = subprocess.run([
                sys.executable, str(VERIFIER), "--mode", "release",
                "--requirements", str(root / "bounded.json"),
                "--full-requirements", str(root / "full.json"), "--receipts", str(root),
                "--source-sha", CANDIDATE_SHA, "--image-digest", CANDIDATE_DIGEST,
                "--producer-source-sha", PRODUCER_SHA, "--cut-at", "2026-09-01T00:00:00Z",
                "--output", str(root / "report.json"),
            ], capture_output=True, text=True, check=False)
            self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
            report = json.loads((root / "report.json").read_text(encoding="utf-8"))
            self.assertEqual({"pass": 1, "fail": 0, "skip": 0}, report["summary"]["byResult"])
            self.assertEqual(1, report["summary"]["requiredCells"])
            self.assertEqual("collections", report["cells"][0]["operation"])

    def test_incomplete_facet_observations_are_not_combined_into_a_pass(self):
        row = requirement(scenario_facets=["positive", "auth"],
                          test_ids=["CERT-DISC-01", "CERT-AUTH-01"])
        raw = envelope()
        raw["extensions"] = [{**raw["results"][0], "test_case_id": "CERT-AUTH-01",
                              "exercised_capabilities": ["auth"]}]
        verdict = only_verdict([row], [("incomplete.cert.json", raw)])
        self.assertEqual("fail", verdict["result"])
        self.assertIn("facets-not-exercised", blocker_codes(verdict))

    def test_full_profile_receipt_is_not_assumed_valid_without_its_denominator(self):
        verdict = self.verdict(None)
        self.assertEqual("fail", verdict["result"])
        self.assertEqual(["unresolved-result"], blocker_codes(verdict))

    def test_invalid_outside_observation_rejects_even_the_valid_bounded_result(self):
        full = full_requirements_document(self.bounded, self.extra)
        self.raw["extensions"][0]["performed_by"] = "httpx"
        verdict = self.verdict(full)
        self.assertEqual("fail", verdict["result"])
        self.assertEqual(["provenance-missing"], blocker_codes(verdict))

    def test_full_denominator_cannot_rewrite_or_drop_the_bounded_contract(self):
        for rows in ([self.extra], [requirement(scenario_facets=[]), self.extra],
                     [self.bounded, self.bounded, self.extra]):
            with self.subTest(rows=rows):
                with self.assertRaisesRegex(ValueError, "preserve bounded cell"):
                    self.verdict(full_requirements_document(*rows))

    def test_full_denominator_schema_is_checked(self):
        with self.assertRaisesRegex(ValueError, "schema|must use"):
            self.verdict({"schema": "untrusted-shape", "requirements": []})


class ReceiptIdentityTests(unittest.TestCase):
    def test_same_named_receipts_in_different_directories_stay_distinct(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for producer in ("run-a", "run-b"):
                (root / producer).mkdir()
                (root / producer / "py-owslib-ogc-features.cert.json").write_text(
                    json.dumps(envelope()), encoding="utf-8")

            receipts = module.read_receipts(root)
            self.assertEqual(
                ["run-a/py-owslib-ogc-features.cert.json",
                 "run-b/py-owslib-ogc-features.cert.json"],
                sorted(name for name, _ in receipts))

            verdict = only_verdict([requirement()], receipts)
            self.assertEqual("fail", verdict["result"])
            self.assertEqual(["ambiguous-cell"], blocker_codes(verdict))


class CredentialUrlTests(unittest.TestCase):
    def test_a_plain_url_is_publishable(self):
        self.assertTrue(module.is_publishable_url("https://candidate.test/collections?limit=10"))

    def test_userinfo_credentials_are_rejected(self):
        self.assertFalse(module.is_publishable_url("https://user:secret@candidate.test/"))

    def test_query_string_credentials_are_rejected(self):
        for url in (
            "https://candidate.test/items?token=secret",
            "https://candidate.test/items?API_KEY=secret",
            "https://candidate.test/items?limit=1&access_token=secret",
        ):
            self.assertFalse(module.is_publishable_url(url), url)

    def test_a_query_credential_blocks_the_cell(self):
        raw = envelope(results=[{
            **envelope()["results"][0],
            "request_url": "https://candidate.test/collections?api_key=secret"}])
        verdict = only_verdict([requirement()], [("a.cert.json", raw)])

        self.assertEqual("fail", verdict["result"])
        self.assertIn("provenance-missing", blocker_codes(verdict))


class ReasonCodeVocabularyTests(unittest.TestCase):
    def test_reason_codes_are_closed_and_unique(self):
        self.assertEqual(len(module.REASON_CODES), len(set(module.REASON_CODES)))

    def test_an_unknown_reason_code_cannot_be_emitted(self):
        with self.assertRaises(ValueError):
            module._blocker("invented-code", "why", "honua-io/honua-server")


class RealMirrorContractTierTests(unittest.TestCase):
    """The committed mirror, verified against the real repository."""

    @classmethod
    def setUpClass(cls):
        cls.verdicts = module.verify_contract(MIRROR, ROOT)
        cls.by_cell = {verdict["cell"]: verdict for verdict in cls.verdicts}

    def test_the_bounded_roster_is_exactly_the_fifty_two_governed_rows(self):
        self.assertEqual(52, len(self.verdicts))
        counts: dict[str, int] = {}
        for verdict in self.verdicts:
            counts[verdict["canonical_client"]] = counts.get(verdict["canonical_client"], 0) + 1
        self.assertEqual(
            {"QGIS": 22, "GDAL/OGR": 9, "MapLibre GL JS": 9, "GDAL": 7,
             "OWSLib": 4, "PySTAC-Client": 1},
            counts)

    def test_no_cell_is_certified_and_the_gate_is_red(self):
        summary = module.summarize(self.verdicts)
        self.assertFalse(summary["green"])
        self.assertEqual(0, summary["byResult"]["pass"])
        self.assertEqual(52, summary["byResult"]["skip"])

    def test_the_mirror_is_not_stale_against_the_repository(self):
        stale = [v["cell"] for v in self.verdicts if "mirror-stale" in blocker_codes(v)]
        self.assertEqual([], stale, "re-run build-client-protocol-requirements.py")

    def test_every_governed_row_declares_exactly_its_own_bounded_test_id(self):
        # honua-release#347 (denominator 2026-09-13-complete.12) published test_ids on
        # all 59 rows. Recomputed from the governed rows themselves, not from the
        # stored binding: each row names one client-cert/<client>/<surface>/<operation>
        # id and no verdict still reports the denominator as unjoinable.
        slugs = {"QGIS": "qgis", "GDAL/OGR": "gdal-ogr", "GDAL": "gdal", "MapLibre GL JS": "maplibre-gl-js",
                 "OWSLib": "owslib", "PySTAC-Client": "pystac-client"}
        for row in MIRROR["requirements"]:
            expected = f"client-cert/{slugs[row['canonical_client']]}/{row['surface']}/{row['operation']}"
            self.assertEqual([expected], row.get("test_ids"), module.cell_id(row))
        blocked = [
            v["cell"] for v in self.verdicts
            if {"denominator-unjoinable", "denominator-ambiguous"} & set(blocker_codes(v))]
        self.assertEqual([], blocked)

    def test_producer_absence_matches_the_lanes_this_repository_contracts_to_emit(self):
        # Independent recomputation straight from expected-pairs.json: a governed
        # pair this repository does not emit must be reported as an absent lane or
        # surface, and a pair it does emit must be reported as a version mismatch.
        emitted = {(pair["client_lane"], pair["protocol"])
                   for pair in EXPECTED_PAIRS["expected_pairs"] if not pair.get("nightly_only")}
        emitted_lanes = {lane for lane, _ in emitted}

        baseline_versions = {
            (envelope.get("client_lane"), envelope.get("protocol")): envelope.get("client_version")
            for path in (ROOT / "tests" / "baselines" / "client-compat").rglob("*.cert.json")
            for envelope in (json.loads(path.read_text(encoding="utf-8")),)}

        roster_cells = "".join(
            path.read_text(encoding="utf-8")
            for path in (ROOT / "certification" / "bounded-roster" / "lanes").rglob("*_cells.py"))

        expected: dict[str, str] = {}
        for row in MIRROR["requirements"]:
            pair = (row["client_lane"], row["surface"])
            if any(f'"{test_id}"' in roster_cells for test_id in row["test_ids"]):
                continue
            if row["client_lane"] not in emitted_lanes:
                expected[module.cell_id(row)] = "producer-lane-not-emitted"
            elif pair not in emitted:
                expected[module.cell_id(row)] = "producer-surface-not-emitted"
            elif baseline_versions.get(pair) != row["client_version"]:
                expected[module.cell_id(row)] = "producer-client-version-mismatch"

        reported = {
            verdict["cell"]: blocker["reason_code"]
            for verdict in self.verdicts for blocker in verdict["blockers"]
            if blocker["reason_code"].startswith("producer-")}
        self.assertEqual(expected, reported)

    def test_the_producer_half_is_owned_here_and_only_the_candidate_is_owned_by_release(self):
        owners = {blocker["reason_code"]: blocker["owner"]
                  for verdict in self.verdicts for blocker in verdict["blockers"]}
        self.assertNotIn("denominator-unjoinable", owners)
        self.assertEqual("honua-io/honua-release", owners["no-candidate"])
        for code, owner in owners.items():
            if code.startswith("producer-"):
                self.assertEqual("honua-io/honua-server", owner)

    def test_the_nightly_matrix_emits_the_expected_governed_pairs(self):
        emitted = {(pair["client_lane"], pair["protocol"])
                   for pair in EXPECTED_PAIRS["expected_pairs"]}
        governed_pairs_emitted = sorted(
            (row["client_lane"], row["surface"]) for row in MIRROR["requirements"]
            if (row["client_lane"], row["surface"]) in emitted)
        self.assertEqual(
            [("desktop-qgis", "ogc-features"), ("desktop-qgis", "wfs"),
             ("py-owslib", "ogc-api-records"), ("py-pystac", "stac")],
            governed_pairs_emitted)

    def test_those_pairs_now_join_on_the_exact_client_version_and_wait_only_for_a_candidate(self):
        # honua-release#347 recorded the QGIS ruling (3.44.13-Solothurn, no re-pin to
        # 3.40) and the py-pystac lane identity. The normalizer matches client_version
        # exactly, so the emitted and governed versions must be identical strings.
        for lane, surface, version in (("desktop-qgis", "ogc-features", "3.44.13-Solothurn"),
                                       ("desktop-qgis", "wfs", "3.44.13-Solothurn"),
                                       ("py-owslib", "ogc-api-records", "0.36.0"),
                                       ("py-pystac", "stac", "pystac=1.15.2;pystac-client=0.9.0")):
            row = next(r for r in MIRROR["requirements"]
                       if r["client_lane"] == lane and r["surface"] == surface)
            self.assertEqual(version, row["client_version"])
            self.assertEqual("present", row["receiptBinding"]["producerBinding"]["status"])
            self.assertEqual(["no-candidate"], blocker_codes(self.by_cell[module.cell_id(row)]))

    def test_the_governed_qgis_raster_surfaces_are_produced_only_by_the_roster(self):
        builder = module._load_builder(ROOT)
        for surface in ("wms",):
            row = next(r for r in MIRROR["requirements"]
                       if r["client_lane"] == "desktop-qgis" and r["surface"] == surface)
            self.assertEqual("surface-not-emitted", builder.classify_client_compat(
                row, builder.emitted_pairs(ROOT))["reasonCode"])
            self.assertEqual(builder.ROSTER_WORKFLOW_RELATIVE_PATH,
                             row["receiptBinding"]["producerBinding"]["producer"]["workflow"])

    def test_a_producer_that_stops_emitting_a_governed_pair_makes_the_mirror_stale(self):
        # Guards the recomputation itself: the contract tier must not simply echo
        # the stored binding, or a producer removed without a mirror refresh would
        # silently keep reporting it as present. This root has no roster workflow.
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "Honua.sln").write_text("", encoding="utf-8")
            (root / "scripts" / "certification").mkdir(parents=True)
            (root / "scripts" / "certification" / "build-client-protocol-requirements.py").write_bytes(
                (ROOT / "scripts" / "certification"
                 / "build-client-protocol-requirements.py").read_bytes())
            baselines = root / "tests" / "baselines" / "client-compat"
            (baselines / "gdal").mkdir(parents=True)
            (baselines / "expected-pairs.json").write_text(json.dumps({
                "expected_pairs": [{"client_lane": "gdal-cog", "protocol": "cog"}]}),
                encoding="utf-8")
            (baselines / "gdal" / "gdal-cog-cog.cert.json").write_text(json.dumps({
                "client_lane": "gdal-cog", "protocol": "cog",
                "client_version": "3.8.4"}), encoding="utf-8")

            row = next(r for r in MIRROR["requirements"]
                       if r["client_lane"] == "gdal-flatgeobuf")
            document = {**MIRROR, "requirements": [copy.deepcopy(row)]}
            verdict = module.verify_contract(document, root)[0]
            self.assertEqual("fail", verdict["result"])
            self.assertIn("mirror-stale", blocker_codes(verdict))


class RealBaselinesReleaseTierTests(unittest.TestCase):
    """The committed baseline envelopes, run through the real release join."""

    @classmethod
    def setUpClass(cls):
        cls.receipts = module.read_receipts(ROOT / "tests" / "baselines" / "client-compat")
        cls.verdicts = module.verify_release(MIRROR, cls.receipts, candidate())

    def test_no_committed_baseline_envelopes_exist_in_repo(self):
        self.assertEqual(0, len(self.receipts))

    def test_no_committed_baseline_certifies_any_governed_cell(self):
        summary = module.summarize(self.verdicts)
        self.assertFalse(summary["green"])
        self.assertEqual(0, summary["byResult"]["pass"])
        self.assertEqual(52, summary["byResult"]["skip"])

    def test_todays_baselines_carry_no_bounded_receipt_for_any_governed_cell(self):
        # The denominator now joins, so the nightly matrix baselines are judged on
        # their own: they carry per-scenario CERT-* ids, never the governed
        # client-cert/<client>/<surface>/<operation> ids, so no cell has an envelope.
        codes = {code for verdict in self.verdicts for code in blocker_codes(verdict)}
        self.assertEqual({"missing-envelope"}, codes)


class CommandLineTests(unittest.TestCase):
    def test_contract_mode_exits_non_zero_while_the_roster_is_red(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "verdict.json"
            self.assertEqual(1, module.main(["--output", str(output)]))
            report = json.loads(output.read_text(encoding="utf-8"))
            self.assertEqual("honua.client-certification-verdict/v1", report["schema"])
            self.assertEqual("contract", report["mode"])
            self.assertIsNone(report["candidate"])
            self.assertEqual(52, report["summary"]["requiredCells"])

    def test_release_mode_refuses_to_run_without_an_exact_candidate(self):
        with self.assertRaises(SystemExit) as raised:
            module.main(["--mode", "release", "--receipts", str(ROOT)])
        self.assertIn("--source-sha", str(raised.exception))

    def test_release_mode_rejects_a_non_digest_image_reference(self):
        with self.assertRaises(SystemExit) as raised:
            module.main([
                "--mode", "release", "--receipts", str(ROOT),
                "--source-sha", CANDIDATE_SHA, "--image-digest", "honua-server:latest",
                "--cut-at", "2026-09-01T00:00:00Z", "--producer-source-sha", PRODUCER_SHA])
        self.assertIn("sha256", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
