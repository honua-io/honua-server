# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""The faults a test can arm, and which request each of them takes."""

from __future__ import annotations

from dataclasses import dataclass, field
from itertools import count
from pathlib import Path
import re
import sys
import threading
import time
from typing import Any, Iterator
from urllib.parse import parse_qsl, unquote_plus

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from json_schema import schema_errors  # noqa: E402
from request_log import ReceivedRequest  # noqa: E402

MATCH = {
    "type": "object",
    "properties": {name: {"type": "string"} for name in ("method", "path", "query", "body")},
    "additionalProperties": False,
}
PARAMETERS: dict[str, dict[str, Any]] = {
    "drop-response": {},
    "refuse": {},
    "respond": {"status": {"type": "integer", "minimum": 200}, "body": {}, "headers": {"type": "object"}},
    "hold": {"releaseAfter": MATCH, "timeoutSeconds": {"type": "number", "exclusiveMinimum": 0}},
    "next-link": {},
    "redirect": {"status": {"enum": [301, 302, 303, 307, 308]}},
    "cut": {
        "afterBytes": {"type": "integer", "minimum": 0},
        "afterEvents": {"type": "integer", "minimum": 1},
        "eventText": {"type": "string"},
    },
    "delay": {"milliseconds": {"type": "integer", "minimum": 0}},
    "cap": {"rows": {"type": "integer", "minimum": 1}},
}
REQUIRED_PARAMETERS = {"respond": ["status"], "hold": ["releaseAfter"], "delay": ["milliseconds"], "cap": ["rows"]}
ROW_COUNT_PARAMETER = "resultRecordCount"
FORM_CONTENT = "application/x-www-form-urlencoded"
ANSWERS_WITHOUT_ROWS = ("returncountonly", "returnidsonly", "returnextentonly")
UNTIL_CLEARED = "until-cleared"
DELIVERY_GRACE_SECONDS = 0.1


def fault_schema(kind: str) -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "id": {"type": "string", "minLength": 1},
            "kind": {"const": kind},
            "times": {"oneOf": [{"type": "integer", "minimum": 1}, {"const": UNTIL_CLEARED}]},
            "match": MATCH,
            **PARAMETERS[kind],
        },
        "required": ["kind", *REQUIRED_PARAMETERS.get(kind, [])],
        "additionalProperties": False,
    }


def pattern_problems(document: dict[str, Any]) -> Iterator[str]:
    for rule in (document.get("match", {}), document.get("releaseAfter", {})):
        for pattern in rule.values():
            try:
                re.compile(pattern)
            except re.error as error:
                yield f"{pattern} is not a regular expression: {error}"


def problems_with(document: Any) -> list[str]:
    """Why a fault cannot be armed."""
    kind = document["kind"]
    if kind not in PARAMETERS:
        return [f"the kind is one of {', '.join(PARAMETERS)}"]
    problems = list(schema_errors(document, fault_schema(kind)))
    if kind == "cut" and ("afterBytes" in document) == ("afterEvents" in document):
        problems.append("a cut has either afterBytes or afterEvents")
    return problems or list(pattern_problems(document))


@dataclass(frozen=True)
class Request:
    """A request with its path as the server sees it, and its entry in the log."""

    received: ReceivedRequest
    path: str
    entry: dict[str, Any]

    @property
    def method(self) -> str:
        return self.received.method

    @property
    def query(self) -> str:
        return self.received.query

    @property
    def target(self) -> str:
        """What the server is asked for: the path and the query."""
        return self.path + (f"?{self.query}" if self.query else "")

    def matches(self, rule: dict[str, str]) -> bool:
        """Whether every pattern of the rule is found. The method is compared as a whole.

        A browser sends OPTIONS requests on its own, so those only match a rule that names the method.
        """
        if self.method == "OPTIONS" and "method" not in rule:
            return False
        texts = {
            "path": lambda: self.path,
            "query": lambda: unquote_plus(self.query),
            "body": lambda: unquote_plus(self.received.text),
        }
        return all(
            self.method == pattern.upper() if name == "method" else re.search(pattern, texts[name]()) is not None
            for name, pattern in rule.items())

    @property
    def asks_for_every_row(self) -> bool:
        """Whether it is a FeatureServer query for rows that names no page size and no ids, in the address or in a form."""
        content_type = next((value for name, value in self.received.headers if name.lower() == "content-type"), "")
        if self.received.body and not content_type.lower().startswith(FORM_CONTENT):
            return False
        values = {name.lower(): value.lower() for text in (self.query, self.received.text)
                  for name, value in parse_qsl(text, keep_blank_values=True)}
        return (self.path.endswith("/query") and ROW_COUNT_PARAMETER.lower() not in values
                and not any(map(values.get, ("objectids", "outstatistics")))
                and all(values.get(name) != "true" for name in ANSWERS_WITHOUT_ROWS))


@dataclass
class Fault:
    document: dict[str, Any]
    remaining: float
    fired: int = 0

    @property
    def kind(self) -> str:
        return self.document["kind"]

    @property
    def label(self) -> dict[str, str]:
        return {"id": self.document["id"], "kind": self.kind}

    def parameter(self, name: str, default: Any = None) -> Any:
        return self.document.get(name, default)

    def acts_on(self, request: Request) -> bool:
        return (self.remaining > 0 and request.matches(self.parameter("match", {}))
                and (self.kind != "cap" or request.asks_for_every_row))

    def describe(self) -> dict[str, Any]:
        remaining = UNTIL_CLEARED if self.remaining == float("inf") else self.remaining
        return {**self.document, "fired": self.fired, "remaining": remaining}


@dataclass
class HeldRequest:
    """A request whose response waits, from the moment it took its fault. The reason is what ended the wait."""

    request: Request
    fault: Fault
    released: threading.Event = field(default_factory=threading.Event)
    reason: str = "timeout"

    def release(self, reason: str) -> None:
        if not self.released.is_set():
            self.reason = reason
            self.released.set()


class Faults:
    """The armed faults. A request takes the first one that matches, and one that could not act goes back."""

    def __init__(self) -> None:
        self._faults: list[Fault] = []
        self._held: dict[int, HeldRequest] = {}
        self._lock = threading.Lock()
        self._numbers = count(1)

    def arm(self, document: Any) -> dict[str, Any]:
        problems = problems_with(document)
        if problems:
            raise ValueError("; ".join(problems))
        times = document.get("times", 1)
        with self._lock:
            taken = {fault.document["id"] for fault in self._faults}
            if document.get("id") in taken:
                raise ValueError(f"the fault {document['id']} is already armed")
            name = document.get("id") or next(
                free for free in map("fault-{}".format, self._numbers) if free not in taken)
            fault = Fault({"id": name, **document}, float("inf") if times == UNTIL_CLEARED else times)
            self._faults.append(fault)
            return fault.describe()

    def describe(self) -> list[dict[str, Any]]:
        with self._lock:
            return [fault.describe() for fault in self._faults]

    def clear(self) -> None:
        with self._lock:
            self._faults.clear()
            for held in self._held.values():
                held.release("cleared")

    def take(self, request: Request) -> Fault | None:
        with self._lock:
            fault = next((fault for fault in self._faults if fault.acts_on(request)), None)
            if fault:
                fault.remaining -= 1
                fault.fired += 1
                if fault.kind == "hold":
                    self._held[request.entry["sequence"]] = HeldRequest(request, fault)
            return fault

    def give_back(self, fault: Fault) -> None:
        with self._lock:
            fault.remaining += 1
            fault.fired -= 1

    def hold(self, request: Request) -> str:
        """Wait until a later request that matches releaseAfter has its response, and say what ended the wait."""
        with self._lock:
            held = self._held[request.entry["sequence"]]
        held.released.wait(held.fault.parameter("timeoutSeconds", 30))
        with self._lock:
            reason = held.reason
        time.sleep(DELIVERY_GRACE_SECONDS)
        return reason

    def finished(self, request: Request) -> None:
        with self._lock:
            self._held.pop(request.entry["sequence"], None)

    def delivered(self, request: Request) -> None:
        with self._lock:
            for sequence, held in self._held.items():
                if request.entry["sequence"] > sequence and request.matches(held.fault.parameter("releaseAfter")):
                    held.release("later-response")
