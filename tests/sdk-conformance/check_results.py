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
from dataclasses import dataclass
from datetime import date, datetime, timedelta, timezone
import json
from pathlib import Path
import sys
from typing import Any, Iterator, NamedTuple

from assertions import ScenarioRun, applies, failures, parameter_combinations
from json_schema import canonical, load_json, schema_errors

SUITE_DIR = Path(__file__).resolve().parent
TIERS = ("pr", "nightly", "candidate")
SDKS = ("dotnet", "python", "js", "mobile")
# The proxy and the second origin speak HTTP/1.1.
NOT_PROVIDED_OVER_HTTP2 = frozenset({"fault-proxy", "request-recorder", "second-origin", "path-prefix"})
READ_PATH_PARAMETERS = ("readPath", "path", "source")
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


Outcomes = list[tuple[Case, str | None]]


def label(scenario: str, transport: str, parameters: dict[str, Any]) -> str:
    values = ", ".join(f"{name}={value}" for name, value in parameters.items())
    return f"{scenario} on {transport}" + (f" with {values}" if values else "")


class Suite(NamedTuple):
    scenarios: dict[str, Any]
    sdks: dict[str, Any]
    gaps: list[dict[str, Any]]


def cases_for(suite: Suite, sdk: str) -> Iterator[Case]:
    """What the scenario list asks for and the SDK supports."""
    supported = suite.sdks[sdk]["readPaths"]
    for scenario in suite.scenarios["scenarios"]:
        if sdk not in scenario["appliesTo"]["sdks"]:
            continue
        for transport in filter(supported.__contains__, scenario["appliesTo"]["transports"]):
            yield from (
                Case(scenario, transport, parameters) for parameters in parameter_combinations(scenario)
                if all(parameters.get(name) in (None, *supported[transport]) for name in READ_PATH_PARAMETERS))


def not_provided(suite: Suite, sdk: str, case: Case) -> list[str]:
    """What the scenario requires and the environment cannot provide on this transport."""
    if case.transport not in suite.sdks[sdk]["http2Transports"]:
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
    broken = failures(case.scenario, ScenarioRun(case.parameters, result["observations"], answer_key))
    if broken:
        return "does not satisfy " + "; ".join(json.dumps(assertion) for assertion in broken)
    if result["status"] == "failed":
        return f"reports a failure: {result.get('message', 'no reason given')}"
    return None


def gap_label(gap: dict[str, Any]) -> str:
    return f"the {gap['sdk']} gap for {label(gap['scenario'], gap['transport'], gap.get('parameters', {}))} ({gap['ticket']})"


def date_problem(gap: dict[str, Any], today: date) -> str | None:
    try:
        added, expires = date.fromisoformat(gap["added"]), date.fromisoformat(gap["expires"])
    except ValueError as error:
        return f"has an invalid date: {error}"
    if added > today:
        return "was added in the future"
    if not added <= expires <= added + LONGEST_GAP:
        return f"must expire at most {LONGEST_GAP.days} days after it was added"
    return None


def coverage_problem(gap: dict[str, Any], suite: Suite) -> str | None:
    covered = [case for case in cases_for(suite, gap["sdk"]) if case.is_covered_by(gap)]
    if not covered:
        return "covers no combination that applies to the SDK"
    if gap["cause"] == "harness" and not not_provided(suite, gap["sdk"], covered[0]):
        return "blames the harness, which provides everything the scenario requires"
    return None


def gap_list_problems(suite: Suite, today: date) -> Iterator[str]:
    """What is wrong with the list itself, whatever a run reports and whether or not a gap has expired."""
    keys = Counter((gap["sdk"], Combination.of(gap)) for gap in suite.gaps)
    for gap in suite.gaps:
        is_repeated = keys[gap["sdk"], Combination.of(gap)] > 1
        problems = (date_problem(gap, today), coverage_problem(gap, suite), "is listed more than once" if is_repeated else None)
        yield from (f"{gap_label(gap)} {problem}" for problem in problems if problem)


@dataclass(frozen=True)
class Exam:
    """One SDK's run at one tier, judged on one day."""

    suite: Suite
    sdk: str
    tier: str
    answer_key: dict[str, Any]
    today: date

    def problems_in(self, run: dict[str, Any]) -> list[str]:
        list_problems = list(gap_list_problems(self.suite, self.today))
        if list_problems:
            return list_problems
        cases = {case.key: case for case in cases_for(self.suite, self.sdk)}
        results = {Combination.of(result): result for result in reversed(run["results"])}
        outcomes = [
            (case, problem_with(case, results.get(key), self.answer_key))
            for key, case in cases.items()
            if is_required(case, self.tier) or results.get(key, {}).get("status") in ("passed", "failed")]
        gaps = [gap for gap in self.suite.gaps if gap["sdk"] == self.sdk]
        return [
            *self._mismatches(run), *self._misplaced_results(run, cases),
            *self._outdated_gaps(outcomes, gaps), *self._uncovered_problems(outcomes, gaps)]

    def _is_expired(self, gap: dict[str, Any]) -> bool:
        return date.fromisoformat(gap["expires"]) < self.today

    def _mismatches(self, run: dict[str, Any]) -> Iterator[str]:
        version = self.suite.scenarios["version"]
        if run["sdk"] != self.sdk:
            yield f"the results are for {run['sdk']}, not {self.sdk}"
        if run["suiteVersion"] != version:
            yield f"the results are for suite version {run['suiteVersion']}, not {version}"

    def _misplaced_results(self, run: dict[str, Any], cases: dict[Combination, Case]) -> Iterator[str]:
        reported = Counter(map(Combination.of, run["results"]))
        names = {
            Combination.of(result): label(result["scenario"], result["transport"], result.get("parameters", {}))
            for result in run["results"]}
        for key, times in reported.items():
            if key not in cases:
                yield f"{names[key]} does not apply to {self.sdk}"
            elif times > 1:
                yield f"{names[key]} is reported more than once"

    def _uncovered_problems(self, outcomes: Outcomes, gaps: list[dict[str, Any]]) -> Iterator[str]:
        current = [gap for gap in gaps if not self._is_expired(gap)]
        for case, problem in outcomes:
            if problem is None or any(case.is_covered_by(gap) for gap in current):
                continue
            missing = ", ".join(not_provided(self.suite, self.sdk, case))
            hint = f" (the harness does not provide {missing} there, which needs a harness gap)" if missing else ""
            yield f"{label(case.scenario['id'], case.transport, case.parameters)} {problem}{hint}"

    def _outdated_gaps(self, outcomes: Outcomes, gaps: list[dict[str, Any]]) -> Iterator[str]:
        for gap in gaps:
            if self._is_expired(gap):
                yield f"{gap_label(gap)} expired on {gap['expires']}"
            covered = [problem for case, problem in outcomes if case.is_covered_by(gap)]
            if covered and not any(covered):
                yield f"{gap_label(gap)} is stale: everything it covers passes, so remove it"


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
        suite = Suite(
            read(SUITE_DIR / "scenarios.v1.json", "scenarios.schema.json"),
            read(SUITE_DIR / "sdks.v1.json", "sdks.schema.json")["sdks"],
            read(options.gaps, "gaps.schema.json")["gaps"])
        today = datetime.now(timezone.utc).date()
        exam = Exam(suite, options.sdk, options.tier, read(options.expected), today)
        problems = exam.problems_in(read(options.results, "results.schema.json"))
    except (InvalidInput, LookupError) as error:
        print(f"The results cannot be checked: {error}", file=sys.stderr)
        return 2
    for problem in problems:
        print(problem)
    print(f"{options.sdk} at tier {options.tier}: {len(problems)} problems")
    return 1 if problems else 0


if __name__ == "__main__":
    raise SystemExit(main())
