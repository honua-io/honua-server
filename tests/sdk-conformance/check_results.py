#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Decide whether one SDK's conformance run is complete and green.

Every combination of scenario, transport and parameter values that applies to the SDK at the tier must have a
result whose observations satisfy the assertions, or a gap in gaps.v1.json that has not expired. A result that
says passed is evaluated again, and one that says failed or skipped never passes. What applies to an SDK is decided by sdks.v1.json and the scenario list, both kept here.
"""

from __future__ import annotations

import argparse
from collections import Counter
from datetime import date, datetime, timedelta, timezone
import json
from pathlib import Path
import sys
from typing import Any, Iterator, NamedTuple

from assertions import applies, failures, parameter_combinations
from json_schema import canonical, load_json, schema_errors

SUITE_DIR = Path(__file__).resolve().parent
TIERS = ("pr", "nightly", "candidate")
SDKS = ("dotnet", "python", "js", "mobile")
# The proxy and the second origin speak HTTP/1.1.
NOT_PROVIDED_OVER_HTTP2 = frozenset({"fault-proxy", "request-recorder", "second-origin", "path-prefix"})
LONGEST_GAP = timedelta(days=30)


class InvalidInput(ValueError):
    """A file does not have the shape its schema describes."""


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


def cases_for(scenarios: dict[str, Any], sdks: dict[str, Any], sdk: str) -> Iterator[Case]:
    """What the scenario list asks for and the SDK supports."""
    supported = sdks[sdk]
    for scenario in scenarios["scenarios"]:
        if sdk in scenario["appliesTo"]["sdks"]:
            for transport in scenario["appliesTo"]["transports"]:
                if transport in supported["transports"]:
                    for parameters in parameter_combinations(scenario):
                        if "readPath" not in parameters or parameters["readPath"] in supported["readPaths"]:
                            yield Case(scenario, transport, parameters)


def not_provided(case: Case, sdks: dict[str, Any], sdk: str) -> list[str]:
    """What the scenario requires and the environment cannot provide on this transport."""
    if case.transport not in sdks[sdk]["http2Transports"]:
        return []
    return sorted(NOT_PROVIDED_OVER_HTTP2.intersection(case.scenario.get("requires", [])))


def is_required(case: Case, tier: str) -> bool:
    """A later tier also runs everything the earlier ones do."""
    return TIERS.index(case.tier) <= TIERS.index(tier)


def problem_with(case: Case, result: dict[str, Any] | None, answer_key: dict[str, Any]) -> str | None:
    if result is None:
        return "has no result"
    if result["status"] == "skipped":
        return f"was skipped: {result.get('message', 'no reason given')}"
    broken = failures(case.scenario, case.parameters, result["observations"], answer_key)
    if broken:
        return "does not satisfy " + "; ".join(json.dumps(assertion) for assertion in broken)
    if result["status"] == "failed":
        return f"reports a failure: {result.get('message', 'no reason given')}"
    return None


def gap_label(gap: dict[str, Any]) -> str:
    return f"the {gap['sdk']} gap for {label(gap['scenario'], gap['transport'], gap.get('parameters', {}))} ({gap['ticket']})"


def gap_list_problems(gaps: list[dict[str, Any]], scenarios: dict[str, Any], sdks: dict[str, Any],
                      today: date) -> Iterator[str]:
    """What is wrong with the list itself, whatever a run reports and whether or not a gap has expired."""
    keys = Counter((gap["sdk"], Combination.of(gap)) for gap in gaps)
    for gap in gaps:
        try:
            added, expires = date.fromisoformat(gap["added"]), date.fromisoformat(gap["expires"])
        except ValueError as error:
            yield f"{gap_label(gap)} has an invalid date: {error}"
            continue
        if added > today:
            yield f"{gap_label(gap)} was added in the future"
        if not added <= expires <= added + LONGEST_GAP:
            yield f"{gap_label(gap)} must expire at most {LONGEST_GAP.days} days after it was added"
        if keys[gap["sdk"], Combination.of(gap)] > 1:
            yield f"{gap_label(gap)} is listed more than once"
        covered = [case for case in cases_for(scenarios, sdks, gap["sdk"]) if case.is_covered_by(gap)]
        if not covered:
            yield f"{gap_label(gap)} covers no combination that applies to the SDK"
        elif gap["cause"] == "harness" and not not_provided(covered[0], sdks, gap["sdk"]):
            yield f"{gap_label(gap)} blames the harness, which provides everything the scenario requires"


def problems_in(run: dict[str, Any], sdk: str, tier: str, scenarios: dict[str, Any], sdks: dict[str, Any],
                answer_key: dict[str, Any], gaps: list[dict[str, Any]], today: date) -> list[str]:
    list_problems = list(gap_list_problems(gaps, scenarios, sdks, today))
    if list_problems:
        return list_problems
    problems = []
    if run["sdk"] != sdk:
        problems.append(f"the results are for {run['sdk']}, not {sdk}")
    if run["suiteVersion"] != scenarios["version"]:
        problems.append(f"the results are for suite version {run['suiteVersion']}, not {scenarios['version']}")

    own_gaps = [gap for gap in gaps if gap["sdk"] == sdk]
    expired = [gap for gap in own_gaps if date.fromisoformat(gap["expires"]) < today]
    problems += [f"{gap_label(gap)} expired on {gap['expires']}" for gap in expired]
    current = [gap for gap in own_gaps if gap not in expired]

    cases = {case.key: case for case in cases_for(scenarios, sdks, sdk)}
    results: dict[Combination, dict[str, Any]] = {}
    for result in run["results"]:
        key = Combination.of(result)
        name = label(result["scenario"], result["transport"], result.get("parameters", {}))
        if key not in cases:
            problems.append(f"{name} does not apply to {sdk}")
        elif key in results:
            problems.append(f"{name} is reported more than once")
        else:
            results[key] = result

    outcomes = {
        key: problem_with(case, results.get(key), answer_key)
        for key, case in cases.items()
        if is_required(case, tier) or results.get(key, {}).get("status") in ("passed", "failed")}
    for key, problem in outcomes.items():
        if problem is not None and not any(cases[key].is_covered_by(gap) for gap in current):
            missing = ", ".join(not_provided(cases[key], sdks, sdk))
            hint = f" (the harness does not provide {missing} there, which needs a harness gap)" if missing else ""
            problems.append(f"{label(key.scenario, key.transport, cases[key].parameters)} {problem}{hint}")
    for gap in own_gaps:
        covered = [problem for key, problem in outcomes.items() if cases[key].is_covered_by(gap)]
        if covered and not any(covered):
            problems.append(f"{gap_label(gap)} is stale: everything it covers passes, so remove it")
    return problems


def read(path: Path, schema_name: str | None = None) -> Any:
    try:
        document = load_json(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise InvalidInput(f"{path}: {error}") from error
    if schema_name:
        schema = load_json((SUITE_DIR / schema_name).read_text(encoding="utf-8"))
        errors = list(schema_errors(document, schema))
        if errors:
            raise InvalidInput(f"{path}: " + "; ".join(errors))
    return document


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("results", type=Path, help="the file the SDK's runner wrote")
    parser.add_argument("--sdk", required=True, choices=SDKS)
    parser.add_argument("--tier", required=True, choices=TIERS)
    parser.add_argument("--expected", required=True, type=Path, help="the answer key of the environment the run used")
    parser.add_argument("--gaps", type=Path, default=SUITE_DIR / "gaps.v1.json")
    options = parser.parse_args()
    try:
        scenarios = read(SUITE_DIR / "scenarios.v1.json", "scenarios.schema.json")
        problems = problems_in(
            read(options.results, "results.schema.json"), options.sdk, options.tier, scenarios,
            read(SUITE_DIR / "sdks.v1.json", "sdks.schema.json")["sdks"], read(options.expected), read(options.gaps, "gaps.schema.json")["gaps"], datetime.now(timezone.utc).date())
    except (InvalidInput, LookupError) as error:
        print(f"The results cannot be checked: {error}", file=sys.stderr)
        return 2
    for problem in problems:
        print(problem)
    print(f"{options.sdk} at tier {options.tier}: {len(problems)} problems")
    return 1 if problems else 0


if __name__ == "__main__":
    raise SystemExit(main())
