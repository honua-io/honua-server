# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Evaluate one run of a scenario: its observations against the answer key."""

from __future__ import annotations

from dataclasses import dataclass
from fractions import Fraction
from itertools import combinations, product
from typing import Any, Callable, Iterator

from json_schema import TYPES, canonical, is_json, is_number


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


def numeric(compare: Callable[..., bool]) -> Callable[..., bool]:
    """The comparison, false when either side is not a finite number. A boolean is not a number."""
    return lambda actual, expected, tolerance: (
        is_number(actual) and is_number(expected) and compare(actual, expected, tolerance))


def is_within(actual: Any, expected: Any, tolerance: Any) -> bool:
    """The exact difference is compared, so integers of any size are safe."""
    return (all(is_number(number) for number in (actual, expected, tolerance))
            and abs(Fraction(actual) - Fraction(expected)) <= Fraction(tolerance))


def is_number_list(value: Any) -> bool:
    return isinstance(value, list) and all(is_number(number) for number in value)


def is_vertex_list(value: Any) -> bool:
    return isinstance(value, list) and all(is_number_list(vertex) and len(vertex) == 2 for vertex in value)


def backs_off(delays: Any, bounds: Any) -> bool:
    """Whether the delays back off while each one may carry random jitter.

    There is one delay for each pair of bounds and it lies between them. A delay may be shorter than
    an earlier one, but by no more than half, and the last is at least twice the first.
    """
    if not isinstance(bounds, dict):
        return False
    lower, upper = bounds.get("lower"), bounds.get("upper")
    if not all(is_number_list(numbers) and numbers for numbers in (delays, lower, upper)):
        return False
    return (len(delays) == len(lower) == len(upper)
            and all(low <= delay <= high for low, delay, high in zip(lower, delays, upper))
            and all(2 * later >= earlier for earlier, later in combinations(delays, 2))
            and delays[-1] >= 2 * delays[0])


def vertices_match(actual: Any, expected: Any, tolerance: Any) -> bool:
    """Whether both lists walk the same ring, from any start point and in either direction."""
    if not is_vertex_list(actual) or not is_vertex_list(expected) or len(actual) != len(expected):
        return False

    def same_walk(walk: list[list[float]]) -> bool:
        return all(
            is_within(a, b, tolerance) for vertex, target in zip(walk, expected) for a, b in zip(vertex, target))

    return any(
        same_walk(direction[start:] + direction[:start])
        for direction in (actual, actual[::-1]) for start in range(len(actual)))


OBSERVATION_TYPES = {
    **{name: TYPES[name] for name in ("boolean", "integer", "number", "string")},
    "json": is_json,
    "integer-list": lambda value: isinstance(value, list) and all(TYPES["integer"](item) for item in value),
    "number-list": is_number_list,
    "string-list": lambda value: isinstance(value, list) and all(isinstance(item, str) for item in value),
    "object-list": lambda value: is_json(value) and isinstance(value, list) and all(isinstance(item, dict) for item in value),
    "coordinate-list": is_vertex_list,
}
OPERATORS = {
    "equals": lambda actual, expected, _: (
        is_json(actual) and is_json(expected) and canonical(actual) == canonical(expected)),
    "atLeast": numeric(lambda actual, expected, _: actual >= expected),
    "atMost": numeric(lambda actual, expected, _: actual <= expected),
    "lessThan": numeric(lambda actual, expected, _: actual < expected),
    "within": is_within,
    "verticesWithin": vertices_match,
    "backsOff": lambda actual, expected, _: backs_off(actual, expected),
}


def applies(assertion: dict[str, Any], parameters: dict[str, Any]) -> bool:
    return all(canonical(parameters[name]) == canonical(value) for name, value in assertion.get("when", {}).items())


@dataclass(frozen=True)
class ScenarioRun:
    parameters: dict[str, Any]
    observed: dict[str, Any]
    answer_key: dict[str, Any]


def failures(scenario: dict[str, Any], run: ScenarioRun) -> list[dict[str, Any]]:
    """The assertions that apply to these parameter values and do not hold.

    A check does not hold when its observation is missing or not of the declared type.
    """
    def is_reported(name: str) -> bool:
        return name in run.observed and OBSERVATION_TYPES[scenario["observations"][name]["type"]](run.observed[name])

    def holds(check: dict[str, Any]) -> bool:
        (source, reference), = check["expected"].items()
        if not is_reported(check["actual"]) or source == "observation" and not is_reported(reference):
            return False
        expected = {
            "key": lambda: resolve_key(run.answer_key, reference),
            "observation": lambda: run.observed[reference],
            "value": lambda: reference,
        }[source]()
        return OPERATORS[check["operator"]](run.observed[check["actual"]], expected, check.get("tolerance"))

    return [
        assertion for assertion in scenario["assertions"]
        if applies(assertion, run.parameters)
        and not any(all(holds(check) for check in alternative) for alternative in assertion.get("anyOf", [[assertion]]))]
