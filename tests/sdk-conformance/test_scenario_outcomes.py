# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on accepted scenario outcomes and assertion operators. Needs no database; runs under pytest or unittest."""

from __future__ import annotations

from dataclasses import dataclass
import hashlib
import math
from pathlib import Path
import sys
from typing import Any
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from assertions import OPERATORS, ScenarioRun, applies, failures  # noqa: E402
from cases import as_variant  # noqa: E402
from test_scenarios import scenario_by_id  # noqa: E402

ANSWER_KEY = {"layers": {
    "points_50k": {"count": 50250, "idsSha256": "50k", "amountSum": 900, "rank3Count": 7, "enabledCount": 8, "nullConditionCount": 9,
                   "groups": [{}] * 6 + [{"count": 6, "amountSum": 60}]},
    "points_100k": {"count": 100500, "idsSha256": "all", "first1000IdsSha256": "first"},
    "points_900": {"count": 900}, "points_filtered": {"count": 600},
    "swap_alpha": {"count": 12, "idsSha256": "alpha", "storedId": 72010, "serviceLayerIndex": 72011},
    "swap_beta": {"count": 7, "idsSha256": "beta", "storedId": 72011, "serviceLayerIndex": 72010}},
    "queries": {"group3InView": {"idsSha256": "view"},
                "largeAmounts": {"count": 300, "idsSha256": "large", "matchingIds": [5, 6]}},
    "gpMatrix": {"tools": {
        "bufferAggregate": {
            "filtered": {"count": 21, "idsSha256": "buf-filtered"},
            "projected": {"count": 2, "groups": [{"active": False, "rowCount": 3}, {"active": True, "rowCount": 3}]}},
        "spatialJoin": {
            "activeCarried": {"count": 18, "idsSha256": "join-ids",
                              "carried": [{"objectid": 721100001, "zone_code": "Z1", "zone_label": "Zone 1"}]}},
        "calculateField": {
            "openSelected": {"count": 2, "idsSha256": "calc-ids", "updatedAmountSum": 70}}}}}

DASHBOARD_THAT_IGNORES_A_LATE_RESPONSE = {
    "saysPartial": False, "shownCount": 50250, "shownAmountSum": 900, "loadedRowCount": 50250, "loadedAmountSum": 900,
    "rank3Count": 7, "enabledCount": 8, "unknownCount": 9, "lateResponseCount": 1, "cancelledRequestCount": 0,
    "staleDisplayCount": 0, "settledCount": 6, "settledAmountSum": 60, "failedLoadState": "error"}


@dataclass(frozen=True)
class OutcomeExpectation:
    parameters: dict[str, Any]
    accepted: dict[str, Any]
    wrong_values: list[tuple[str, Any]]


@dataclass(frozen=True)
class OperatorCase:
    expected: Any
    tolerance: Any = None
    accepted: tuple[Any, ...] = ()
    refused: tuple[Any, ...] = ()


class AlternativeOutcomeTests(unittest.TestCase):
    """Each accepted outcome passes, and the same outcome with one wrong value does not."""

    def assert_outcomes(self, scenario: str | dict[str, Any], expectation: OutcomeExpectation) -> None:
        """The scenario is an id, or a document with other assertions."""
        if isinstance(scenario, str):
            scenario = scenario_by_id(scenario)
        self.assertEqual([], failures(scenario, ScenarioRun(expectation.parameters, expectation.accepted, ANSWER_KEY)))
        for name, wrong in expectation.wrong_values:
            with self.subTest(scenario=scenario["id"], observation=name, wrong=wrong):
                observed = {**expectation.accepted, name: wrong}
                self.assertTrue(failures(scenario, ScenarioRun(expectation.parameters, observed, ANSWER_KEY)))

    def test_read_past_one_hundred_pages(self):
        complete = {"errorKind": "none", "rowCount": 100500, "idsSha256": "all", "invalidRowCount": 0,
                    "distinctIdCount": 100500, "reportedPartial": False, "outlastedTimeout": False}
        for mode in ("default", "slow-stream"):
            finished = {**complete, "outlastedTimeout": mode == "slow-stream"}
            self.assert_outcomes("R03", OutcomeExpectation({"mode": mode, "pageSize": 100}, finished, [
                ("outlastedTimeout", mode != "slow-stream"),
                ("rowCount", 100100), ("distinctIdCount", 100100), ("idsSha256", "some"), ("errorKind", "other"),
                ("reportedPartial", True), ("invalidRowCount", 1)]))
        stopped = {**complete, "errorKind": "limit", "rowCount": 0, "distinctIdCount": 0,
                   "idsSha256": hashlib.sha256(b"").hexdigest()}
        self.assert_outcomes("R03", OutcomeExpectation({"mode": "default", "pageSize": 100}, stopped, [
            ("rowCount", 100), ("distinctIdCount", 500), ("idsSha256", "some"), ("errorKind", "other"),
            ("errorKind", "none"), ("reportedPartial", True), ("invalidRowCount", 1)]))
        self.assertTrue(failures(
            scenario_by_id("R03"), ScenarioRun({"mode": "slow-stream", "pageSize": 100}, stopped, ANSWER_KEY)))
        self.assert_outcomes("R03", OutcomeExpectation(
            {"mode": "caller-cap", "pageSize": 100},
            {**complete, "rowCount": 1000, "distinctIdCount": 1000, "idsSha256": "first", "reportedPartial": True}, [
                ("distinctIdCount", 1), ("rowCount", 0), ("idsSha256", "all"), ("errorKind", "other"),
                ("reportedPartial", False), ("invalidRowCount", 999)]))

    def test_a_capped_first_page_is_never_the_whole_layer(self):
        asked_by_page = {"faultWasArmed": True, "cappedReplyCount": 0, "typedError": False, "rowCount": 50250,
                         "distinctIdCount": 50250, "idsSha256": "50k"}
        went_on = {**asked_by_page, "cappedReplyCount": 51}
        for complete in (asked_by_page, went_on):
            self.assert_outcomes("R18", OutcomeExpectation({}, complete, [
                ("faultWasArmed", False), ("cappedReplyCount", 201), ("cappedReplyCount", -1), ("typedError", True),
                ("rowCount", 1000), ("rowCount", 50249), ("distinctIdCount", 1000), ("idsSha256", "some")]))
        raised = {**went_on, "cappedReplyCount": 1, "typedError": True, "rowCount": 0, "distinctIdCount": 0,
                  "idsSha256": hashlib.sha256(b"").hexdigest()}
        self.assert_outcomes("R18", OutcomeExpectation({}, raised, [
            ("faultWasArmed", False), ("cappedReplyCount", 0), ("cappedReplyCount", 201), ("typedError", False),
            ("rowCount", 1000), ("distinctIdCount", 1000), ("idsSha256", "some")]))
        first_page_as_the_layer = {**went_on, "cappedReplyCount": 1, "rowCount": 1000, "distinctIdCount": 1000, "idsSha256": "some"}
        self.assertTrue(failures(scenario_by_id("R18"), ScenarioRun({}, first_page_as_the_layer, ANSWER_KEY)))

    def test_a_process_runs_on_the_rows_its_layer_shows(self):
        filtered = {"rowCount": 300, "idsSha256": "large", "selectedIds": [5, 6]}
        self.assert_outcomes("R19", OutcomeExpectation({}, filtered, [
            ("rowCount", 600), ("rowCount", 1000), ("idsSha256", "all"), ("selectedIds", [1, 2, 5, 6]), ("selectedIds", [])]))

    def test_a_process_without_a_layer_is_refused(self):
        refused = {"controlRowCount": 900, "refusal": "typed-error", "rowCount": 0, "acceptedRunCount": 1}
        by_the_language = {**refused, "refusal": "argument-error"}
        for naming, accepted in (("none", refused), ("none", by_the_language), ("unknown", refused)):
            self.assert_outcomes("R20", OutcomeExpectation({"naming": naming}, accepted, [
                ("controlRowCount", 0), ("refusal", "none"), ("rowCount", 900), ("acceptedRunCount", 0), ("acceptedRunCount", 2)]))
        self.assertTrue(failures(scenario_by_id("R20"), ScenarioRun({"naming": "unknown"}, by_the_language, ANSWER_KEY)))
        guessed = {"controlRowCount": 900, "refusal": "none", "rowCount": 900, "acceptedRunCount": 2}
        self.assertTrue(failures(scenario_by_id("R20"), ScenarioRun({"naming": "none"}, guessed, ANSWER_KEY)))

    def test_a_process_on_swapped_layer_numbers_never_runs_on_the_other_layer(self):
        empty_hash = hashlib.sha256(b"").hexdigest()
        for target, other, count, sha in (
                ("swap_alpha", "swap_beta", 12, "alpha"),
                ("swap_beta", "swap_alpha", 7, "beta")):
            other_data = ANSWER_KEY["layers"][other]
            ok = {"refusal": "none", "rowCount": count, "idsSha256": sha}
            refused = {"refusal": "typed-error", "rowCount": 0, "idsSha256": empty_hash}
            self.assert_outcomes("R21", OutcomeExpectation({"target": target}, ok, [
                ("refusal", "typed-error"), ("rowCount", other_data["count"]), ("idsSha256", other_data["idsSha256"])]))
            self.assert_outcomes("R21", OutcomeExpectation({"target": target}, refused, [
                ("refusal", "none"), ("rowCount", count), ("idsSha256", sha)]))
            wrong_layer = {"refusal": "none", "rowCount": other_data["count"], "idsSha256": other_data["idsSha256"]}
            self.assertTrue(failures(scenario_by_id("R21"), ScenarioRun({"target": target}, wrong_layer, ANSWER_KEY)))

    def test_geoprocessing_matrix_rows_check_answers_and_prompt_empty_results(self):
        empty_hash = hashlib.sha256(b"").hexdigest()
        empty_ok = {"emptyTypedResult": True, "emptyRowCount": 0, "emptyIdsSha256": empty_hash}
        self.assert_outcomes("R22", OutcomeExpectation({}, {
            "filteredCount": 21, "filteredIdsSha256": "buf-filtered", "projectedCount": 2,
            "projectedGroups": [{"active": False, "rowCount": 3}, {"active": True, "rowCount": 3}], **empty_ok}, [
            ("filteredCount", 20), ("filteredIdsSha256", "wrong"), ("projectedCount", 1),
            ("projectedGroups", [{"active": True, "rowCount": 3}]),
            ("emptyTypedResult", False), ("emptyRowCount", 1), ("emptyIdsSha256", "wrong")]))
        self.assert_outcomes("R23", OutcomeExpectation({}, {
            "rowCount": 18, "idsSha256": "join-ids",
            "carried": [{"objectid": 721100001, "zone_code": "Z1", "zone_label": "Zone 1"}], **empty_ok}, [
            ("rowCount", 0), ("carried", []), ("emptyTypedResult", False)]))
        self.assert_outcomes("R31", OutcomeExpectation({}, {
            "rowCount": 2, "idsSha256": "calc-ids", "updatedAmountSum": 70, **empty_ok}, [
            ("rowCount", 0), ("updatedAmountSum", 60), ("emptyRowCount", 1)]))

    def test_a_collection_in_a_user_interface(self):
        collection = as_variant(scenario_by_id("R01"), scenario_by_id("R01")["variants"][0])
        complete = {"shownCount": 50250, "shownAmountSum": 900, "saysPartial": False, "rowCount": 50250,
                    "distinctIdCount": 50250, "strayIdCount": 0}
        window = {**complete, "saysPartial": True, "rowCount": 2000, "distinctIdCount": 2000}
        totals_of_the_window = [("shownCount", 2000), ("shownAmountSum", 40)]
        self.assert_outcomes(collection, OutcomeExpectation({}, complete, [
            *totals_of_the_window, ("saysPartial", True), ("rowCount", 50249), ("distinctIdCount", 50249), ("strayIdCount", 1)]))
        self.assert_outcomes(collection, OutcomeExpectation({}, window, [
            *totals_of_the_window, ("saysPartial", False), ("rowCount", 0), ("distinctIdCount", 1999), ("strayIdCount", 1)]))
        smallest_and_largest = ({"rowCount": rows, "distinctIdCount": rows} for rows in (1, 50249))
        for held in smallest_and_largest:
            self.assertEqual([], failures(collection, ScenarioRun({}, {**window, **held}, ANSWER_KEY)))
        for rows, says_partial in ((0, True), (50249, False), (50250, True), (50251, True), (50251, False)):
            with self.subTest(rows=rows, says_partial=says_partial):
                held = {"rowCount": rows, "distinctIdCount": rows, "saysPartial": says_partial}
                self.assertTrue(failures(collection, ScenarioRun({}, {**window, **held}, ANSWER_KEY)))

    def test_dashboard_totals(self):
        complete = DASHBOARD_THAT_IGNORES_A_LATE_RESPONSE
        self.assert_outcomes("U01", OutcomeExpectation({}, complete, [
            ("saysPartial", True), ("shownCount", 0), ("shownAmountSum", 0), ("failedLoadState", "empty"),
            ("loadedRowCount", 0), ("loadedRowCount", -50), ("loadedRowCount", 50251), ("loadedAmountSum", 0),
            ("loadedAmountSum", -999), ("loadedAmountSum", 901)]))
        self.assertTrue(failures(
            scenario_by_id("U01"), ScenarioRun({}, {**complete, "loadedRowCount": 0, "loadedAmountSum": 0}, ANSWER_KEY)))
        partial = {**complete, "saysPartial": True, "shownCount": 1000, "loadedRowCount": 1000,
                   "shownAmountSum": 20, "loadedAmountSum": 20}
        self.assert_outcomes("U01", OutcomeExpectation(
            {}, partial, [("saysPartial", False), ("shownCount", 0), ("shownAmountSum", 0)]))
        self.assert_outcomes("U01", OutcomeExpectation(
            {}, partial, [("loadedRowCount", 1), ("loadedAmountSum", 0)]))
        for impossible in ({"shownCount": 0, "loadedRowCount": 0}, {"shownAmountSum": 0, "loadedAmountSum": 0},
                           {"shownAmountSum": 901, "loadedAmountSum": 901}):
            self.assertTrue(failures(
                scenario_by_id("U01"), ScenarioRun({}, {**partial, **impossible}, ANSWER_KEY)))

    def test_a_replaced_dashboard_query_may_be_cancelled_or_ignored_but_never_shown(self):
        ignored = DASHBOARD_THAT_IGNORES_A_LATE_RESPONSE
        cancelled = {**ignored, "lateResponseCount": 0, "cancelledRequestCount": 1}
        one_of_two_cancelled = {**ignored, "cancelledRequestCount": 1}
        for accepted in (ignored, cancelled, one_of_two_cancelled):
            self.assert_outcomes("U01", OutcomeExpectation({}, accepted, [
                ("staleDisplayCount", 1), ("settledCount", 5), ("settledAmountSum", 50),
                ("lateResponseCount", 21), ("lateResponseCount", -1),
                ("cancelledRequestCount", 21), ("cancelledRequestCount", -1)]))
        never_overtaken = {**ignored, "lateResponseCount": 0, "cancelledRequestCount": 0}
        self.assertTrue(failures(scenario_by_id("U01"), ScenarioRun({}, never_overtaken, ANSWER_KEY)))

    def test_map_features(self):
        complete = {"defaultDrawnCount": 600, "saysPartial": False, "largeDrawnCount": 50250, "loadedRowCount": 50250,
                    "filteredViewIdsSha256": "view", "viewKept": True, "sliderSteps": 1, "errorEventCount": 1}
        self.assert_outcomes("U02", OutcomeExpectation({}, complete, [
            ("largeDrawnCount", 0), ("saysPartial", True), ("loadedRowCount", 1000),
            ("errorEventCount", 999999), ("errorEventCount", 0)]))
        partial = {**complete, "saysPartial": True, "largeDrawnCount": 1000, "loadedRowCount": 1000}
        self.assert_outcomes("U02", OutcomeExpectation({}, partial, [("largeDrawnCount", 0), ("saysPartial", False)]))
        self.assertTrue(failures(
            scenario_by_id("U02"), ScenarioRun({}, {**partial, "largeDrawnCount": 0, "loadedRowCount": 0}, ANSWER_KEY)))

    def test_a_mounted_map_keeps_its_filter(self):
        kept = {"defaultDrawnCount": 600, "filteredViewIdsSha256": "view", "unmatchedCount": 0}
        for filter_set in ("at-mount", "after-mount"):
            self.assert_outcomes("U04", OutcomeExpectation({"filterSet": filter_set}, kept, [
                ("defaultDrawnCount", 0), ("defaultDrawnCount", 1000), ("filteredViewIdsSha256", "every category"),
                ("unmatchedCount", 1)]))

    def test_live_updates(self):
        complete = {"distinctChangeCount": 100, "unknownChangeCount": 0, "changesAfterReconnectCount": 10,
                    "gapNoticeCount": 0, "reconnectAttemptCount": 6, "reconnectDelays": [0, 0.5, 0.9, 0.8, 1.7, 1.6]}
        self.assert_outcomes("W10", OutcomeExpectation({}, complete, [
            ("distinctChangeCount", 99), ("distinctChangeCount", True), ("unknownChangeCount", 1),
            ("changesAfterReconnectCount", 0), ("reconnectAttemptCount", 5), ("reconnectAttemptCount", 100),
            ("reconnectDelays", [0, 0.5, 0.9]), ("reconnectDelays", []), ("reconnectDelays", [2] * 6),
            ("reconnectDelays", [100.0, 0.2, 0.4, 0.8, 100.0001]), ("reconnectDelays", [1.6, 0.2, 0.4, 0.8, 1.61]),
            ("reconnectDelays", [0, 100.0, 0.2, 0.4, 0.8, 100.0001]), ("reconnectDelays", [0, 1.6, 0.2, 0.4, 0.8, 1.61]),
            ("reconnectDelays", [0, 0.5, 0.9, 0.8, 1.7, 1.6, 0])]))
        gap = {**complete, "gapNoticeCount": 1, "distinctChangeCount": 40}
        self.assert_outcomes("W10", OutcomeExpectation({}, gap, [
            ("distinctChangeCount", 0), ("distinctChangeCount", 39), ("distinctChangeCount", 101),
            ("distinctChangeCount", 999999), ("gapNoticeCount", 0), ("gapNoticeCount", 999999)]))

    def test_second_origin(self):
        followed = {"firstOriginCredentialCount": 1, "secondOriginRequestCount": 1, "refusedWithTypedError": False,
                    "credentialCount": 0}
        self.assert_outcomes("R13", OutcomeExpectation({}, followed, [
            ("firstOriginCredentialCount", 0), ("firstOriginCredentialCount", True), ("firstOriginCredentialCount", 1000),
            ("secondOriginRequestCount", 0), ("secondOriginRequestCount", 1000),
            ("refusedWithTypedError", True), ("credentialCount", 1)]))
        refused = {**followed, "secondOriginRequestCount": 0, "refusedWithTypedError": True}
        self.assert_outcomes("R13", OutcomeExpectation(
            {}, refused, [("secondOriginRequestCount", 1), ("refusedWithTypedError", False)]))

    def test_second_origin_when_the_client_asks_for_the_next_page_by_offset(self):
        stayed = {"firstOriginCredentialCount": 3, "secondOriginRequestCount": 0, "refusedWithTypedError": False,
                  "credentialCount": 0}
        scenario = scenario_by_id("R13")
        self.assert_outcomes(as_variant(scenario, scenario["variants"][0]), OutcomeExpectation({}, stayed, [
            ("firstOriginCredentialCount", 2), ("firstOriginCredentialCount", 1000), ("secondOriginRequestCount", 1),
            ("refusedWithTypedError", True), ("credentialCount", 1)]))
        self.assertTrue(failures(scenario, ScenarioRun({}, stayed, ANSWER_KEY)))

    def test_writes_without_a_key(self):
        reported = {"newRowCount": 1, "requestCount": 1, "distinctKeyCount": 0, "outcome": "unknown"}
        self.assert_outcomes("W02", OutcomeExpectation({"key": "absent"}, reported, [
            ("newRowCount", 2), ("requestCount", 2), ("distinctKeyCount", 1), ("outcome", "applied")]))
        retried = {"newRowCount": 1, "requestCount": 2, "distinctKeyCount": 1, "outcome": "applied"}
        self.assert_outcomes("W02", OutcomeExpectation({"key": "supplied"}, retried, [
            ("requestCount", 1), ("requestCount", 1000), ("requestCount", 2.5)]))

    def test_repeated_work_has_a_limit(self):
        synchronized = {"localReadCount": 120, "olderValueCount": 0, "pendingAtCompletion": 0, "serverEditedCount": 60}
        self.assert_outcomes("W06", OutcomeExpectation({}, synchronized, [("localReadCount", 119), ("localReadCount", 999999)]))
        recovered = {"serverEditedCount": 10, "appliedEditCount": 10, "unreportedFailureCount": 0, "backgroundRunCount": 1,
                     "refusedConnectionCount": 24, "unauthorizedReplyCount": 1}
        self.assert_outcomes("W07", OutcomeExpectation({}, recovered, [
            ("backgroundRunCount", 0), ("backgroundRunCount", 999999), ("refusedConnectionCount", 0),
            ("refusedConnectionCount", 999999), ("unauthorizedReplyCount", 0), ("unauthorizedReplyCount", 2)]))

    def test_a_second_save_that_met_no_dropped_reply_proves_nothing(self):
        saved = {"saveRequestCount": 1, "sentFields": ["status"], "savedStatus": "closed", "createdRowCount": 1,
                 "queuedCreateCount": 0, "droppedReplyCount": 1}
        self.assert_outcomes("U03", OutcomeExpectation({}, saved, [
            ("createdRowCount", 2), ("queuedCreateCount", 1), ("droppedReplyCount", 0), ("droppedReplyCount", 2)]))

    def test_a_retry_that_met_no_refusal_proves_nothing(self):
        ordered = {"finalStatus": "second", "pendingCount": 0, "refusedEditCount": 1}
        self.assert_outcomes("W03", OutcomeExpectation({}, ordered, [
            ("finalStatus", "first"), ("pendingCount", 1), ("refusedEditCount", 0), ("refusedEditCount", 2)]))

    def test_a_missing_or_mistyped_observation_fails(self):
        reported = {"newRowCount": 1, "requestCount": 1, "distinctKeyCount": 0, "outcome": "unknown"}
        for name in reported:
            for damaged in ({key: value for key, value in reported.items() if key != name},
                            {**reported, name: None}, {**reported, name: math.inf}, {**reported, name: [reported[name]]}):
                with self.subTest(name, damaged=damaged):
                    self.assertTrue(failures(
                        scenario_by_id("W02"), ScenarioRun({"key": "absent"}, damaged, ANSWER_KEY)))


class OperatorTests(unittest.TestCase):
    SQUARE = [[0, 0], [1, 0], [1, 1], [0, 1]]
    BOUNDS = {"lower": [0, 0.1, 0.2, 0.4], "upper": [60, 60, 60, 60]}
    MALFORMED = (None, "nope", [], {}, [[], []], [[0]] * 4, [None] * 4, ["1"] * 4, [math.inf] * 4, math.nan)

    def assert_operator(self, operator: str, case: OperatorCase) -> None:
        for wanted, values in ((True, case.accepted), (False, case.refused)):
            for actual in values:
                with self.subTest(operator=operator, actual=actual):
                    self.assertIs(wanted, OPERATORS[operator](actual, case.expected, case.tolerance))

    def test_numeric_operators_refuse_booleans(self):
        self.assert_operator("atLeast", OperatorCase(1, accepted=(1, 2.5), refused=(0, True, math.inf, math.nan, *self.MALFORMED)))
        self.assert_operator("atMost", OperatorCase(1, accepted=(1, -2), refused=(2, False, -math.inf, *self.MALFORMED)))
        self.assert_operator("lessThan", OperatorCase(1000, accepted=(999,), refused=(1000, False, -math.inf)))
        self.assert_operator("within", OperatorCase(1, tolerance=0.5, accepted=(1.5, 0.5), refused=(1.6, True, 10 ** 400, *self.MALFORMED)))
        self.assert_operator("within", OperatorCase(1.5, tolerance=0.5, refused=(10 ** 400,)))
        for tolerance in (True, None, math.inf, math.nan):
            self.assert_operator("within", OperatorCase(1, tolerance=tolerance, refused=(1,)))
            self.assert_operator("verticesWithin", OperatorCase(self.SQUARE, tolerance=tolerance, refused=(self.SQUARE,)))
        self.assert_operator("atLeast", OperatorCase(expected=True, refused=(1,)))

    def test_vertices_match_along_the_ring(self):
        self.assert_operator("verticesWithin", OperatorCase(self.SQUARE, tolerance=0.01, accepted=(
            self.SQUARE, self.SQUARE[2:] + self.SQUARE[:2], self.SQUARE[::-1], [[0.005, 0]] + self.SQUARE[1:],
        ), refused=(
            [[0, 0], [1, 1], [0, 1], [1, 0]], self.SQUARE[:3], self.SQUARE + self.SQUARE[:1], [],
            [[0.02, 0]] + self.SQUARE[1:], [[False, 0]] + self.SQUARE[1:], [[math.inf, 0]] + self.SQUARE[1:],
            42, [1, 2, 3, 4], *self.MALFORMED)))
        self.assert_operator("verticesWithin", OperatorCase([[], []], tolerance=0.01, refused=([[], []],)))

    def test_delays_back_off_with_jitter(self):
        self.assert_operator("backsOff", OperatorCase(self.BOUNDS, accepted=(
            [0, 0.1, 0.2, 0.4], [0.2, 0.3, 0.2, 0.5], [0, 30, 45, 40],
        ), refused=(
            [0, 0.1, 0.2], [0, 0.1, 0.2, 0.4, 0.8], [0, 0.1, 0.1, 0.5], [0.5] * 4, [0, 0.9, 0.4, 0.8], [0, 1, 2, 61],
            [0.3, 0.3, 0.3, 0.5], [0, 0.1, 0.2, True], [0, 0.1, 0.2, math.inf], 42, *self.MALFORMED)))
        for bounds in (42, *self.MALFORMED, {"lower": [0], "upper": []}, {"lower": [], "upper": []}, {"lower": [0, 0]}):
            self.assert_operator("backsOff", OperatorCase(bounds, refused=([0, 0.1], [0], [])))

    def test_equality_refuses_what_json_cannot_represent(self):
        for value in (math.inf, math.nan, {1: 2}, {1, 2}, [math.nan]):
            self.assert_operator("equals", OperatorCase(value, refused=(value,)))

    def test_conditions_do_not_confuse_booleans_with_numbers(self):
        self.assertFalse(applies({"when": {"limit": 1}}, {"limit": True}))
        self.assertTrue(applies({"when": {"limit": 1}}, {"limit": 1}))


if __name__ == "__main__":
    unittest.main()
