#!/usr/bin/env python3
"""Turn a nightly CITE Evidence Report run into a status-page refresh or a tracking issue.

cite-evidence-report.yml runs this after its scheduled (or trunk-dispatched) evidence job:

  render-status  rewrites docs/cite-status.md from the run's conformance-summary.json: the
                 "Last reviewed" date, the paragraph naming the evidence run, every suite row,
                 and the N/N assertion totals elsewhere on the page. It refuses a summary that is
                 not fully green or whose suites do not match the page's rows one for one.
  failures       prints one line per blocking suite with its first failing test, read from the
                 suite's TestNG results in the evidence bundle.
  track-failure  opens the single tracking issue (or comments on and updates the open one)
                 naming each blocking suite and its first failing test.
  close-failure  closes that issue when a nightly run is fully green again.

The pull request that carries a refreshed page is opened by the workflow; see its
`Open or update the status refresh pull request` step.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import xml.etree.ElementTree as ElementTree
from pathlib import Path
from typing import Any, Callable, NamedTuple, Sequence

import gh_api

ISSUE_TITLE = "CITE nightly evidence report is failing"
ISSUE_MARKER = "<!-- cite-nightly-failure -->"
EVIDENCE_PARAGRAPH = re.compile(r"^Every row is backed by\n.*?(?=\n\n)", re.MULTILINE | re.DOTALL)
REPORTED_PASSED = re.compile(r"It reports\s+(\d+) passed")
LAST_REVIEWED = re.compile(r"^Last reviewed: \d{4}-\d{2}-\d{2}$", re.MULTILINE)
SUITE_ROW = re.compile(r"^\| (?P<name>[^|]+?) \| (?P<profile>`[^`]+`) \| \d+ / \d+ \| \d+% \| \[[^\]]+\]\([^)]+\) \|$",
                       re.MULTILINE)


class OutcomeError(RuntimeError):
    pass


class EvidenceRun(NamedTuple):
    """The run a refreshed page cites."""
    run_id: str
    run_url: str
    bundle: str
    date: str
    sha: str


def is_green(suite: dict[str, Any]) -> bool:
    return (suite.get("status") == "passed" and suite.get("totalTests", 0) > 0
            and suite.get("passed") == suite.get("totalTests")
            and not suite.get("failed") and not suite.get("skipped") and not suite.get("cantTell"))


def page_suite(row_name: str, suites: dict[str, dict[str, Any]]) -> dict[str, Any] | None:
    """The summary suite a page row reports; rows may add the standard version (`OGC API Features 1.0`)."""
    for name in (row_name, re.sub(r" \d+\.\d+$", "", row_name)):
        if name in suites:
            return suites[name]
    return None


def suite_cells(suite: dict[str, Any], run: EvidenceRun) -> str:
    rate = round(100 * suite["passed"] / suite["totalTests"])
    return f"{suite['passed']} / {suite['totalTests']} | {rate}% | [{run.date}]({run.run_url})"


def render_rows(page: str, suites: dict[str, dict[str, Any]], run: EvidenceRun) -> str:
    """Rewrites every suite row from the summary and appends a row for each suite new to the page."""
    reported: set[str] = set()

    def row(match: re.Match[str]) -> str:
        suite = page_suite(match.group("name"), suites)
        if suite is None:
            raise OutcomeError(f"page row {match.group('name')!r} has no suite in the conformance summary")
        reported.add(suite["name"])
        return f"| {match.group('name')} | {match.group('profile')} | {suite_cells(suite, run)} |"

    page = SUITE_ROW.sub(row, page)
    added = [f"| {name} | `default` | {suite_cells(suites[name], run)} |" for name in sorted(set(suites) - reported)]
    rows = list(SUITE_ROW.finditer(page))
    if added and not rows:
        raise OutcomeError("docs/cite-status.md has no suite table to add rows to")
    if added:
        page = page[:rows[-1].end()] + "".join(f"\n{line}" for line in added) + page[rows[-1].end():]
    return page


def evidence_paragraph(totals: dict[str, Any], run: EvidenceRun) -> str:
    return "\n".join([
        "Every row is backed by",
        f"[CITE Evidence Report run {run.run_id}]({run.run_url})",
        f"and its `{run.bundle}` bundle, built from `trunk` source commit",
        f"`{run.sha}` and started {run.date}. It reports",
        f"{totals['passed']} passed, {totals['failed']} failed, {totals['skipped']} skipped, and "
        f"{totals['cantTell']} CantTell across {totals['suites']} suites",
        "(`allPassed=true`). OGC API Features includes the complete Part 2 CRS class.",
        "Every suite step and the bundle build passed.",
    ])


def render_status(page: str, summary: dict[str, Any], run: EvidenceRun) -> str:
    totals = summary["totals"]
    if not totals.get("allPassed") or not all(is_green(suite) for suite in summary["suites"]):
        raise OutcomeError("the conformance summary is not fully green; the status page is not refreshed")
    paragraph = EVIDENCE_PARAGRAPH.search(page)
    previous = REPORTED_PASSED.search(paragraph.group(0)) if paragraph else None
    if not paragraph or not previous:
        raise OutcomeError("docs/cite-status.md has no 'Every row is backed by' paragraph reporting a passed total")
    page = render_rows(page, {suite["name"]: suite for suite in summary["suites"]}, run)
    page = EVIDENCE_PARAGRAPH.sub(lambda _: evidence_paragraph(totals, run), page, count=1)
    old_total, new_total = previous.group(1), str(totals["passed"])
    page = re.sub(rf"\b{old_total}/{old_total}\b", f"{new_total}/{new_total}", page)
    page = re.sub(r"\bweekly(\s+)schedule\b", r"nightly\1schedule", page)
    return LAST_REVIEWED.sub(f"Last reviewed: {run.date}", page, count=1)


def first_failing_test(results_dir: Path) -> str:
    """`Class.method` of the first FAIL (else SKIP) test method in the suite's TestNG results, or ''."""
    for wanted in ("FAIL", "SKIP"):
        for path in sorted(results_dir.rglob("testng-results*.xml")):
            try:
                root = ElementTree.parse(path).getroot()
            except ElementTree.ParseError:
                continue
            for test_class in root.iter("class"):
                for method in test_class.iter("test-method"):
                    if method.get("status") == wanted and method.get("is-config") != "true":
                        return f"{test_class.get('name')}.{method.get('name')}"
    return ""


def failures(evidence: Path) -> list[str]:
    """One line per blocking suite, naming its first failing test."""
    summary_path = evidence / "conformance-summary.json"
    if not summary_path.is_file():
        return ["all suites: the run produced no conformance summary (the suite step did not complete)"]
    summary = json.loads(summary_path.read_text(encoding="utf-8"))
    lines = []
    for suite in summary["suites"]:
        if is_green(suite):
            continue
        first = first_failing_test(evidence / "reports" / suite["id"])
        counts = (f"status={suite['status']} passed={suite['passed']}/{suite['totalTests']} "
                  f"failed={suite['failed']} skipped={suite['skipped']} cantTell={suite['cantTell']}")
        lines.append(f"{suite['name']}: first failing test `{first}` ({counts})" if first
                     else f"{suite['name']}: no failing test recorded in TestNG results ({counts})")
    return lines or ["no suite is blocking, but the run did not pass; see the run log"]


class Issues:
    """The tracking issue, through the REST API."""

    def __init__(self, repository: str, request: Callable[..., Any]) -> None:
        self.repository = repository
        self.request = request

    def open_issue(self) -> dict[str, Any] | None:
        query = f'repo:{self.repository} is:issue is:open in:title "{ISSUE_TITLE}"'
        found = self.request("GET", "search/issues", {"q": query})
        for issue in found.get("items") or []:
            if issue.get("title") == ISSUE_TITLE and ISSUE_MARKER in (issue.get("body") or ""):
                return issue
        return None

    def track(self, lines: Sequence[str], run_url: str) -> str:
        body = "\n".join([
            ISSUE_MARKER,
            f"The nightly CITE Evidence Report on trunk is failing. Latest failing run: {run_url}",
            "",
            *[f"- {line}" for line in lines],
            "",
            "This issue is updated by every failing nightly run and closed by the next fully green one.",
        ])
        issue = self.open_issue()
        if issue is None:
            created = self.request("POST", f"repos/{self.repository}/issues",
                                   {"title": ISSUE_TITLE, "body": body, "labels": ["bug"]})
            return f"opened {created.get('html_url')}"
        number = issue["number"]
        self.request("PATCH", f"repos/{self.repository}/issues/{number}", {"body": body})
        self.request("POST", f"repos/{self.repository}/issues/{number}/comments",
                     {"body": "\n".join([f"Still failing in {run_url}:", "", *[f"- {line}" for line in lines]])})
        return f"updated {issue.get('html_url')}"

    def close(self, run_url: str) -> str:
        issue = self.open_issue()
        if issue is None:
            return "no open tracking issue"
        number = issue["number"]
        self.request("POST", f"repos/{self.repository}/issues/{number}/comments",
                     {"body": f"Fully green again in {run_url}."})
        self.request("PATCH", f"repos/{self.repository}/issues/{number}", {"state": "closed"})
        return f"closed {issue.get('html_url')}"


def rest(method: str, path: str, payload: dict[str, Any]) -> Any:
    """One REST call: GET sends the payload as query parameters, the rest as a JSON body."""
    if method == "GET":
        fields = [arg for key, value in payload.items() for arg in ("-f", f"{key}={value}")]
        result = gh_api.gh_api(["--method", "GET", path, *fields])
    else:
        result = gh_api.gh_api(["--method", method, path, "--input", "-"], json.dumps(payload))
    if result.returncode != 0:
        raise OutcomeError(f"gh api {method} {path} failed: {gh_api.failure_detail(result)}")
    return json.loads(result.stdout) if result.stdout.strip() else {}


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    render = commands.add_parser("render-status")
    render.add_argument("--summary", required=True, type=Path)
    render.add_argument("--status", required=True, type=Path)
    for name in ("run-id", "run-url", "bundle", "date", "sha"):
        render.add_argument(f"--{name}", required=True)
    for name in ("failures", "track-failure"):
        command = commands.add_parser(name)
        command.add_argument("--evidence", required=True, type=Path)
    for command in (commands.choices["track-failure"], commands.add_parser("close-failure")):
        command.add_argument("--run-url", required=True)
        command.add_argument("--repository", default=os.environ.get("GITHUB_REPOSITORY", "honua-io/honua-server"))
    args = parser.parse_args(argv)

    if args.command == "render-status":
        run = EvidenceRun(args.run_id, args.run_url, args.bundle, args.date, args.sha)
        summary = json.loads(args.summary.read_text(encoding="utf-8"))
        args.status.write_text(render_status(args.status.read_text(encoding="utf-8"), summary, run), encoding="utf-8")
        return 0
    if args.command == "failures":
        print("\n".join(failures(args.evidence)))
        return 0
    issues = Issues(args.repository, rest)
    if args.command == "track-failure":
        print(issues.track(failures(args.evidence), args.run_url))
    else:
        print(issues.close(args.run_url))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except OutcomeError as error:
        print(f"::error::cite-nightly-outcome: {error}", file=sys.stderr)
        sys.exit(1)
