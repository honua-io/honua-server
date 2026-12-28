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
from typing import Any, Iterator

from assertions import ScenarioRun, checks_in, failures
from cases import SDKS, TIERS, Case, Combination, Suite, cases_for, count_problems, is_required, label
from json_schema import canonical, load_json, schema_errors

SUITE_DIR = Path(__file__).resolve().parent
LONGEST_GAP = timedelta(days=30)


class InvalidInput(ValueError):
    """A file does not have the shape its schema describes."""


@dataclass(frozen=True)
class Problem:
    """Why a combination is not green. Only a run that observed something wrong names observations.

    The unanswered ones have no value, because the runner reports a failure instead and says why in its message.
    """

    text: str
    observations: frozenset[str] = frozenset()
    unanswered: frozenset[str] = frozenset()
    message: str = ""
    observed: frozenset[tuple[str, Any]] = frozenset()

    def is_excused_by(self, gaps: list[dict[str, Any]]) -> bool:
        """A gap without observations excuses everything, the others together only the observations they name."""
        if any("observations" not in gap for gap in gaps):
            return True
        excused = {name for gap in gaps for name in self._excused_names(gap)}
        return bool(self.observations) and self.observations <= excused

    def _excused_names(self, gap: dict[str, Any]) -> frozenset[str]:
        named = frozenset(gap["observations"])
        if gap.get("onlyUnanswered"):
            return named & self.unanswered if gap.get("expectedError", "") in self.message else frozenset()
        if "expectedValues" not in gap:
            return named
        expected = gap["expectedValues"]
        return frozenset(
            name for name in named
            if name not in expected or (name, canonical(expected[name])) in self.observed)


Outcomes = list[tuple[Case, Problem | None]]


def unanswered_in(case: Case, result: dict[str, Any]) -> frozenset[str]:
    """The observations without a value, if the run reports a failure and why. An unknown name could hide a wrong value."""
    expected, reported = frozenset(case.scenario["observations"]), result["observations"].keys()
    explains_failure = result["status"] == "failed" and result.get("message", "").strip()
    return expected - reported if explains_failure and reported <= expected else frozenset()


def problem_with(case: Case, result: dict[str, Any] | None, answer_key: dict[str, Any]) -> Problem | None:
    if result is None:
        return Problem("has no result")
    if result["status"] == "skipped":
        return Problem(f"was skipped: {result.get('message', 'no reason given')}")
    broken = failures(case.scenario, ScenarioRun(case.parameters, result["observations"], answer_key))
    message = result.get("message", "")
    if broken:
        failure = f"; it reports a failure: {message}" if result["status"] == "failed" and message else ""
        return Problem(
            "does not satisfy " + "; ".join(json.dumps(assertion) for assertion in broken) + failure,
            frozenset(check["actual"] for assertion in broken for check in checks_in(assertion)),
            unanswered_in(case, result),
            message,
            frozenset((name, canonical(value)) for name, value in result["observations"].items()))
    if result["status"] == "failed":
        return Problem(f"reports a failure: {result.get('message', 'no reason given')}")
    return None


def gap_label(gap: dict[str, Any]) -> str:
    place = label(gap["scenario"], gap["transport"], gap.get("parameters", {}))
    scope = f"{', '.join(gap['observations'])} of {place}" if "observations" in gap else place
    return f"the {gap['sdk']} gap for {scope} ({gap['ticket']})"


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
    if gap.get("onlyUnanswered") and "observations" not in gap:
        return "counts only for unanswered observations and names none"
    if gap.get("onlyUnanswered") and "expectedError" not in gap:
        return "counts only for unanswered observations and names no expected error"
    if "expectedError" in gap and not gap.get("onlyUnanswered"):
        return "expects an error and does not count only for unanswered observations"
    if "expectedValues" in gap:
        if gap.get("onlyUnanswered"):
            return "expects values and also counts only for unanswered observations"
        if "observations" not in gap:
            return "expects values and names no observations"
        outside = set(gap["expectedValues"]) - set(gap["observations"])
        if outside:
            return f"expects values for observations it does not name: {', '.join(sorted(outside))}"
    covered = [case for case in cases_for(suite, gap["sdk"]) if case.is_covered_by(gap)]
    if not covered:
        return "covers no combination that applies to the SDK"
    unknown = set(gap.get("observations", [])).difference(*(case.scenario["observations"] for case in covered))
    if unknown:
        return f"names observations the scenario does not have: {', '.join(sorted(unknown))}"
    return None


def overlap(gap: dict[str, Any], other: dict[str, Any]) -> bool:
    """Whether both excuse the same thing in some combination."""
    if any(gap[name] != other[name] for name in ("sdk", "scenario", "transport")):
        return False
    parameters = other.get("parameters", {})
    if any(parameters.get(name, value) != value for name, value in gap.get("parameters", {}).items()):
        return False
    if "observations" not in gap or "observations" not in other:
        return True
    return not set(gap["observations"]).isdisjoint(other["observations"])


def stale_part(gap: dict[str, Any], outcomes: Outcomes) -> str | None:
    """What the gap excuses although no combination it covers fails there. A run that did not happen may hide it."""
    covered = [problem for case, problem in outcomes if case.is_covered_by(gap)]
    if not covered:
        return None
    problems = [problem for problem in covered if problem]
    if not problems:
        return "everything it covers"
    if not all(problem.observations for problem in problems):
        return None
    failing = {name for problem in problems for name in problem.observations}
    return ", ".join(name for name in gap.get("observations", []) if name not in failing)


def _gp_matrix_scenario_problems(suite: Suite, required_processes: list[str]) -> Iterator[str]:
    scenarios_by_process: dict[str, dict[str, Any]] = {}
    for scenario in suite.scenarios["scenarios"]:
        process_id = scenario.get("processId")
        if process_id is None:
            continue
        if process_id in scenarios_by_process:
            yield f"geoprocessing matrix process {process_id} is listed more than once in scenarios.v1.json"
        scenarios_by_process[process_id] = scenario

    for process_id in required_processes:
        scenario = scenarios_by_process.get(process_id)
        if scenario is None:
            yield f"geoprocessing matrix tool {process_id} has no scenario row in scenarios.v1.json"
        elif "ogc-processes" not in scenario["appliesTo"]["transports"]:
            yield f"scenario {scenario['id']} for {process_id} does not run on ogc-processes"


def _gp_matrix_sdk_problems(suite: Suite, required_processes: list[str]) -> Iterator[str]:
    matrix_sdks = suite.gp_matrix.get("sdks", {})
    for sdk, support in suite.sdks.items():
        sdk_matrix, expected_matrix = support.get("geoprocessingMatrix"), matrix_sdks.get(sdk)
        if sdk_matrix is None:
            yield f"sdks.v1.json does not state geoprocessingMatrix for {sdk}"
            continue
        if expected_matrix is None or sdk_matrix["required"] != expected_matrix["required"]:
            yield f"sdks.v1.json disagrees with gp_matrix.v1.json on whether {sdk} runs the geoprocessing matrix"
            continue
        if not sdk_matrix["required"]:
            if not sdk_matrix.get("reason"):
                yield f"sdks.v1.json marks {sdk} optional for geoprocessingMatrix without a reason"
            if "ogc-processes" not in support.get("notApplicable", {}):
                yield f"sdks.v1.json marks {sdk} optional for geoprocessingMatrix without ogc-processes in notApplicable"
            continue
        if "ogc-processes" not in support["readPaths"]:
            yield f"sdks.v1.json requires {sdk} to run geoprocessingMatrix without ogc-processes in readPaths"
            continue
        sdk_processes = {case.scenario.get("processId") for case in cases_for(suite, sdk) if case.transport == "ogc-processes"}
        for process_id in required_processes:
            if process_id not in sdk_processes:
                yield f"{sdk} is required to run geoprocessing matrix tool {process_id} but no case applies"


def gp_matrix_problems(suite: Suite) -> Iterator[str]:
    """Verify every layer-aware geoprocessing matrix tool row exists in scenarios and sdks.v1.json."""
    if suite.gp_matrix is None:
        return
    required_processes = [tool["processId"] for tool in suite.gp_matrix["tools"]]
    yield from _gp_matrix_scenario_problems(suite, required_processes)
    yield from _gp_matrix_sdk_problems(suite, required_processes)


def gap_list_problems(suite: Suite, today: date) -> Iterator[str]:
    """What is wrong with the list itself, whatever a run reports and whether or not a gap has expired."""
    for gap in suite.gaps:
        is_repeated = any(gap is not other and overlap(gap, other) for other in suite.gaps)
        problems = (date_problem(gap, today), coverage_problem(gap, suite), "overlaps another gap" if is_repeated else None)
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
        list_problems = [
            *count_problems(self.suite), *gp_matrix_problems(self.suite), *gap_list_problems(self.suite, self.today)]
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
        if self.tier == "candidate" and "packageVersion" not in run:
            yield "the results do not name the published package version that ran"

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
            covering = [gap for gap in current if case.is_covered_by(gap)]
            if problem is None or problem.is_excused_by(covering):
                continue
            yield f"{label(case.scenario['id'], case.transport, case.parameters)} {problem.text}"

    def _outdated_gaps(self, outcomes: Outcomes, gaps: list[dict[str, Any]]) -> Iterator[str]:
        for gap in gaps:
            if self._is_expired(gap):
                yield f"{gap_label(gap)} expired on {gap['expires']}. {self._where_gaps_change()}"
            passing = stale_part(gap, outcomes)
            if passing:
                yield f"{gap_label(gap)} is stale: {passing} passes. {self._where_gaps_change()}"

    def _where_gaps_change(self) -> str:
        """An SDK repository reads the list at the commit it pins and cannot edit it."""
        return (f"This is the gap list of suite {self.suite.scenarios['version']}. Pin the newest suite first, and change "
                "gaps.v1.json in honua-server only if that suite still lists the gap")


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


def repository_suite(gaps_path: Path = SUITE_DIR / "gaps.v1.json") -> Suite:
    return Suite(
        read(SUITE_DIR / "scenarios.v1.json", "scenarios.schema.json"),
        read(SUITE_DIR / "sdks.v1.json", "sdks.schema.json")["sdks"],
        read(gaps_path, "gaps.schema.json")["gaps"],
        read(SUITE_DIR / "gp_matrix.v1.json", "gp_matrix.schema.json"))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("results", type=Path, help="the file the SDK's runner wrote")
    parser.add_argument("--sdk", required=True, choices=SDKS)
    parser.add_argument("--tier", required=True, choices=TIERS)
    parser.add_argument("--expected", required=True, type=Path, help="the answer key of the environment the run used")
    parser.add_argument("--gaps", type=Path, default=SUITE_DIR / "gaps.v1.json")
    options = parser.parse_args()
    try:
        today = datetime.now(timezone.utc).date()
        exam = Exam(repository_suite(options.gaps), options.sdk, options.tier, read(options.expected), today)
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
