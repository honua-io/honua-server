# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the exact limits of observation types, operators and schema keywords. Needs no database."""

from __future__ import annotations

import math
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from assertions import OBSERVATION_TYPES, OPERATORS, ScenarioRun, checks_in, failures  # noqa: E402
from json_schema import schema_errors  # noqa: E402


class ObservationTypeTests(unittest.TestCase):
    def test_a_list_type_accepts_only_a_list_of_its_items(self):
        cases = {
            "integer-list": ([[], [1, 2]], [None, "", {}, ["a"], [1, "a"], [1, 1.5], [True]]),
            "string-list": ([[], ["a", ""]], [None, "", "ab", {}, [1], ["a", 1]]),
            "object-list": ([[], [{}, {"a": 1}]], [None, "", {}, [1], [{}, 1], [{"a": math.inf}]]),
            "coordinate-list": ([[], [[0, 1], [2.5, 3]]], [None, "", {}, [[0]], [[0, 1], [2]], [[0, 1], [2, "3"]]]),
        }
        for name, (accepted, refused) in cases.items():
            for values, is_accepted in ((accepted, True), (refused, False)):
                for value in values:
                    with self.subTest(type=name, value=value):
                        self.assertIs(OBSERVATION_TYPES[name](value), is_accepted)

    def test_a_referenced_observation_must_have_its_declared_type(self):
        check = {"actual": "rows", "operator": "equals", "expected": {"observation": "events"}}
        scenario = {"observations": {"rows": {"type": "integer"}, "events": {"type": "integer"}}, "assertions": [check]}
        self.assertEqual([], failures(scenario, ScenarioRun({}, {"rows": 1, "events": 1}, {})))
        for observed in ({"rows": 1, "events": 1.0}, {"rows": 1}):
            with self.subTest(observed):
                self.assertEqual([check], failures(scenario, ScenarioRun({}, observed, {})))


    def test_the_checks_of_every_alternative_are_found(self):
        first, second, third = ({"actual": name} for name in ("a", "b", "c"))
        self.assertEqual([first, second, third], list(checks_in({"anyOf": [[first, second], [third]]})))
        self.assertEqual([first], list(checks_in(first)))


class OperatorBoundaryTests(unittest.TestCase):
    def test_lists_are_equal_only_when_their_items_are(self):
        self.assertTrue(OPERATORS["equals"]([1, [2]], [1.0, [2]], None))
        for other in ([1, [3]], [1], [[2], 1]):
            with self.subTest(other):
                self.assertFalse(OPERATORS["equals"]([1, [2]], other, None))

    def test_equals_refuses_a_number_json_cannot_hold(self):
        for value in (math.inf, [math.inf], {"a": -math.inf}):
            with self.subTest(value):
                self.assertFalse(OPERATORS["equals"](value, value, None))

    def test_a_backoff_may_touch_each_of_its_limits(self):
        cases = {
            "every delay is on both bounds and the last is twice the first": ([1, 2], [1, 2], [1, 2]),
            "a delay is half of an earlier one": ([2, 1, 5], [1, 1, 1], [9, 9, 9]),
        }
        for name, (delays, lower, upper) in cases.items():
            with self.subTest(name):
                self.assertTrue(OPERATORS["backsOff"](delays, {"lower": lower, "upper": upper}, None))

    def test_vertices_never_match_an_expected_value_of_another_shape(self):
        for expected in ([[0]], [[0, 0, 0]], ["ab"], [[]]):
            with self.subTest(expected):
                self.assertFalse(OPERATORS["verticesWithin"]([[0, 0]], expected, 0))


class SchemaKeywordTests(unittest.TestCase):
    def assert_valid(self, value, schema):
        with self.subTest(value=value, schema=schema):
            self.assertEqual([], list(schema_errors(value, schema)))

    def assert_invalid(self, value, schema):
        with self.subTest(value=value, schema=schema):
            self.assertEqual(1, len(list(schema_errors(value, schema))))

    def test_a_limit_is_exact(self):
        cases = [
            ({"minLength": 2}, "ab", "a"),
            ({"minItems": 2}, [1, 2], [1]),
            ({"minProperties": 1}, {"a": 1}, {}),
            ({"minimum": 3}, 3, 2.9),
            ({"exclusiveMinimum": 3}, 3.1, 3),
        ]
        for schema, valid, invalid in cases:
            self.assert_valid(valid, schema)
            self.assert_invalid(invalid, schema)

    def test_a_keyword_says_nothing_about_a_value_of_another_type(self):
        cases = [
            ({"pattern": "^a$"}, 5),
            ({"minLength": 1}, []),
            ({"minItems": 1}, ""),
            ({"minProperties": 1}, []),
            ({"minimum": 3}, "a"),
            ({"minimum": 3}, True),
            ({"exclusiveMinimum": 3}, "a"),
            ({"exclusiveMinimum": 3}, True),
            ({"uniqueItems": True}, "aa"),
            ({"x-uniqueBy": ["id"]}, 5),
            ({"items": {"type": "integer"}}, "ab"),
        ]
        for schema, value in cases:
            self.assert_valid(value, schema)

    def test_repeated_items_are_allowed_unless_they_must_be_unique(self):
        self.assert_valid([1, 1], {"uniqueItems": False})
        self.assert_invalid([1, 1], {"uniqueItems": True})

    def test_a_type_or_constant_refuses_every_other_value(self):
        cases = [({"type": "array"}, [], {}), ({"type": "integer"}, 1, True), ({"const": "a"}, "a", "b")]
        for schema, valid, invalid in cases:
            self.assert_valid(valid, schema)
            self.assert_invalid(invalid, schema)

    def test_an_undeclared_property_is_refused(self):
        closed = {"properties": {"a": {}}, "additionalProperties": False}
        self.assert_valid({"a": 1}, closed)
        self.assert_invalid({"a": 1, "b": 1}, closed)

    def test_an_unsupported_keyword_is_an_error(self):
        with self.assertRaisesRegex(ValueError, "unsupported schema keyword maxLength"):
            list(schema_errors("a", {"maxLength": 1}))


if __name__ == "__main__":
    unittest.main()
