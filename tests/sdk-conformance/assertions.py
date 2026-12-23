# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Evaluate one run of a scenario: its observations against the answer key."""

from __future__ import annotations

from itertools import product
from typing import Any, Callable, Iterator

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


def is_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def numeric(compare: Callable[..., bool]) -> Callable[..., bool]:
    """The comparison, false when either side is not a number. A boolean is not a number."""
    return lambda actual, expected, tolerance: (
        is_number(actual) and is_number(expected) and compare(actual, expected, tolerance))


def grows_above(delays: list[float], lower_bounds: list[float]) -> bool:
    """Whether delays back off while each one may carry random jitter.

    Only the lower bounds must rise, so a delay may be shorter than the one before it. The delay at
    the last bound must exceed the first delay, and every later delay stays at or above that bound.
    """
    if len(delays) < len(lower_bounds) or not all(is_number(delay) for delay in delays):
        return False
    bounds = lower_bounds + lower_bounds[-1:] * (len(delays) - len(lower_bounds))
    return (all(delay >= bound for delay, bound in zip(delays, bounds))
            and delays[len(lower_bounds) - 1] > delays[0])


def vertices_match(actual: list[list[float]], expected: list[list[float]], tolerance: float) -> bool:
    """Whether both lists walk the same ring, from any start point and in either direction."""
    if len(actual) != len(expected) or not all(is_number(number) for vertex in actual for number in vertex):
        return False

    def same_walk(walk: list[list[float]]) -> bool:
        return all(
            len(vertex) == len(target) and all(abs(a - b) <= tolerance for a, b in zip(vertex, target))
            for vertex, target in zip(walk, expected))

    return any(
        same_walk(direction[start:] + direction[:start])
        for direction in (actual, actual[::-1]) for start in range(len(actual)))


OPERATORS = {
    "equals": lambda actual, expected, _: canonical(actual) == canonical(expected),
    "atLeast": numeric(lambda actual, expected, _: actual >= expected),
    "atMost": numeric(lambda actual, expected, _: actual <= expected),
    "lessThan": numeric(lambda actual, expected, _: actual < expected),
    "within": numeric(lambda actual, expected, tolerance: abs(actual - expected) <= tolerance),
    "verticesWithin": vertices_match,
    "growsAbove": lambda actual, expected, _: grows_above(actual, expected),
}


def applies(assertion: dict[str, Any], parameters: dict[str, Any]) -> bool:
    return all(canonical(parameters[name]) == canonical(value) for name, value in assertion.get("when", {}).items())


def failures(scenario: dict[str, Any], parameters: dict[str, Any], observed: dict[str, Any],
             answer_key: dict[str, Any]) -> list[dict[str, Any]]:
    """The assertions that apply to these parameter values and do not hold."""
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
        if applies(assertion, parameters)
        and not any(all(holds(check) for check in alternative) for alternative in assertion.get("anyOf", [[assertion]]))]
