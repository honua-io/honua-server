# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the result checker with a small scenario list, and on the gap list of the repository."""

from __future__ import annotations

import copy
from datetime import date, datetime, timedelta, timezone
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from cases import (  # noqa: E402
    READ_PATH_PARAMETERS, SDKS, Suite, cases_for, count_problems, is_required, label, required_counts)
from check_results import (  # noqa: E402
    Exam, InvalidInput, coverage_problem, gap_list_problems, gp_matrix_problems, problem_with, read, repository_suite, stale_part)
from json_schema import load_json, schema_errors  # noqa: E402

TODAY = date(2030, 3, 15)
ANSWER_KEY = {"layers": {"points": {"count": 7}}}
COUNT = {"rowCount": {"type": "integer", "description": "Rows received"}}
SCENARIOS = {
    "version": "1.0.0",
    "scenarios": [
        {"id": "R01", "tier": "pr", "appliesTo": {"sdks": ["js", "python"], "transports": ["rest", "odata"]},
         "tierOverrides": [{"when": {"transport": "odata", "size": 100}, "tier": "nightly"}],
         "parameters": {"size": [5, 100]}, "observations": COUNT,
         "assertions": [{"actual": "rowCount", "operator": "equals", "expected": {"key": "layers.points.count"}}]},
        {"id": "W01", "tier": "pr", "appliesTo": {"sdks": ["js"], "transports": ["rest"]}, "observations": COUNT,
         "assertions": [{"actual": "rowCount", "operator": "atLeast", "expected": {"value": 1}}]},
        {"id": "R02", "tier": "candidate", "appliesTo": {"sdks": ["js"], "transports": ["rest"]}, "observations": COUNT,
         "assertions": [{"actual": "rowCount", "operator": "equals", "expected": {"value": 7}}]},
    ]}
SUPPORT = {
    "js": {"readPaths": {"rest": [], "odata": []}},
    "python": {"readPaths": {"rest": [], "odata": []}},
}


def suite_of(scenarios, support=SUPPORT, gaps=()):
    """A suite whose required counts agree with its scenario list."""
    uncounted = Suite(scenarios, support, list(gaps))
    counted = {sdk: {**entry, "requiredCases": required_counts(uncounted, sdk)} for sdk, entry in support.items()}
    return uncounted._replace(sdks=counted)


SUITE = suite_of(SCENARIOS)


def passing_run(tier="pr"):
    return {"sdk": "js", "suiteVersion": "1.0.0", "packageVersion": "1.2.3", "results": [
        {"scenario": case.scenario["id"], "transport": case.transport, "parameters": case.parameters,
         "status": "passed", "observations": {"rowCount": 7}, "durationSeconds": 0.5}
        for case in cases_for(SUITE, "js") if is_required(case, tier)]}


def gap(**changes):
    return {"sdk": "js", "scenario": "W01", "transport": "rest", "cause": "sdk",
            "ticket": "https://github.com/honua-io/honua-server/issues/1", "added": "2030-03-01", "expires": "2030-03-31", **changes}


def check(run, gaps=(), tier="pr"):
    return Exam(SUITE._replace(gaps=list(gaps)), "js", tier, ANSWER_KEY, TODAY).problems_in(run)


class CheckResultsTests(unittest.TestCase):
    def assert_one_problem(self, problems, *texts):
        self.assertEqual(len(problems), 1, problems)
        for text in texts:
            self.assertIn(text, problems[0])

    def with_result(self, **changes):
        """A passing run in which the result of W01 is changed."""
        run = passing_run()
        next(result for result in run["results"] if result["scenario"] == "W01").update(changes)
        return run

    def without(self, scenario):
        run = passing_run()
        run["results"] = [result for result in run["results"] if result["scenario"] != scenario]
        return run

    def test_a_complete_run_passes_at_every_tier(self):
        self.assertEqual([len(passing_run(tier)["results"]) for tier in ("pr", "nightly", "candidate")], [4, 5, 6])
        for tier in ("pr", "nightly", "candidate"):
            self.assertEqual(check(passing_run(tier), tier=tier), [])

    def test_a_removed_scenario_fails(self):
        self.assertEqual(check(self.without("W01")), ["W01 on rest has no result"])

    def test_a_removed_parameter_combination_fails(self):
        run = passing_run()
        run["results"].remove(next(result for result in run["results"] if result["parameters"] == {"size": 100}))
        self.assert_one_problem(check(run), "R01 on rest with size=100", "has no result")

    def test_a_combination_of_a_later_tier_is_required_only_there(self):
        self.assertEqual(check(passing_run("pr"), tier="pr"), [])
        self.assert_one_problem(check(passing_run("pr"), tier="nightly"), "R01 on odata with size=100", "has no result")

    def test_a_red_result_of_a_later_tier_still_fails(self):
        run = passing_run("nightly")
        run["results"][3]["observations"] = {"rowCount": 6}
        self.assertEqual(run["results"][3]["parameters"], {"size": 100})
        self.assert_one_problem(check(run), "does not satisfy")

    def test_a_skipped_test_fails(self):
        run = self.with_result(status="skipped", message="no browser")
        self.assert_one_problem(check(run), "W01 on rest", "was skipped: no browser")

    def test_a_wrong_observation_fails_although_the_runner_says_passed(self):
        self.assert_one_problem(check(self.with_result(observations={"rowCount": 0})), "W01 on rest", "does not satisfy")

    def test_a_missing_observation_fails_although_the_runner_says_passed(self):
        self.assert_one_problem(check(self.with_result(observations={})), "W01 on rest", "does not satisfy")

    def test_a_failure_the_runner_reports_is_never_a_pass(self):
        self.assert_one_problem(check(self.with_result(status="failed", message="crashed")), "W01", "crashed")

    def test_unknown_results_fail(self):
        for changes in ({"scenario": "X99"}, {"transport": "grpc"}, {"parameters": {"size": 6}}, {"parameters": {}}):
            with self.subTest(changes=changes):
                run = passing_run()
                run["results"].append({**run["results"][0], **changes})
                self.assert_one_problem(check(run), "does not apply to js")

    def test_a_result_reported_twice_fails(self):
        run = passing_run()
        run["results"].append({**run["results"][0], "observations": {"rowCount": 0}})
        self.assert_one_problem(check(run), "more than once")

    def test_results_of_another_sdk_or_suite_version_fail(self):
        self.assert_one_problem(check({**passing_run(), "sdk": "python"}), "are for python")
        self.assert_one_problem(check({**passing_run(), "suiteVersion": "0.9.0"}), "suite version 0.9.0")

    def test_a_candidate_run_names_the_published_package(self):
        schema = load_json((SUITE_DIR / "results.schema.json").read_text(encoding="utf-8"))
        self.assertEqual(list(schema_errors(passing_run(), schema)), [])
        self.assertTrue(list(schema_errors({**passing_run(), "packageVersion": " "}, schema)))
        for tier in ("pr", "nightly", "candidate"):
            run = passing_run(tier)
            del run["packageVersion"]
            if tier == "candidate":
                self.assert_one_problem(check(run, tier=tier), "published package version")
            else:
                self.assertEqual(check(run, tier=tier), [])

    def test_a_required_count_that_disagrees_with_the_scenario_list_fails(self):
        self.assertEqual(SUITE.sdks["js"]["requiredCases"], {"pr": 4, "nightly": 5, "candidate": 6})
        shorter = copy.deepcopy(SCENARIOS)
        del shorter["scenarios"][1]
        problems = Exam(SUITE._replace(scenarios=shorter), "js", "pr", ANSWER_KEY, TODAY).problems_in(self.without("W01"))
        self.assert_one_problem(problems, "requires {'pr': 4", "the scenario list gives {'pr': 3")

    def test_a_current_gap_covers_a_missing_skipped_or_failed_scenario(self):
        for run in (self.without("W01"), self.with_result(status="skipped"), self.with_result(observations={"rowCount": 0})):
            self.assertEqual(check(run, [gap()]), [])
        self.assertEqual(check(self.without("W01"), [gap(expires=TODAY.isoformat())]), [])
        self.assertEqual(check(self.without("W01"), [gap(added=TODAY.isoformat(), expires=TODAY.isoformat())]), [])

    def test_a_gap_covers_only_its_own_sdk_scenario_transport_and_values(self):
        run = self.without("R01")
        covered = gap(scenario="R01", parameters={"size": 5})
        self.assertEqual(len(check(run)), 3)
        self.assertEqual(len(check(run, [covered])), 2)
        self.assertEqual(len(check(run, [gap(scenario="R01")])), 1)
        self.assertEqual(len(check(run, [gap(scenario="R01", sdk="python")])), 3)

    def test_an_expired_gap_fails_and_covers_nothing(self):
        problems = check(self.without("W01"), [gap(added="2030-02-12", expires="2030-03-14")])
        self.assertEqual(len(problems), 2, problems)
        self.assertIn("expired on 2030-03-14", problems[0])
        self.assertIn("has no result", problems[1])

    def test_a_stale_gap_fails(self):
        self.assert_one_problem(check(passing_run(), [gap()]), "stale")

    def test_an_outdated_gap_says_whose_list_it_is_and_to_pin_the_newest_suite_first(self):
        for outdated in (gap(), gap(added="2030-02-12", expires="2030-03-14")):
            with self.subTest(outdated["expires"]):
                for problem in check(passing_run(), [outdated]):
                    self.assertRegex(problem, r"\. This is the gap list of suite 1\.0\.0\. Pin the newest suite first, and change "
                                              r"gaps\.v1\.json in honua-server only if that suite still lists the gap$")

    def test_a_gap_is_not_stale_while_one_combination_fails_or_its_tier_does_not_run(self):
        run = passing_run()
        run["results"][0]["status"] = "failed"
        self.assertEqual(check(run, [gap(scenario="R01")]), [])
        for later_tier in (gap(scenario="R02"), gap(scenario="R02", observations=["rowCount"])):
            self.assertEqual(check(passing_run(), [later_tier]), [])

    def test_a_gap_list_with_a_mistake_fails(self):
        mistakes = {
            "at most 30 days": gap(expires="2030-04-01"),
            "at most 30 days after": gap(expires="2030-02-28"),
            "in the future": gap(added="2030-03-16"),
            "invalid date": gap(added="2030-02-30"),
            "covers no combination": gap(scenario="X99"),
            "covers no combination that": gap(scenario="R01", parameters={"colour": "red"}),
        }
        for text, mistake in mistakes.items():
            with self.subTest(text=text):
                self.assert_one_problem(check(self.without("W01"), [mistake]), text)
        self.assertEqual(len(check(self.without("W01"), [gap(), gap()])), 2)

    def test_a_boolean_is_not_the_number_one(self):
        scenarios = copy.deepcopy(SCENARIOS)
        scenarios["scenarios"][0]["parameters"] = {"size": [1]}
        result = {"scenario": "R01", "transport": "rest", "parameters": {"size": True}, "status": "passed",
                  "observations": {"rowCount": 7}, "durationSeconds": 0}
        run = {"sdk": "python", "suiteVersion": "1.0.0", "results": [result]}
        problems = Exam(suite_of(scenarios), "python", "pr", ANSWER_KEY, TODAY).problems_in(run)
        self.assertIn("does not apply to python", problems[0])

    def test_only_what_the_sdk_supports_applies(self):
        scenarios = copy.deepcopy(SCENARIOS)
        scenarios["scenarios"][0]["parameters"] = {"path": ["read", "download"], "source": ["live", "file"], "size": [5]}
        support = {"js": {"readPaths": {"rest": ["read", "live"], "odata": ["download"]}}}
        applied = [(case.transport, case.parameters) for case in cases_for(suite_of(scenarios, support), "js")
                   if case.scenario["id"] == "R01"]
        self.assertEqual(applied, [("rest", {"path": "read", "source": "live", "size": 5})])

    def test_an_excepted_combination_applies_to_no_sdk(self):
        scenarios = copy.deepcopy(SCENARIOS)
        scenarios["scenarios"][0]["exceptions"] = [{"when": {"transport": "odata", "size": 5}, "reason": "no pages"}]
        suite = suite_of(scenarios)
        for sdk in ("js", "python"):
            self.assertEqual(
                [(case.transport, case.parameters["size"]) for case in cases_for(suite, sdk) if case.scenario["id"] == "R01"],
                [("rest", 5), ("rest", 100), ("odata", 100)])
        self.assert_one_problem(Exam(suite, "js", "pr", ANSWER_KEY, TODAY).problems_in(passing_run()), "does not apply to js")


class ObservationGapTests(unittest.TestCase):
    """Gaps that excuse some observations of a scenario, on W01 with three of them in two combinations."""

    CASES = ({"size": 5}, {"size": 100})
    RIGHT = {"rowCount": 7, "deleted": 1, "moved": 2}

    @classmethod
    def setUpClass(cls):
        integer = {"type": "integer", "description": "A number"}
        cls.scenario = {
            "id": "W01", "tier": "pr", "appliesTo": {"sdks": ["js"], "transports": ["rest"]}, "parameters": {"size": [5, 100]},
            "observations": dict.fromkeys(cls.RIGHT, integer),
            "assertions": [{"actual": name, "operator": "equals", "expected": {"value": value}} for name, value in cls.RIGHT.items()]}

    def check(self, observed, *gaps, **changes):
        """The problems of a run with these observations for each size."""
        results = [{"scenario": "W01", "transport": "rest", "parameters": parameters, "status": "failed", "message": "refused",
                    "observations": {**self.RIGHT, **wrong}, "durationSeconds": 0, **changes}
                   for parameters, wrong in zip(self.CASES, observed)]
        suite = suite_of({"version": "1.0.0", "scenarios": [self.scenario]}, {"js": SUPPORT["js"]}, gaps)
        return Exam(suite, "js", "pr", ANSWER_KEY, TODAY).problems_in({"sdk": "js", "suiteVersion": "1.0.0", "results": results})

    def test_a_gap_excuses_only_the_observations_it_names(self):
        deleted, moved = gap(observations=["deleted"]), gap(observations=["moved"], ticket=gap()["ticket"] + "2")
        both_wrong = [{"deleted": 0, "moved": 0}] * 2
        self.assertEqual(len(self.check(both_wrong, deleted)), 2)
        self.assertEqual(self.check(both_wrong, deleted, moved), [])
        self.assertEqual(self.check(both_wrong, gap(observations=["deleted", "moved"])), [])
        self.assertEqual(self.check(both_wrong, gap()), [])
        self.assertEqual(self.check([{"deleted": 0}] * 2, deleted), [])
        self.assertEqual(len(self.check([{"deleted": 0, "rowCount": 6}, {"deleted": 0}], deleted)), 1)

    def test_a_gap_for_unanswered_observations_excuses_an_error_and_no_wrong_value(self):
        unanswered = gap(observations=["deleted"], onlyUnanswered=True, expectedError="refused")
        without_deleted = {"rowCount": 7, "moved": 2}
        self.assertEqual(self.check([{}] * 2, unanswered, observations=without_deleted), [])
        for wrong in (0, None, "1"):
            with self.subTest(wrong=wrong):
                self.assertEqual(len(self.check([{"deleted": wrong}] * 2, unanswered)), 2)
        for unexplained in ({"status": "passed"}, {"message": ""}, {"message": " "}):
            with self.subTest(**unexplained):
                self.assertEqual(len(self.check([{}] * 2, unanswered, observations=without_deleted, **unexplained)), 2)
        for others in ({"moved": 0}, {"Deleted": 0}):
            with self.subTest(others):
                self.assertEqual(len(self.check([{}] * 2, unanswered, observations={**without_deleted, **others})), 2)
        self.assertEqual(len(self.check([{}] * 2, unanswered, observations={"rowCount": 7})), 2)

    def test_an_expected_error_excuses_only_a_run_that_reports_it(self):
        expecting = gap(observations=["deleted"], onlyUnanswered=True, expectedError="NOT_FOUND")
        without_deleted = {"rowCount": 7, "moved": 2}
        reported = {"observations": without_deleted, "message": "RpcError: NOT_FOUND: no feature 9"}
        self.assertEqual(self.check([{}] * 2, expecting, **reported), [])
        for message in ("RpcError: UNAVAILABLE: connection refused", "RpcError: not_found", ""):
            with self.subTest(message=message):
                problems = self.check([{}] * 2, expecting, **{**reported, "message": message})
                self.assertEqual(len(problems), 2)
                self.assertTrue(all(message in problem for problem in problems), problems)
        self.assertEqual(len(self.check([{"deleted": 0}] * 2, expecting, message=reported["message"])), 2)

    def test_a_gap_that_expects_an_error_counts_only_for_unanswered_observations(self):
        problems = self.check([{"deleted": 0}] * 2, gap(observations=["deleted"], expectedError="NOT_FOUND"))
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("expects an error and does not count only for unanswered observations", problems[0])

    def test_a_gap_for_unanswered_observations_names_them(self):
        problems = self.check([{"deleted": 0}] * 2, gap(onlyUnanswered=True))
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("counts only for unanswered observations and names none", problems[0])

    def test_a_gap_for_unanswered_observations_names_an_expected_error(self):
        problems = self.check([{"deleted": 0}] * 2, gap(observations=["deleted"], onlyUnanswered=True))
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("counts only for unanswered observations and names no expected error", problems[0])

    def test_expected_values_excuse_only_those_exact_wrong_values(self):
        exact = gap(observations=["deleted", "moved"], expectedValues={"deleted": 0, "moved": 3})
        self.assertEqual(self.check([{"deleted": 0, "moved": 3}] * 2, exact), [])
        for wrong in (
            {"deleted": None, "moved": 3},
            {"deleted": 2, "moved": 3},
            {"deleted": False, "moved": 3},
            {"moved": 3},
        ):
            with self.subTest(wrong=wrong):
                if "deleted" in wrong:
                    results = [wrong] * 2
                    self.assertEqual(len(self.check(results, exact)), 2)
                else:
                    self.assertEqual(len(self.check([{}] * 2, exact, observations={"rowCount": 7, "moved": 3})), 2)

    def test_expected_values_require_named_observations_without_only_unanswered(self):
        self.assertIn(
            "expects values and also counts only for unanswered observations",
            self.check([{"deleted": 0}] * 2, gap(observations=["deleted"], onlyUnanswered=True, expectedError="refused", expectedValues={"deleted": 0}))[0])
        self.assertIn(
            "expects values and names no observations",
            self.check([{"deleted": 0}] * 2, gap(expectedValues={"deleted": 0}))[0])
        self.assertIn(
            "expects values for observations it does not name: moved",
            self.check([{"deleted": 0}] * 2, gap(observations=["deleted"], expectedValues={"deleted": 0, "moved": 3}))[0])

    def test_a_gap_for_observations_never_excuses_a_run_that_did_not_happen(self):
        everything = gap(observations=list(self.RIGHT))
        self.assertEqual(self.check([{}] * 2, everything, status="skipped"), self.check([{}] * 2, status="skipped"))
        self.assertEqual(len(self.check([{}] * 2, everything, status="skipped")), 2)
        self.assertEqual(len(self.check([], everything)), 2)
        self.assertEqual(self.check([{}] * 2, everything, observations={}), [])

    def test_each_observation_that_passes_everywhere_makes_its_gap_stale(self):
        problems = self.check([{"deleted": 0}, {}], gap(observations=["deleted", "moved"]), status="passed")
        self.assertEqual(len(problems), 1, problems)
        self.assertRegex(problems[0], r"gap for deleted, moved of W01 on rest .* is stale: moved passes")
        self.assertEqual(self.check([{"deleted": 0}, {"moved": 0}], gap(observations=["deleted", "moved"])), [])
        self.assertRegex("; ".join(self.check([{"deleted": 0}], gap(observations=["deleted", "moved"]))), "^W01 on rest with size=100 has no result$")
        problems = self.check([{}] * 2, gap(observations=["deleted"]), status="passed")
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("stale: everything it covers passes", problems[0])

    def test_an_expired_gap_for_observations_fails_and_excuses_nothing(self):
        problems = self.check([{"deleted": 0}] * 2, gap(observations=["deleted"], added="2030-02-12", expires="2030-03-14"))
        self.assertEqual(len(problems), 3, problems)
        self.assertIn("expired on 2030-03-14", problems[0])

    def test_a_gap_names_observations_of_its_scenario(self):
        problems = self.check([{}] * 2, gap(observations=["deleted", "colour"]))
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("names observations the scenario does not have: colour", problems[0])

    def test_two_gaps_never_excuse_the_same_observation(self):
        both, small = {"observations": ["moved", "deleted"]}, {"parameters": {"size": 5}}
        for other in ({"observations": ["deleted"]}, both, {}, small, {**both, **small}):
            problems = self.check([{"deleted": 0}] * 2, gap(observations=["deleted"]), gap(**other))
            self.assertEqual(len(problems), 2, problems)
            self.assertTrue(all(problem.endswith("overlaps another gap") for problem in problems), problems)
        by_size = [gap(observations=["deleted"], parameters=parameters) for parameters in self.CASES]
        self.assertEqual(self.check([{"deleted": 0}] * 2, *by_size), [])


class RepositoryFilesTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.suite = repository_suite()
        cls.scenarios = cls.suite.scenarios

    def test_the_gap_list_is_valid(self):
        self.assertEqual(list(gap_list_problems(self.suite, datetime.now(timezone.utc).date())), [])

    def test_the_required_counts_agree_with_the_scenario_list(self):
        self.assertEqual(list(count_problems(self.suite)), [])

    def test_the_command_fails_on_an_expired_and_on_a_stale_gap(self):
        today = datetime.now(timezone.utc).date()
        shapes = next(entry for entry in self.scenarios["scenarios"] if entry["id"] == "R07")
        answer_key = {"layers": {"edge": dict.fromkeys(
            (check["expected"]["key"].removeprefix("layers.edge.") for check in shapes["assertions"]), 1)}}
        run = {"sdk": "js", "suiteVersion": self.scenarios["version"], "results": [
            {"scenario": "R07", "transport": "odata", "status": "passed", "durationSeconds": 0,
             "observations": dict.fromkeys(shapes["observations"], 1)}]}
        added = today - timedelta(days=10)
        for expires, text in ((today, "is stale: everything it covers passes"), (today - timedelta(days=1), "expired on")):
            listed = gap(scenario="R07", transport="odata", added=added.isoformat(), expires=expires.isoformat())
            result = self.run_checker(run, [listed], answer_key)
            self.assertEqual(result.returncode, 1, result.stderr)
            self.assertRegex(result.stdout, f"the js gap for R07 on odata .* {text}")

    def test_every_listed_gap_is_stale_once_all_it_covers_passes(self):
        for listed in self.suite.gaps:
            with self.subTest(gap=listed):
                all_pass = [(case, None) for case in cases_for(self.suite, listed["sdk"])]
                self.assertEqual(stale_part(listed, all_pass), "everything it covers")

    def test_a_dashboard_may_say_that_it_has_no_sum_but_not_show_a_wrong_one(self):
        count, amount_sum = 50250, 900
        answer_key = {"layers": {"points_50k": {"count": count, "amountSum": amount_sum}}}
        without_sum = {"shownCount": count, "saysPartial": True, "rowCount": 2000, "distinctIdCount": 2000, "strayIdCount": 0}
        for case in cases_for(self.suite, "js"):
            gaps = [listed for listed in self.suite.gaps if listed["sdk"] == "js" and case.is_covered_by(listed)]
            if case.scenario["id"] != "R01" or not gaps:
                continue
            with self.subTest(transport=case.transport):
                def is_excused(status, observations, message="sum: These numbers could not be read from the server."):
                    result = {"status": status, "message": message, "observations": observations}
                    return problem_with(case, result, answer_key).is_excused_by(gaps)

                self.assertTrue(is_excused("failed", without_sum))
                self.assertFalse(is_excused("failed", without_sum, message="sum: TimeoutError: locator.innerText"))
                for wrong in (amount_sum - 1, 0, None):
                    self.assertFalse(is_excused("failed", {**without_sum, "shownAmountSum": wrong}))
                self.assertFalse(is_excused("passed", without_sum))
                self.assertFalse(is_excused("failed", {**without_sum, "shownCount": 2000}))

    def test_a_refused_batch_may_leave_the_rows_as_they_were_but_not_change_others(self):
        row = {"id": 1, "name": "first", "priority": 2, "amount": 10.25, "details": {"index": 1}}
        answer_key = {"layers": {"editable": {"count": 100, "firstRow": row}}}
        case = next(case for case in cases_for(self.suite, "python")
                    if case.scenario["id"] == "W01" and case.transport == "grpc")
        gaps = [listed for listed in self.suite.gaps if listed["sdk"] == "python" and case.is_covered_by(listed)]
        unchanged = {"rowCount": 100, "updatedStatus": "open", "updatedName": "first", "updatedPriority": 2,
                     "updatedAmount": 10.25, "updatedDetails": {"index": 1}, "deletedRowCount": 1}

        def is_excused(message="HonuaGrpcError: gRPC NOT_FOUND: Feature with objectid 726999999 was not found.", **changes):
            result = {"status": "failed", "message": message, "observations": {**unchanged, **changes}}
            return problem_with(case, result, answer_key).is_excused_by(gaps)

        self.assertTrue(is_excused())
        self.assertFalse(is_excused("HonuaGrpcError: gRPC UNAVAILABLE: connection refused"))
        for wrong in (
            {"rowCount": 99}, {"updatedName": None}, {"updatedAmount": 0}, {"outcomeCount": 3}, {"addedAmount": 0},
            {"updatedStatus": None}, {"updatedStatus": "pending"}, {"deletedRowCount": 7}, {"deletedRowCount": None},
        ):
            with self.subTest(wrong=wrong):
                self.assertFalse(is_excused(**wrong))
        for missing in ("updatedStatus", "deletedRowCount"):
            with self.subTest(missing=missing):
                incomplete = {name: value for name, value in unchanged.items() if name != missing}
                result = {"status": "failed", "message": "HonuaGrpcError: gRPC NOT_FOUND: Feature with objectid 726999999 was not found.", "observations": incomplete}
                self.assertFalse(problem_with(case, result, answer_key).is_excused_by(gaps))

    def test_every_python_unanswered_gap_names_an_expected_error_and_odata_r08_names_epsg_26904(self):
        python_unanswered = [listed for listed in self.suite.gaps if listed["sdk"] == "python" and listed.get("onlyUnanswered")]
        self.assertTrue(python_unanswered)
        for listed in python_unanswered:
            with self.subTest(gap=listed):
                self.assertTrue(listed.get("expectedError", "").strip())
                without_error = {key: value for key, value in listed.items() if key != "expectedError"}
                case = next(case for case in cases_for(self.suite, "python") if case.is_covered_by(without_error))
                result = {"status": "failed", "message": "HonuaGrpcError: gRPC UNAVAILABLE: connection refused", "observations": {}}
                problem = problem_with(case, result, {})
                self.assertEqual(problem._excused_names(without_error), frozenset(listed["observations"]))
                self.assertEqual(problem._excused_names(listed), frozenset())
                if listed["scenario"] == "R08" and listed["transport"] == "odata":
                    self.assertIn("EPSG:26904", listed["expectedError"])

    def test_an_expected_error_is_not_blank(self):
        schema = load_json((SUITE_DIR / "gaps.schema.json").read_text(encoding="utf-8"))
        for text, is_valid in (("NOT_FOUND", True), ("", False), (" ", False)):
            with self.subTest(text=text):
                listed = gap(observations=["deleted"], onlyUnanswered=True, expectedError=text)
                self.assertEqual(not list(schema_errors({"gaps": [listed]}, schema)), is_valid)

    def test_every_supported_value_occurs_in_the_scenario_list(self):
        values = {value for scenario in self.scenarios["scenarios"] for name in READ_PATH_PARAMETERS
                  for value in scenario.get("parameters", {}).get(name, [])}
        for sdk, support in self.suite.sdks.items():
            with self.subTest(sdk=sdk):
                self.assertLessEqual(set(support.get("pagesByOffset", [])), set(support["readPaths"]))
                self.assertLessEqual({value for paths in support["readPaths"].values() for value in paths}, values)

    def test_every_supported_transport_has_a_combination(self):
        for sdk, support in self.suite.sdks.items():
            with self.subTest(sdk=sdk):
                self.assertEqual({case.transport for case in cases_for(self.suite, sdk)}, set(support["readPaths"]))

    def test_every_transport_a_scenario_asks_of_an_sdk_is_shipped_or_not_applicable_with_a_reason(self):
        for sdk, support in self.suite.sdks.items():
            asked = {transport for scenario in self.scenarios["scenarios"] if sdk in scenario["appliesTo"]["sdks"]
                     for transport in scenario["appliesTo"]["transports"]}
            with self.subTest(sdk=sdk):
                self.assertEqual(sorted([*support["readPaths"], *support.get("notApplicable", {})]), sorted(asked))

    def test_only_an_sdk_with_a_geoprocessing_package_runs_the_process_scenarios(self):
        process_ids = {f"R{number:02}" for number in range(19, 32)}
        for sdk, runs in {"dotnet": 15, "python": 15, "js": 0, "mobile": 0}.items():
            with self.subTest(sdk=sdk):
                self.assertEqual(len([case for case in cases_for(self.suite, sdk) if case.scenario["id"] in process_ids]), runs)
                self.assertEqual("ogc-processes" in self.suite.sdks[sdk].get("notApplicable", {}), not runs)
                self.assertEqual(self.suite.sdks[sdk]["geoprocessingMatrix"]["required"], bool(runs))

    def test_the_geoprocessing_matrix_agrees_with_scenarios_and_sdks(self):
        self.assertEqual(list(gp_matrix_problems(self.suite)), [])

    def test_a_missing_geoprocessing_matrix_tool_row_fails_the_checker(self):
        broken_scenarios = copy.deepcopy(self.scenarios)
        removed = next(scenario for scenario in broken_scenarios["scenarios"] if scenario["id"] == "R22")
        broken_scenarios["scenarios"].remove(removed)
        broken_sdks = copy.deepcopy(self.suite.sdks)
        for sdk in ("dotnet", "python"):
            for tier in ("pr", "nightly", "candidate"):
                broken_sdks[sdk]["requiredCases"][tier] -= 1
        broken_suite = self.suite._replace(scenarios=broken_scenarios, sdks=broken_sdks)
        run = {"sdk": "python", "suiteVersion": self.scenarios["version"], "results": []}
        problems = Exam(broken_suite, "python", "pr", {}, TODAY).problems_in(run)
        self.assertIn(f"geoprocessing matrix tool {removed['processId']} has no scenario row in scenarios.v1.json", problems)

    def test_a_missing_geoprocessing_matrix_result_fails_required_sdks(self):
        for sdk in ("dotnet", "python"):
            with self.subTest(sdk=sdk):
                run = {"sdk": sdk, "suiteVersion": self.scenarios["version"], "results": []}
                problems = Exam(self.suite._replace(gaps=[]), sdk, "pr", {}, TODAY).problems_in(run)
                for number in range(22, 32):
                    self.assertIn(f"R{number:02} on ogc-processes has no result", problems)

    def test_sdks_geoprocessing_matrix_mismatch_fails_the_checker(self):
        broken_sdks = copy.deepcopy(self.suite.sdks)
        broken_sdks["python"]["geoprocessingMatrix"] = {"required": False, "reason": "disabled"}
        problems = list(gp_matrix_problems(self.suite._replace(sdks=broken_sdks)))
        self.assertTrue(any("disagrees with gp_matrix.v1.json" in problem for problem in problems), problems)

    def test_a_reader_that_does_not_load_and_a_filter_that_finds_nothing_fail_apart(self):
        answer_key = {"layers": {"edge": {"idsSha256": "ids", "bigValuesSha256": "values", "amountsSha256": "amounts",
                                          "maxInt64RowId": "9", "maxInt64": "99"}}}
        right = {"idsSha256": "ids", "bigValuesSha256": "values", "amountsSha256": "amounts",
                 "matchCount": 1, "matchedId": "9", "matchedValue": "99"}
        no_match = {**{name: value for name, value in right.items() if not name.startswith("matched")}, "matchCount": 0}
        for sdk in SDKS:
            exported, *others = [case for case in cases_for(self.suite, sdk) if case.scenario["id"] == "R06"][::-1]
            self.assertEqual(exported.transport, "geoparquet")

            def wrong(case, observations):
                problem = problem_with(case, {"status": "passed", "observations": observations}, answer_key)
                return problem and problem.observations

            with self.subTest(sdk=sdk):
                self.assertIsNone(wrong(exported, {**right, "readerLoaded": True}))
                self.assertEqual(wrong(exported, {**right, "readerLoaded": False}), {"readerLoaded"})
                self.assertEqual(wrong(exported, right), {"readerLoaded"})
                self.assertEqual(wrong(exported, {**no_match, "readerLoaded": True}), {"matchCount", "matchedId", "matchedValue"})
                self.assertEqual([wrong(case, right) for case in others], [None] * len(others))

    def test_a_file_reader_that_does_not_load_and_a_combined_filter_that_finds_the_wrong_rows_fail_apart(self):
        answer_key = {"queries": {"combined": {"count": 40, "orderedIdsSha256": "live ids"},
                                  "combinedInFile": {"count": 5, "orderedIdsSha256": "file ids"}}}
        live, in_file = ({"rowCount": 40, "orderedIdsSha256": "live ids"}, {"rowCount": 5, "orderedIdsSha256": "file ids"})
        whole_file = {"rowCount": 900, "orderedIdsSha256": "all ids"}

        def wrong(case, observations):
            problem = problem_with(case, {"status": "passed", "observations": observations}, answer_key)
            return problem and problem.observations

        for sdk in ("dotnet", "python", "js"):
            cases = {case.parameters["source"]: case for case in cases_for(self.suite, sdk) if case.scenario["id"] == "R15"}
            self.assertEqual(set(cases), {"live", "geoparquet-export", "flatgeobuf-file"})
            self.assertIsNone(wrong(cases.pop("live"), live))
            for source, case in cases.items():
                with self.subTest(sdk=sdk, source=source):
                    self.assertIsNone(wrong(case, {**in_file, "readerLoaded": True}))
                    self.assertEqual(wrong(case, {**in_file, "readerLoaded": False}), {"readerLoaded"})
                    self.assertEqual(wrong(case, in_file), {"readerLoaded"})
                    self.assertEqual(wrong(case, {**whole_file, "readerLoaded": True}), {"rowCount", "orderedIdsSha256"})
                    self.assertEqual(wrong(case, {**live, "readerLoaded": True}), {"rowCount", "orderedIdsSha256"})

    def test_a_missing_runner_names_a_scenario_of_the_sdk_and_excuses_nothing(self):
        self.assertNotIn("missingRunners", self.suite.sdks["dotnet"])
        for sdk, support in self.suite.sdks.items():
            cases = list(cases_for(self.suite, sdk))
            for scenario in support.get("missingRunners", {}):
                with self.subTest(sdk=sdk, scenario=scenario):
                    without_code = [label(scenario, case.transport, case.parameters) for case in cases if case.scenario["id"] == scenario]
                    self.assertTrue(without_code)
                    run = {"sdk": sdk, "suiteVersion": self.scenarios["version"], "results": []}
                    problems = Exam(self.suite._replace(gaps=[]), sdk, "nightly", {}, TODAY).problems_in(run)
                    self.assertLessEqual({f"{name} has no result" for name in without_code}, set(problems))
        with_missing = copy.deepcopy(self.suite.sdks)
        with_missing["dotnet"]["missingRunners"] = {"W10": "synthetic check"}
        run = {"sdk": "dotnet", "suiteVersion": self.scenarios["version"], "results": []}
        problems = Exam(self.suite._replace(sdks=with_missing, gaps=[]), "dotnet", "nightly", {}, TODAY).problems_in(run)
        self.assertIn("W10 on feature-stream has no result", problems)

    def test_an_offline_download_over_grpc_that_ends_early_fails_even_when_it_reports_success(self):
        answer_key = {"layers": {"replica": {"count": 2500, "idsSha256": "all"}}}
        every_size = next(scenario for scenario in self.scenarios["scenarios"] if scenario["id"] == "R02")["parameters"]["pageSize"]
        for sdk, page_sizes in {"dotnet": every_size, "python": every_size, "mobile": every_size, "js": []}.items():
            downloads = [case for case in cases_for(self.suite, sdk) if case.scenario["id"] == "R02"
                         and case.transport == "grpc" and case.parameters["path"] == "offline-download"]
            self.assertEqual([case.parameters["pageSize"] for case in downloads], page_sizes, sdk)
            for case in downloads:
                with self.subTest(sdk=sdk, **case.parameters):
                    whole = {"status": "passed", "observations": {"rowCount": 2500, "idsSha256": "all"}}
                    first_page = {"status": "passed", "observations": {"rowCount": case.parameters["pageSize"], "idsSha256": "some"}}
                    self.assertIsNone(problem_with(case, whole, answer_key))
                    self.assertEqual(problem_with(case, first_page, answer_key).observations, {"rowCount", "idsSha256"})

    def test_a_gap_can_name_an_observation_of_any_combination_it_covers(self):
        dashboard = gap(scenario="R01", transport="odata", observations=["saysPartial"])
        self.assertIsNone(coverage_problem(dashboard, self.suite))
        self.assertIn("saysPartial", coverage_problem({**dashboard, "parameters": {"readPath": "table"}}, self.suite))

    def test_every_sdk_has_scenarios_to_run(self):
        for sdk in SDKS:
            self.assertTrue(any(is_required(case, "pr") for case in cases_for(self.suite, sdk)), sdk)

    def run_checker(self, document, gaps=(), answer_key=None):
        with tempfile.TemporaryDirectory() as directory:
            paths = {name: Path(directory) / f"{name}.json" for name in ("results", "expected", "gaps")}
            paths["results"].write_text(json.dumps(document), encoding="utf-8")
            paths["expected"].write_text(json.dumps(answer_key or {}), encoding="utf-8")
            paths["gaps"].write_text(json.dumps({"gaps": list(gaps)}), encoding="utf-8")
            return subprocess.run(
                [sys.executable, SUITE_DIR / "check_results.py", paths["results"], "--sdk", "js", "--tier", "pr",
                 "--expected", paths["expected"], "--gaps", paths["gaps"]], text=True, capture_output=True)

    def test_the_command_fails_on_an_empty_run_and_on_a_malformed_file(self):
        version = self.scenarios["version"]
        empty = self.run_checker({"sdk": "js", "suiteVersion": version, "results": []})
        self.assertEqual(empty.returncode, 1, empty.stderr)
        self.assertIn("R01 on geoservices-rest with readPath=collect has no result", empty.stdout)
        self.assertEqual(self.run_checker({"sdk": "js", "results": []}).returncode, 2)
        with self.assertRaisesRegex(InvalidInput, "missing.json"):
            read(Path("missing.json"))
        self.assertEqual(self.run_checker(
            {"sdk": "js", "suiteVersion": version, "results": []}, [gap(ticket="later")]).returncode, 2)

    def test_the_command_passes_when_every_combination_is_covered(self):
        today = datetime.now(timezone.utc).date()
        gaps = [
            gap(scenario=scenario, transport=transport, added=today.isoformat(),
                expires=(today + timedelta(days=30)).isoformat())
            for scenario, transport in sorted({(case.scenario["id"], case.transport) for case in cases_for(self.suite, "js")})]
        result = self.run_checker({"sdk": "js", "suiteVersion": self.scenarios["version"], "results": []}, gaps)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
