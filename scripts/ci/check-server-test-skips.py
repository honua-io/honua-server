#!/usr/bin/env python3
"""Refuse a workflow that can end green although every job that tests the server was skipped.

For each scheduled or pushed workflow, the jobs that address a server are read from their text, and each job's own
condition is evaluated for the event on trunk with no inputs and no repository variables set. A job that needs a
skipped job is skipped too, unless its condition calls always(), cancelled() or failure(). A condition that depends
on anything else, for example on an output of an earlier job, counts as "may run".
"""
from __future__ import annotations

import argparse
from pathlib import Path
import re
import sys

import yaml

ROOT = Path(__file__).resolve().parents[2]
UNATTENDED_EVENTS = ("schedule", "push")
ADDRESSES_A_SERVER = re.compile(
    r"HONUA_\w*URL\b|SERVER_IMAGE|\bserver_image\b|\bbase_url\b|docker compose|http://(?:localhost|127\.0\.0\.1):\d+")
TOKENS = re.compile(r"\s*(?:('(?:[^']|'')*')|(\d+(?:\.\d+)?)|(&&|\|\||==|!=|<=|>=|[!<>(),])|([A-Za-z_][\w-]*(?:\.[\w*-]+|\[[^\]]+\])*)|((?:\.[\w*-]+|\[[^\]]+\])+))")
LOCAL_WORKFLOW = re.compile(r"\./(\.github/workflows/[\w.-]+)")
RUNS_AFTER_A_SKIPPED_JOB = re.compile(r"\b(?:always|cancelled|failure)\(\)")
UNKNOWN = object()


class Condition:
    """Evaluates a job condition; anything that is not known before the run starts is UNKNOWN."""

    def __init__(self, text: str, event: str):
        text = text.strip()
        if text.startswith("${{") and text.endswith("}}"):
            text = text[3:-2]
        self.tokens = self._tokenize(text)
        self.position = 0
        self.known = {
            "github.event_name": event, "github.ref": "refs/heads/trunk", "github.ref_name": "trunk",
            "github.repository": "honua-io/honua-server", "github.repository_owner": "honua-io",
            "true": True, "false": False, "null": "",
        }

    @staticmethod
    def _tokenize(text: str) -> list[str]:
        tokens, position = [], 0
        while text[position:].strip():
            match = TOKENS.match(text, position)
            if not match:
                raise ValueError(f"cannot read the condition {text!r}")
            tokens.append(match[0].strip())
            position = match.end()
        return tokens

    def can_be_true(self) -> bool:
        value = self._or()
        if self.position != len(self.tokens):
            raise ValueError(f"cannot read the condition {' '.join(self.tokens)!r}")
        return value is UNKNOWN or bool(value)

    def _peek(self) -> str | None:
        return self.tokens[self.position] if self.position < len(self.tokens) else None

    def _take(self, expected: str | None = None) -> str:
        token = self._peek()
        if token is None or expected not in (None, token):
            raise ValueError(f"expected {expected!r} in the condition {' '.join(self.tokens)!r}")
        self.position += 1
        return token

    def _or(self):
        value = self._and()
        while self._peek() == "||":
            self._take()
            other = self._and()
            if value is UNKNOWN:
                value = other if other is not UNKNOWN and other else UNKNOWN
            else:
                value = value or other
        return value

    def _and(self):
        value = self._comparison()
        while self._peek() == "&&":
            self._take()
            other = self._comparison()
            if value is UNKNOWN:
                value = other if other is not UNKNOWN and not other else UNKNOWN
            else:
                value = value and other
        return value

    def _comparison(self):
        left = self._unary()
        operator = self._peek()
        if operator not in ("==", "!=", "<", ">", "<=", ">="):
            return left
        self._take()
        right = self._unary()
        if UNKNOWN in (left, right) or operator not in ("==", "!="):
            return UNKNOWN
        equal = _comparable(left) == _comparable(right)
        return equal if operator == "==" else not equal

    def _unary(self):
        if self._peek() == "!":
            self._take()
            value = self._unary()
            return UNKNOWN if value is UNKNOWN else not value
        if self._peek() == "(":
            self._take()
            value = self._or()
            self._take(")")
            return value
        token = self._take()
        if token.startswith("'"):
            return token[1:-1].replace("''", "'")
        if token[0].isdigit():
            return float(token)
        if self._peek() == "(":
            return self._call(token)
        return self._lookup(token)

    def _call(self, name: str):
        self._take("(")
        while self._peek() != ")":
            self._or()
            if self._peek() == ",":
                self._take()
        self._take(")")
        if (self._peek() or "").startswith((".", "[")):
            self._take()
        return {"always": True, "success": True, "cancelled": False, "failure": False}.get(name, UNKNOWN)

    def _lookup(self, name: str):
        if name in self.known:
            return self.known[name]
        unset = ("inputs.", "vars.", "github.event.inputs.", "github.event.pull_request", "github.event.workflow_run")
        return "" if name.startswith(unset) else UNKNOWN


def _comparable(value):
    """GitHub compares strings without case, and an unset value equals '' and false."""
    if value in ("", False):
        return 0
    return value.lower() if isinstance(value, str) else float(value)


def _events(workflow: dict) -> set[str]:
    triggers = workflow.get("on", {})
    return {triggers} if isinstance(triggers, str) else set(triggers)


def _addresses_a_server(root: Path, job: dict) -> bool:
    text = yaml.safe_dump(job, width=sys.maxsize)
    called = LOCAL_WORKFLOW.fullmatch(job.get("uses", ""))
    if called:
        text += (root / called[1]).read_text(encoding="utf-8").partition("\njobs:")[2]
    return bool(ADDRESSES_A_SERVER.search(text))


def _jobs_that_may_run(jobs: dict, event: str) -> set[str]:
    may_run = {name for name, job in jobs.items() if Condition(job.get("if") or "true", event).can_be_true()}
    while True:
        skipped = {name for name in may_run
                   if not set(_needs(jobs[name])) <= may_run
                   and not RUNS_AFTER_A_SKIPPED_JOB.search(jobs[name].get("if") or "")}
        if not skipped:
            return may_run
        may_run -= skipped


def _needs(job: dict) -> list[str]:
    needs = job.get("needs", [])
    return [needs] if isinstance(needs, str) else needs


def violations(root: Path) -> list[str]:
    found = []
    for path in sorted((root / ".github/workflows").glob("*.y*ml")):
        workflow = yaml.load(path.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        server_jobs = {name for name, job in workflow["jobs"].items() if _addresses_a_server(root, job)}
        for event in UNATTENDED_EVENTS:
            if event not in _events(workflow) or not server_jobs:
                continue
            may_run = _jobs_that_may_run(workflow["jobs"], event)
            if may_run and not may_run & server_jobs:
                found.append(f"{path.name}: a {event} run can end green without its server test "
                             f"({', '.join(sorted(server_jobs))}); only {', '.join(sorted(may_run))} can run")
    return found


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT)
    found = violations(parser.parse_args().root)
    for line in found:
        print(f"::error::{line}")
    if found:
        print("Give the test tool's own checks a workflow of their own, and let a run without a target fail.")
        return 1
    print("Every scheduled or pushed workflow that can test a server does so, or fails.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
