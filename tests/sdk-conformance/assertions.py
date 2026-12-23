# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Evaluate one run of a scenario: its observations against the answer key."""

from __future__ import annotations

from itertools import product
from typing import Any, Iterator

from json_schema import canonical


def resolve_key(answer_key: dict[str, Any], dotted_key: str) -> Any:
    value: Any = answer_key
    for segment in dotted_key.split("."):
        value = value[int(segment)] if isinstance(value, list) else value[segment]
    return value


def checks_in(assertion: dict[str, Any]) -> Iterator[dict[str, Any]]:
    for alternative in assertion.get("anyOf", [[assertion]]):
        yield from alternative


def parameter_combinations(scenario: dict[str, Any]) -> Iterator[dict[str, Any]]:
    parameters = scenario.get("parameters", {})
    for values in product(*parameters.values()):
        yield dict(zip(parameters, values))


def grows_above(delays: list[float], lower_bounds: list[float]) -> bool:
    compared = delays[:len(lower_bounds)]
    return (len(compared) == len(lower_bounds)
            and all(delay >= bound for delay, bound in zip(compared, lower_bounds))
            and compared[-1] > compared[0])


def vertices_match(actual: list[list[float]], expected: list[list[float]], tolerance: float) -> bool:
    unmatched = list(expected)
    for x, y in actual:
        match = next((v for v in unmatched if abs(v[0] - x) <= tolerance and abs(v[1] - y) <= tolerance), None)
        if match is None:
            return False
        unmatched.remove(match)
    return not unmatched


OPERATORS = {
    "equals": lambda actual, expected, _: canonical(actual) == canonical(expected),
    "atLeast": lambda actual, expected, _: actual >= expected,
    "lessThan": lambda actual, expected, _: actual < expected,
    "within": lambda actual, expected, tolerance: abs(actual - expected) <= tolerance,
    "verticesWithin": vertices_match,
    "growsAbove": lambda actual, expected, _: grows_above(actual, expected),
}


def failures(scenario: dict[str, Any], parameters: dict[str, Any], observed: dict[str, Any],
             answer_key: dict[str, Any]) -> list[dict[str, Any]]:
    """The assertions that apply to these parameter values and do not hold."""
    def applies(item: dict[str, Any]) -> bool:
        return all(parameters[name] == value for name, value in item.get("when", {}).items())

    def holds(check: dict[str, Any]) -> bool:
        (source, reference), = check["expected"].items()
        expected = {
            "key": lambda: resolve_key(answer_key, reference),
            "observation": lambda: observed[reference],
            "value": lambda: reference,
        }[source]()
        return OPERATORS[check["operator"]](observed[check["actual"]], expected, check.get("tolerance"))

    return [
        assertion for assertion in scenario["assertions"]
        if applies(assertion)
        and not any(all(holds(check) for check in alternative) for alternative in assertion.get("anyOf", [[assertion]]))]
