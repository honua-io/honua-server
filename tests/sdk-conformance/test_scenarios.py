# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the scenario list schema and constraints. Needs no database; runs under pytest or unittest."""

from __future__ import annotations

import copy
import hashlib
from itertools import product
import math
from pathlib import Path
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from assertions import applies, parameter_combinations  # noqa: E402
from cases import as_variant  # noqa: E402
from json_schema import canonical, load_json, schema_errors  # noqa: E402

SCENARIOS = load_json((SUITE_DIR / "scenarios.v1.json").read_text(encoding="utf-8"))
SCHEMA = load_json((SUITE_DIR / "scenarios.schema.json").read_text(encoding="utf-8"))
EXPECTED_IDS = (
    [f"R{number:02}" for number in range(1, 32)]
    + [f"U{number:02}" for number in range(1, 5)]
    + [f"W{number:02}" for number in range(1, 11)])


def scenario_by_id(scenario_id):
    return next(scenario for scenario in SCENARIOS["scenarios"] if scenario["id"] == scenario_id)


def scenarios_and_variants():
    for scenario in SCENARIOS["scenarios"]:
        yield scenario
        yield from (as_variant(scenario, variant) for variant in scenario.get("variants", []))


def checks_with_conditions(scenario):
    for assertion in scenario["assertions"]:
        condition = assertion.get("when", {})
        for alternative in assertion.get("anyOf", [[assertion]]):
            for check in alternative:
                yield check, condition


def bounds_set_by(check, constrained):
    """The sides, lower and upper, on which the check ties its observation to something the run cannot choose."""
    (source, reference), = check["expected"].items()
    if source == "observation" and reference not in constrained:
        return set()
    if check["operator"] == "atLeast":
        return {"lower"} if source == "value" and reference > 0 else set()
    if check["operator"] in ("atMost", "lessThan"):
        return {"upper"}
    if check["operator"] == "backsOff" and not (reference["lower"] and reference["upper"]):
        return set()
    return {"lower", "upper"}


def bounded_on_both_sides(checks):
    """The observations these checks hold together, following references from one observation to another."""
    constrained = set()
    while True:
        sides = {}
        for check in checks:
            sides.setdefault(check["actual"], set()).update(bounds_set_by(check, constrained))
        bounded = {name for name, found in sides.items() if found == {"lower", "upper"}}
        if bounded == constrained:
            return constrained
        constrained = bounded


def unconstrained_observations(scenario):
    """Observations left free by some choice of alternatives, for some combination of parameter values."""
    found = []
    for parameters in parameter_combinations(scenario):
        applicable = [assertion for assertion in scenario["assertions"] if applies(assertion, parameters)]
        for choice in product(*(range(len(assertion.get("anyOf", [None]))) for assertion in applicable)):
            checks = [
                check for assertion, index in zip(applicable, choice)
                for check in assertion.get("anyOf", [[assertion]])[index]]
            constrained = bounded_on_both_sides(checks)
            found += [(name, parameters, choice) for name in scenario["observations"] if name not in constrained]
    return found


def undeclared_conditions(scenario):
    """Conditions of tier overrides and exceptions that no combination of the scenario can meet."""
    declared = {**scenario.get("parameters", {}), "transport": scenario["appliesTo"]["transports"]}
    return [
        (name, value)
        for entry in (*scenario.get("tierOverrides", []), *scenario.get("exceptions", []), *scenario.get("variants", []))
        for name, value in entry["when"].items()
        if canonical(value) not in map(canonical, declared.get(name, []))]


def undeclared_layers(scenarios):
    declared = {layer["name"] for layer in scenarios["layers"]}
    return [
        f"{scenario['id']} names {layer}"
        for scenario in scenarios["scenarios"] for layer in scenario["layers"] if layer not in declared]


def invalid_value_cases():
    def duplicate(member, name):
        return lambda document: document[member][1].update({name: document[member][0][name]})

    def first_expected(document):
        return document["scenarios"][0]["assertions"][0]["expected"]

    def check_with(document, scenario_id, operator):
        scenario = next(item for item in document["scenarios"] if item["id"] == scenario_id)
        return next(check for check, _ in checks_with_conditions(scenario) if check["operator"] == operator)

    return {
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
        "infinite tolerance": lambda document: check_with(document, "R07", "within").update(tolerance=math.inf),
        "boolean tolerance": lambda document: check_with(document, "R07", "within").update(tolerance=True),
        "infinite literal": lambda document: check_with(document, "W10", "atMost").update(expected={"value": math.inf}),
        "empty backoff list": lambda document: check_with(document, "W10", "backsOff").update(expected={"value": []}),
        "text for backoff": lambda document: check_with(document, "W10", "backsOff").update(expected={"value": "nope"}),
        "empty backoff bounds": lambda document: check_with(document, "W10", "backsOff")["expected"]["value"].update(lower=[]),
        "infinite backoff bound": lambda document: check_with(
            document, "W10", "backsOff")["expected"]["value"].update(upper=[math.inf] * 6),
        "condition inside an alternative": lambda document: next(
            assertion for assertion in document["scenarios"][2]["assertions"] if "anyOf" in assertion
        )["anyOf"][0][0].update(when={"mode": "default"}),
    }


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
        for scenario in scenarios_and_variants():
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
        for scenario in scenarios_and_variants():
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

    def test_a_one_sided_bound_leaves_an_observation_unconstrained(self):
        lower = {"actual": "x", "operator": "atLeast", "expected": {"value": 1}}
        upper = {"actual": "x", "operator": "atMost", "expected": {"key": "layers.points_50k.count"}}
        below = {"actual": "x", "operator": "lessThan", "expected": {"value": 1000}}
        for checks in ([lower], [upper], [below], [upper, below],
                       [{**lower, "expected": {"value": 0}}, upper],
                       [{**lower, "expected": {"key": "layers.points_50k.count"}}, upper],
                       [{"actual": "x", "operator": "equals", "expected": {"observation": "free"}}],
                       [{"actual": "x", "operator": "backsOff", "expected": {"value": {"lower": [], "upper": []}}}]):
            with self.subTest(checks):
                self.assertEqual(set(), bounded_on_both_sides(checks))
        tied = {"actual": "y", "operator": "equals", "expected": {"observation": "x"}}
        self.assertEqual({"x", "y"}, bounded_on_both_sides([tied, lower, upper]))

    def test_an_exact_count_turned_into_a_bound_is_reported(self):
        for operator in ("atMost", "lessThan", "atLeast"):
            with self.subTest(operator):
                broken = copy.deepcopy(scenario_by_id("R01"))
                next(a for a in broken["assertions"] if a["actual"] == "rowCount")["operator"] = operator
                self.assertEqual({"rowCount"}, {name for name, _, _ in unconstrained_observations(broken)})

    def test_tier_overrides_and_exceptions_use_declared_parameters_and_transports(self):
        for scenario in SCENARIOS["scenarios"]:
            with self.subTest(scenario=scenario["id"]):
                self.assertEqual([], undeclared_conditions(scenario))

    def test_an_undeclared_condition_is_reported(self):
        for scenario_id, parameter, reported in (("R03", "pageSize", [100]), ("W02", "key", ["absent"])):
            broken = copy.deepcopy(scenario_by_id(scenario_id))
            del broken["parameters"][parameter]
            self.assertEqual([(parameter, value) for value in reported], undeclared_conditions(broken))

    def test_an_exception_without_a_reason_is_refused(self):
        broken = copy.deepcopy(SCENARIOS)
        del next(scenario for scenario in broken["scenarios"] if scenario["id"] == "W02")["exceptions"][0]["reason"]
        self.assertTrue(list(schema_errors(broken, SCHEMA)))

    def test_schema_rejects_invalid_values(self):
        for name, damage in invalid_value_cases().items():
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

    def test_backoff_bounds_pair_up_and_the_lower_ones_never_fall(self):
        checks = {scenario["id"]: check for scenario in SCENARIOS["scenarios"]
                  for check, _ in checks_with_conditions(scenario) if check["operator"] == "backsOff"}
        self.assertEqual({"W10"}, checks.keys())
        bounds = checks["W10"]["expected"]["value"]
        self.assertEqual(sorted(bounds["lower"]), bounds["lower"])
        attempts = next(check["expected"]["value"] for check, _ in checks_with_conditions(scenario_by_id("W10"))
                        if check["actual"] == "reconnectAttemptCount")
        self.assertEqual([attempts] * 2, [len(bounds["lower"]), len(bounds["upper"])])

    def test_non_finite_numbers_are_not_json(self):
        for text in ("Infinity", "-Infinity", "NaN", "1e999", "[-1e999]"):
            with self.subTest(text), self.assertRaises(ValueError):
                load_json(text)
        self.assertEqual([1, 2.5], load_json("[1, 2.5]"))
        for value in (math.inf, -math.inf, math.nan):
            with self.subTest(value):
                self.assertTrue(list(schema_errors(value, {"type": "number"})))
                self.assertTrue(list(schema_errors({"value": [value]}, {})))

    def test_attachment_literals_match_the_payload_the_steps_describe(self):
        payload = b"0123456789abcdef" * 16384
        attachments = next(scenario for scenario in SCENARIOS["scenarios"] if scenario["id"] == "W09")
        literals = {check["actual"]: check["expected"]["value"] for check in attachments["assertions"]}
        self.assertEqual(hashlib.sha256(payload).hexdigest(), literals["downloadSha256"])
        self.assertEqual(len(payload), literals["downloadSize"])

    def test_w10_states_the_reconnect_attempt_count_setting(self):
        steps = " ".join(scenario_by_id("W10")["steps"]).lower()
        self.assertIn("reconnect-attempt count", steps)
        self.assertIn("6", steps)

    def test_every_gp_matrix_tool_has_a_scenario_row(self):
        matrix = load_json((SUITE_DIR / "gp_matrix.v1.json").read_text(encoding="utf-8"))
        matrix_tools = [tool["processId"] for tool in matrix["tools"]]
        scenario_tools = [scenario["processId"] for scenario in SCENARIOS["scenarios"] if "processId" in scenario]
        self.assertEqual(matrix_tools, scenario_tools)


if __name__ == "__main__":
    unittest.main()
