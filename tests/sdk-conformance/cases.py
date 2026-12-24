# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Which combinations of scenario, transport and parameter values each SDK runs at each tier."""

from __future__ import annotations

from collections import Counter
from itertools import accumulate
from typing import Any, Iterator, NamedTuple

from assertions import applies, parameter_combinations
from json_schema import canonical

TIERS = ("pr", "nightly", "candidate")
SDKS = ("dotnet", "python", "js", "mobile")
READ_PATH_PARAMETERS = ("readPath", "path", "source")


class Combination(NamedTuple):
    scenario: str
    transport: str
    parameters: Any

    @classmethod
    def of(cls, entry: dict[str, Any]) -> Combination:
        return cls(entry["scenario"], entry["transport"], canonical(entry.get("parameters", {})))


class Case(NamedTuple):
    scenario: dict[str, Any]
    transport: str
    parameters: dict[str, Any]

    @property
    def key(self) -> Combination:
        return Combination(self.scenario["id"], self.transport, canonical(self.parameters))

    @property
    def tier(self) -> str:
        values = {**self.parameters, "transport": self.transport}
        overrides = (override["tier"] for override in self.scenario.get("tierOverrides", [])
                     if applies(override, values))
        return next(overrides, self.scenario["tier"])

    def is_covered_by(self, gap: dict[str, Any]) -> bool:
        return (gap["scenario"] == self.scenario["id"] and gap["transport"] == self.transport
                and all(name in self.parameters for name in gap.get("parameters", {}))
                and applies({"when": gap.get("parameters", {})}, self.parameters))


def label(scenario: str, transport: str, parameters: dict[str, Any]) -> str:
    values = ", ".join(f"{name}={value}" for name, value in parameters.items())
    return f"{scenario} on {transport}" + (f" with {values}" if values else "")


class Suite(NamedTuple):
    scenarios: dict[str, Any]
    sdks: dict[str, Any]
    gaps: list[dict[str, Any]]


def can_occur(scenario: dict[str, Any], values: dict[str, Any]) -> bool:
    return not any(applies(exception, values) for exception in scenario.get("exceptions", []))


def as_variant(scenario: dict[str, Any], variant: dict[str, Any]) -> dict[str, Any]:
    return {**scenario, **{part: variant[part] for part in ("observations", "assertions") if part in variant}}


def judged_for(scenario: dict[str, Any], values: dict[str, Any]) -> dict[str, Any]:
    """The scenario as it counts for these values: with what the first variant that applies replaces."""
    applicable = (variant for variant in scenario.get("variants", []) if applies(variant, values))
    return as_variant(scenario, next(applicable, {}))


def cases_for(suite: Suite, sdk: str) -> Iterator[Case]:
    """What the scenario list asks for, can occur and the SDK supports."""
    supported = suite.sdks[sdk]["readPaths"]
    for scenario in suite.scenarios["scenarios"]:
        if sdk not in scenario["appliesTo"]["sdks"]:
            continue
        for transport in filter(supported.__contains__, scenario["appliesTo"]["transports"]):
            yield from (
                Case(judged_for(scenario, {**parameters, "transport": transport}), transport, parameters)
                for parameters in parameter_combinations(scenario)
                if can_occur(scenario, {**parameters, "transport": transport})
                and all(parameters.get(name) in (None, *supported[transport]) for name in READ_PATH_PARAMETERS))


def is_required(case: Case, tier: str) -> bool:
    """A later tier also runs everything the earlier ones do, and none an optional scenario."""
    return "optional" not in case.scenario and TIERS.index(case.tier) <= TIERS.index(tier)


def required_counts(suite: Suite, sdk: str) -> dict[str, int]:
    """How many combinations the SDK runs at each tier, those of the earlier tiers included."""
    added = Counter(case.tier for case in cases_for(suite, sdk) if "optional" not in case.scenario)
    return dict(zip(TIERS, accumulate(added[tier] for tier in TIERS)))


def count_problems(suite: Suite) -> Iterator[str]:
    """Where a change to the scenario list altered what an SDK has to run and nobody confirmed it in sdks.v1.json."""
    for sdk, support in suite.sdks.items():
        counts = required_counts(suite, sdk)
        if support["requiredCases"] != counts:
            yield f"sdks.v1.json requires {support['requiredCases']} cases of {sdk}, but the scenario list gives {counts}"


def process_problems(suite: Suite) -> Iterator[str]:
    """Which processes that take a layer an SDK with geoprocessing does not have to run, although they are not excused."""
    for sdk, support in suite.sdks.items():
        if "ogc-processes" not in support["readPaths"]:
            continue
        covered = {case.scenario["id"] for case in cases_for(suite, sdk) if "optional" not in case.scenario}
        yield from (f"no scenario covers {process['id']} for {sdk}, although the list of processes names {process['scenario']}"
                    for process in suite.scenarios["processes"] if "scenario" in process and process["scenario"] not in covered)
