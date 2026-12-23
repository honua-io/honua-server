# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the scenario list that need no database. Runs under pytest or unittest."""

from __future__ import annotations

import copy
import hashlib
from itertools import product
import json
from pathlib import Path
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from assertions import OPERATORS, applies, failures, parameter_combinations  # noqa: E402
from json_schema import canonical, schema_errors  # noqa: E402

SCENARIOS = json.loads((SUITE_DIR / "scenarios.v1.json").read_text(encoding="utf-8"))
SCHEMA = json.loads((SUITE_DIR / "scenarios.schema.json").read_text(encoding="utf-8"))
EXPECTED_IDS = (
    [f"R{number:02}" for number in range(1, 18)]
    + [f"U{number:02}" for number in range(1, 4)]
    + [f"W{number:02}" for number in range(1, 11)])


ANSWER_KEY = {"layers": {
    "points_50k": {"count": 50250, "amountSum": 900, "rank3Count": 7, "enabledCount": 8, "nullConditionCount": 9,
                   "groups": [{}] * 6 + [{"count": 6, "amountSum": 60}]},
    "points_100k": {"count": 100500, "idsSha256": "all", "first1000IdsSha256": "first"},
    "points_filtered": {"count": 600}},
    "queries": {"group3InView": {"idsSha256": "view"}}}


def scenario_by_id(scenario_id):
    return next(scenario for scenario in SCENARIOS["scenarios"] if scenario["id"] == scenario_id)


def checks_with_conditions(scenario):
    for assertion in scenario["assertions"]:
        condition = assertion.get("when", {})
        for alternative in assertion.get("anyOf", [[assertion]]):
            for check in alternative:
                yield check, condition


def is_constraint(check, constrained):
    """Whether the check ties its observation to something this run cannot choose freely."""
    if "observation" in check["expected"]:
        return check["expected"]["observation"] in constrained
    return not (check["operator"] == "atLeast" and check["expected"].get("value", 1) <= 0)


def unconstrained_observations(scenario):
    """Observations left free by some choice of alternatives, for some combination of parameter values."""
    found = []
    for parameters in parameter_combinations(scenario):
        applicable = [assertion for assertion in scenario["assertions"] if applies(assertion, parameters)]
        for choice in product(*(range(len(assertion.get("anyOf", [None]))) for assertion in applicable)):
            checks = [
                check for assertion, index in zip(applicable, choice)
                for check in assertion.get("anyOf", [[assertion]])[index]]
            constrained = set()
            while newly := {check["actual"] for check in checks if is_constraint(check, constrained)} - constrained:
                constrained |= newly
            found += [(name, parameters, choice) for name in scenario["observations"] if name not in constrained]
    return found


def undeclared_override_conditions(scenario):
    """Conditions of tier overrides that no combination of the scenario can meet."""
    declared = {**scenario.get("parameters", {}), "transport": scenario["appliesTo"]["transports"]}
    return [
        (name, value)
        for override in scenario.get("tierOverrides", [])
        for name, value in override["when"].items()
        if canonical(value) not in map(canonical, declared.get(name, []))]


def undeclared_layers(scenarios):
    declared = {layer["name"] for layer in scenarios["layers"]}
    return [
        f"{scenario['id']} names {layer}"
        for scenario in scenarios["scenarios"] for layer in scenario["layers"] if layer not in declared]


class ScenarioListTests(unittest.TestCase):
    def test_document_matches_the_schema(self):
        self.assertEqual([], list(schema_errors(SCENARIOS, SCHEMA)))

    def test_schema_rejects_each_missing_part(self):
        for part in ("id", "tier", "layers", "appliesTo", "steps", "assertions"):
            with self.subTest(part=part):
                broken = copy.deepcopy(SCENARIOS)
                del broken["scenarios"][0][part]
                self.assertIn(f"$.scenarios[0] lacks {part}", list(schema_errors(broken, SCHEMA)))

    def test_schema_rejects_an_assertion_without_an_expected_value(self):
        broken = copy.deepcopy(SCENARIOS)
        del broken["scenarios"][0]["assertions"][0]["expected"]
        self.assertTrue(list(schema_errors(broken, SCHEMA)))

    def test_every_scenario_of_the_first_version_is_present_once(self):
        self.assertEqual(EXPECTED_IDS, [scenario["id"] for scenario in SCENARIOS["scenarios"]])

    def test_every_named_layer_is_declared(self):
        self.assertEqual([], undeclared_layers(SCENARIOS))

    def test_an_undeclared_layer_is_reported(self):
        broken = copy.deepcopy(SCENARIOS)
        broken["scenarios"][0]["layers"].append("no_such_layer")
        self.assertEqual(["R01 names no_such_layer"], undeclared_layers(broken))

    def test_assertions_use_declared_observations_and_parameters(self):
        for scenario in SCENARIOS["scenarios"]:
            with self.subTest(scenario=scenario["id"]):
                used = set()
                for check, condition in checks_with_conditions(scenario):
                    used.add(check["actual"])
                    if "observation" in check.get("expected", {}):
                        used.add(check["expected"]["observation"])
                    for name, value in condition.items():
                        self.assertIn(canonical(value), map(canonical, scenario["parameters"][name]))
                self.assertEqual(set(scenario["observations"]), used)

    def test_every_observation_is_constrained_in_every_mode_and_alternative(self):
        for scenario in SCENARIOS["scenarios"]:
            with self.subTest(scenario=scenario["id"]):
                self.assertEqual([], unconstrained_observations(scenario))

    def test_every_single_constraint_an_outcome_depends_on_is_noticed_when_removed(self):
        def without(scenario_id, removed):
            scenario = copy.deepcopy(scenario_by_id(scenario_id))
            for assertion in scenario["assertions"]:
                if "anyOf" in assertion:
                    assertion["anyOf"] = [[c for c in checks if not removed(c, assertion)] for checks in assertion["anyOf"]]
            scenario["assertions"] = [a for a in scenario["assertions"] if "anyOf" in a or not removed(a, a)]
            return {name for name, _, _ in unconstrained_observations(scenario)}

        self.assertEqual({"distinctKeyCount"}, without(
            "W02", lambda check, owner: check["actual"] == "distinctKeyCount" and owner["when"] == {"key": "absent"}))
        self.assertEqual({"reportedPartial"}, without(
            "R03", lambda check, owner: check["actual"] == "reportedPartial" and owner["when"] == {"mode": "default"}))
        self.assertEqual({"largeDrawnCount", "loadedRowCount"}, without(
            "U02", lambda check, _: check["actual"] == "loadedRowCount" and check["operator"] != "equals"))

    def test_a_lower_bound_of_zero_or_a_free_observation_constrains_nothing(self):
        self.assertFalse(is_constraint({"operator": "atLeast", "expected": {"value": 0}}, set()))
        self.assertFalse(is_constraint({"operator": "equals", "expected": {"observation": "free"}}, set()))
        self.assertTrue(is_constraint({"operator": "equals", "expected": {"observation": "bound"}}, {"bound"}))

    def test_tier_overrides_use_declared_parameters_and_transports(self):
        for scenario in SCENARIOS["scenarios"]:
            with self.subTest(scenario=scenario["id"]):
                self.assertEqual([], undeclared_override_conditions(scenario))

    def test_an_undeclared_override_condition_is_reported(self):
        broken = copy.deepcopy(scenario_by_id("R03"))
        del broken["parameters"]["pageSize"]
        self.assertEqual([("pageSize", 100)], undeclared_override_conditions(broken))

    def test_schema_rejects_invalid_values(self):
        def duplicate(member, name):
            return lambda document: document[member][1].update({name: document[member][0][name]})

        def first_expected(document):
            return document["scenarios"][0]["assertions"][0]["expected"]

        invalid = {
            "duplicate layer id": duplicate("layers", "id"),
            "duplicate layer name": duplicate("layers", "name"),
            "duplicate scenario id": duplicate("scenarios", "id"),
            "null parameter value": lambda document: document["scenarios"][0]["parameters"].update(readPath=[None]),
            "nested parameter value": lambda document: document["scenarios"][0]["parameters"].update(readPath=[[1]]),
            "equal numbers": lambda document: document["scenarios"][1]["parameters"].update(pageSize=[1, 1.0]),
            "empty key segments": lambda document: first_expected(document).update(key=".."),
            "blank key": lambda document: first_expected(document).update(key=" "),
            "key with a trailing line feed": lambda document: first_expected(document).update(key="service.name\n"),
            "version with a trailing line feed": lambda document: document.update(version="1.0.0\n"),
            "scenario id with a trailing line feed": lambda document: document["scenarios"][0].update(id="R01\n"),
            "scenarios that are not objects": lambda document: document["scenarios"].extend([42, "id"]),
            "condition inside an alternative": lambda document: next(
                assertion for assertion in document["scenarios"][2]["assertions"] if "anyOf" in assertion
            )["anyOf"][0][0].update(when={"mode": "default"}),
        }
        for name, damage in invalid.items():
            with self.subTest(name):
                broken = copy.deepcopy(SCENARIOS)
                damage(broken)
                self.assertTrue(list(schema_errors(broken, SCHEMA)))

    def test_distinct_items_follow_json_equality(self):
        unique = {"uniqueItems": True}
        self.assertEqual([], list(schema_errors([1, True, "1", [1], {"a": 1}], unique)))
        for equal_pair in ([1, 1.0], [[1], [1.0]], [{"a": 1, "b": 2}, {"b": 2.0, "a": 1}]):
            with self.subTest(equal_pair):
                self.assertTrue(list(schema_errors(equal_pair, unique)))

    def test_a_dollar_sign_anchors_only_where_the_pattern_means_it(self):
        self.assertEqual([], list(schema_errors("a$", {"pattern": r"^a\$$"})))
        self.assertEqual([], list(schema_errors("$", {"pattern": "^[$]$"})))
        self.assertTrue(list(schema_errors("$\n", {"pattern": "^[$]$"})))

    def test_reconnect_lower_bounds_never_fall(self):
        bounds = [
            check["expected"]["value"] for scenario in SCENARIOS["scenarios"]
            for check, _ in checks_with_conditions(scenario) if check["operator"] == "growsAbove"]
        self.assertEqual([sorted(values) for values in bounds], bounds)
        self.assertGreater(len(bounds), 0)

    def test_attachment_literals_match_the_payload_the_steps_describe(self):
        payload = b"0123456789abcdef" * 16384
        attachments = next(scenario for scenario in SCENARIOS["scenarios"] if scenario["id"] == "W09")
        literals = {check["actual"]: check["expected"]["value"] for check in attachments["assertions"]}
        self.assertEqual(hashlib.sha256(payload).hexdigest(), literals["downloadSha256"])
        self.assertEqual(len(payload), literals["downloadSize"])


class AlternativeOutcomeTests(unittest.TestCase):
    """Each accepted outcome passes, and the same outcome with one wrong value does not."""

    def assert_outcomes(self, scenario_id, parameters, accepted, wrong_values):
        scenario = scenario_by_id(scenario_id)
        self.assertEqual([], failures(scenario, parameters, accepted, ANSWER_KEY))
        for name, wrong in wrong_values:
            with self.subTest(scenario=scenario_id, observation=name, wrong=wrong):
                self.assertTrue(failures(scenario, parameters, {**accepted, name: wrong}, ANSWER_KEY))

    def test_read_past_one_hundred_pages(self):
        complete = {"errorKind": "none", "rowCount": 100500, "idsSha256": "all", "invalidRowCount": 0,
                    "distinctIdCount": 100500, "reportedPartial": False}
        for mode in ("default", "slow-stream"):
            self.assert_outcomes("R03", {"mode": mode, "pageSize": 100}, complete, [
                ("rowCount", 100100), ("distinctIdCount", 100100), ("idsSha256", "some"), ("errorKind", "other"),
                ("reportedPartial", True), ("invalidRowCount", 1)])
        stopped = {**complete, "errorKind": "limit", "rowCount": 0, "distinctIdCount": 0,
                   "idsSha256": hashlib.sha256(b"").hexdigest()}
        self.assert_outcomes("R03", {"mode": "default", "pageSize": 100}, stopped, [
            ("rowCount", 100), ("distinctIdCount", 500), ("idsSha256", "some"), ("errorKind", "other"),
            ("errorKind", "none"), ("reportedPartial", True), ("invalidRowCount", 1)])
        self.assertTrue(failures(scenario_by_id("R03"), {"mode": "slow-stream", "pageSize": 100}, stopped, ANSWER_KEY))
        self.assert_outcomes(
            "R03", {"mode": "caller-cap", "pageSize": 100},
            {**complete, "rowCount": 1000, "distinctIdCount": 1000, "idsSha256": "first", "reportedPartial": True}, [
                ("distinctIdCount", 1), ("rowCount", 0), ("idsSha256", "all"), ("errorKind", "other"),
                ("reportedPartial", False), ("invalidRowCount", 999)])

    def test_dashboard_totals(self):
        complete = {"saysPartial": False, "shownCount": 50250, "shownAmountSum": 900, "loadedRowCount": 50250,
                    "loadedAmountSum": 900, "rank3Count": 7, "enabledCount": 8, "unknownCount": 9, "lateResponseCount": 1,
                    "settledCount": 6, "settledAmountSum": 60, "failedLoadState": "error"}
        self.assert_outcomes("U01", {}, complete, [
            ("saysPartial", True), ("shownCount", 0), ("shownAmountSum", 0), ("lateResponseCount", 0),
            ("settledCount", 5), ("settledAmountSum", 0), ("failedLoadState", "empty"), ("loadedRowCount", 50251),
            ("loadedAmountSum", 901)])
        partial = {**complete, "saysPartial": True, "shownCount": 1000, "loadedRowCount": 1000,
                   "shownAmountSum": 20, "loadedAmountSum": 20}
        self.assert_outcomes("U01", {}, partial, [("saysPartial", False), ("shownCount", 0), ("shownAmountSum", 0)])
        self.assert_outcomes("U01", {}, partial, [("loadedRowCount", 1), ("loadedAmountSum", 0)])
        for impossible in ({"shownCount": 0, "loadedRowCount": 0}, {"shownAmountSum": 0, "loadedAmountSum": 0},
                           {"shownAmountSum": 901, "loadedAmountSum": 901}):
            self.assertTrue(failures(scenario_by_id("U01"), {}, {**partial, **impossible}, ANSWER_KEY))

    def test_map_features(self):
        complete = {"defaultDrawnCount": 600, "saysPartial": False, "largeDrawnCount": 50250, "loadedRowCount": 50250,
                    "filteredViewIdsSha256": "view", "viewKept": True, "sliderSteps": 1, "errorEventCount": 1}
        self.assert_outcomes("U02", {}, complete, [("largeDrawnCount", 0), ("saysPartial", True), ("loadedRowCount", 1000)])
        partial = {**complete, "saysPartial": True, "largeDrawnCount": 1000, "loadedRowCount": 1000}
        self.assert_outcomes("U02", {}, partial, [("largeDrawnCount", 0), ("saysPartial", False)])
        self.assertTrue(failures(scenario_by_id("U02"), {}, {**partial, "largeDrawnCount": 0, "loadedRowCount": 0}, ANSWER_KEY))

    def test_live_updates(self):
        complete = {"distinctChangeCount": 100, "unknownChangeCount": 0, "changesAfterReconnectCount": 10,
                    "gapNoticeCount": 0, "reconnectAttemptCount": 6, "reconnectDelays": [0.5, 0.9, 0.8, 1.7, 1.6]}
        self.assert_outcomes("W10", {}, complete, [
            ("distinctChangeCount", 99), ("distinctChangeCount", True), ("unknownChangeCount", 1), ("changesAfterReconnectCount", 0),
            ("reconnectAttemptCount", 5), ("reconnectDelays", [0.5, 0.9]), ("reconnectDelays", []),
            ("reconnectDelays", [2, 2, 2, 2, 2]), ("reconnectDelays", [0.1, 0.1, 0.1, 0.1, 0.2])])
        self.assert_outcomes("W10", {}, {**complete, "gapNoticeCount": 1, "distinctChangeCount": 40}, [
            ("distinctChangeCount", 0), ("distinctChangeCount", 39), ("gapNoticeCount", 0)])

    def test_second_origin(self):
        followed = {"firstOriginCredentialCount": 1, "secondOriginRequestCount": 1, "refusedWithTypedError": False,
                    "credentialCount": 0}
        self.assert_outcomes("R13", {}, followed, [
            ("firstOriginCredentialCount", 0), ("firstOriginCredentialCount", True), ("secondOriginRequestCount", 0),
            ("refusedWithTypedError", True), ("credentialCount", 1)])
        refused = {**followed, "secondOriginRequestCount": 0, "refusedWithTypedError": True}
        self.assert_outcomes("R13", {}, refused, [("secondOriginRequestCount", 1), ("refusedWithTypedError", False)])

    def test_writes_without_a_key(self):
        reported = {"newRowCount": 1, "requestCount": 1, "distinctKeyCount": 0, "outcome": "unknown"}
        self.assert_outcomes("W02", {"key": "absent"}, reported, [
            ("newRowCount", 2), ("requestCount", 2), ("distinctKeyCount", 1), ("outcome", "applied")])


class OperatorTests(unittest.TestCase):
    SQUARE = [[0, 0], [1, 0], [1, 1], [0, 1]]
    BOUNDS = [0.1, 0.2, 0.4]

    def assert_operator(self, operator, expected, tolerance=None, accepted=(), refused=()):
        for wanted, values in ((True, accepted), (False, refused)):
            for actual in values:
                with self.subTest(operator=operator, actual=actual):
                    self.assertIs(wanted, OPERATORS[operator](actual, expected, tolerance))

    def test_numeric_operators_refuse_booleans(self):
        self.assert_operator("atLeast", 1, accepted=(1, 2.5), refused=(0, True, None))
        self.assert_operator("atMost", 1, accepted=(1, -2), refused=(2, False, None))
        self.assert_operator("lessThan", 1000, accepted=(999,), refused=(1000, False))
        self.assert_operator("within", 1, 0.5, accepted=(1.5, 0.5), refused=(1.6, True))
        self.assert_operator("atLeast", True, refused=(1,))

    def test_vertices_match_along_the_ring(self):
        self.assert_operator("verticesWithin", self.SQUARE, 0.01, accepted=(
            self.SQUARE, self.SQUARE[2:] + self.SQUARE[:2], self.SQUARE[::-1], [[0.005, 0]] + self.SQUARE[1:],
        ), refused=(
            [[0, 0], [1, 1], [0, 1], [1, 0]], self.SQUARE[:3], self.SQUARE + self.SQUARE[:1], [],
            [[0.02, 0]] + self.SQUARE[1:], [[False, 0]] + self.SQUARE[1:]))

    def test_delays_back_off_with_jitter(self):
        self.assert_operator("growsAbove", self.BOUNDS, accepted=(
            [0.1, 0.2, 0.4], [0.3, 0.2, 0.5], [0.1, 0.2, 0.7, 0.4],
        ), refused=(
            [0.1, 0.2], [0.1, 0.1, 0.5], [0.5, 0.5, 0.5], [0.1, 0.2, 0.4, 0.3], [0.1, 0.2, 0.4, 0], [0.1, 0.2, True], []))

    def test_conditions_do_not_confuse_booleans_with_numbers(self):
        self.assertFalse(applies({"when": {"limit": 1}}, {"limit": True}))
        self.assertTrue(applies({"when": {"limit": 1}}, {"limit": 1}))


if __name__ == "__main__":
    unittest.main()
