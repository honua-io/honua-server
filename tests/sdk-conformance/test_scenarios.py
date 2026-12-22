# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the scenario list that need no database. Runs under pytest or unittest."""

from __future__ import annotations

import copy
import hashlib
import json
from pathlib import Path
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from json_schema import schema_errors  # noqa: E402

SCENARIOS = json.loads((SUITE_DIR / "scenarios.v1.json").read_text(encoding="utf-8"))
SCHEMA = json.loads((SUITE_DIR / "scenarios.schema.json").read_text(encoding="utf-8"))
EXPECTED_IDS = (
    [f"R{number:02}" for number in range(1, 18)]
    + [f"U{number:02}" for number in range(1, 4)]
    + [f"W{number:02}" for number in range(1, 11)])


def checks_with_conditions(scenario):
    for assertion in scenario["assertions"]:
        condition = assertion.get("when", {})
        for alternative in assertion.get("anyOf", [[assertion]]):
            for check in alternative:
                yield check, {**condition, **check.get("when", {})}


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
                        self.assertIn(value, scenario["parameters"][name])
                self.assertEqual(set(scenario["observations"]), used)

    def test_attachment_literals_match_the_payload_the_steps_describe(self):
        payload = b"0123456789abcdef" * 16384
        attachments = next(scenario for scenario in SCENARIOS["scenarios"] if scenario["id"] == "W09")
        literals = {check["actual"]: check["expected"]["value"] for check in attachments["assertions"]}
        self.assertEqual(hashlib.sha256(payload).hexdigest(), literals["downloadSha256"])
        self.assertEqual(len(payload), literals["downloadSize"])


if __name__ == "__main__":
    unittest.main()
