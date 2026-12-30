#!/usr/bin/env python3
"""Shows that the Schemathesis gate checked every operation of the OpenAPI document on a success answer.

Schemathesis imports this module as its hooks file. It adds a request that should succeed to each
operation, and notes the status of each answer. Run as a script, it fails when an operation never gave
a documented success answer and is not on the list of operations that are not checked. It also fails
when an operation on that list did succeed, so the list can only get shorter.
"""

from __future__ import annotations

import json
import os
import sys
import urllib.request
from collections import defaultdict
from pathlib import Path

METHODS = {"get", "put", "post", "delete", "patch"}
COLLECTION = "/collections/{collectionId}"
FEATURE = "/collections/{collectionId}/items/{featureId}"


def seeds(collection: str, features: list[dict], join: str) -> dict[str, dict]:
    """The parts of a valid request that an operation needs besides its path."""
    changed = {key: features[0][key] for key in ("type", "geometry", "properties")}
    return {
        "POST /query": {
            "body": {"collections": [collection], "filter": "category = 'city'", "filter-lang": "cql2-text", "limit": 5},
            "media_type": "application/json",
        },
        f"POST {COLLECTION}/aggregate": {"body": {"figures": {"features": {"kind": "count"}}}},
        f"POST {COLLECTION}/buffer-aggregate": {"body": {"distance": 100}},
        f"POST {COLLECTION}/clusters": {"body": {"algorithm": "kmeans", "k": 2}},
        f"POST {COLLECTION}/density": {"body": {"cellSize": 100000}},
        f"POST {COLLECTION}/spatial-join": {"body": {"joinLayerId": int(join), "predicate": "Intersects"}},
        f"GET {COLLECTION}/h3": {"query": {"resolution": 3}},
        f"POST {COLLECTION}/items": {"body": changed, "media_type": "application/geo+json"},
        f"POST {COLLECTION}/items/batch": {"body": {"operations": [{"type": "CREATE", "feature": changed}]}},
        f"PUT {FEATURE}": {"body": changed, "media_type": "application/geo+json"},
        f"PATCH {FEATURE}": {"body": {"properties": changed["properties"]}},
        f"DELETE {FEATURE}": {"path_parameters": {"collectionId": collection, "featureId": str(features[-1]["id"])}},
    }


def problems(document: dict, answers: list[str], not_checked: dict[str, str]) -> list[str]:
    statuses: dict[str, set[str]] = defaultdict(set)
    for answer in answers:
        status, operation = answer.split(" ", 1)
        statuses[operation].add(status)
    documented = {
        f"{method.upper()} {path}": {code for code in operation["responses"] if code.startswith("2")}
        for path, item in document["paths"].items()
        for method, operation in item.items()
        if method in METHODS
    }
    if not documented:
        return ["the OpenAPI document lists no operation"]
    succeeded = {operation for operation, codes in documented.items() if statuses[operation] & codes}
    return [
        *(
            f"{operation} never gave a documented success answer: {', '.join(sorted(statuses[operation])) or 'not called'}"
            for operation in documented
            if operation not in succeeded and operation not in not_checked
        ),
        *(f"{operation} succeeds now: remove it from the list" for operation in not_checked if operation in succeeded),
        *(f"{operation} is not in the document" for operation in not_checked if operation not in documented),
    ]


def main(schema_url: str, answers_file: str, not_checked_file: str) -> int:
    with urllib.request.urlopen(schema_url, timeout=30) as response:
        document = json.load(response)
    not_checked = json.loads(Path(not_checked_file).read_text(encoding="utf-8"))
    for operation, reason in not_checked.items():
        print(f"   NOT CHECKED: {operation}: {reason}")
    answers = Path(answers_file)
    found = problems(document, answers.read_text(encoding="utf-8").splitlines() if answers.exists() else [], not_checked)
    for problem in found:
        print(f"   FAIL: {problem}")
    print(f"   operations not checked: {len(not_checked)}, problems: {len(found)}")
    return 1 if found else 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))

if answers_path := os.environ.get("SCHEMATHESIS_ANSWERS"):
    import schemathesis

    TARGET = json.loads(Path(os.environ["SCHEMATHESIS_TARGET"]).read_text(encoding="utf-8"))
    SEEDS = seeds(**TARGET)
    EXISTING = {"collectionId": TARGET["collection"], "featureId": str(TARGET["features"][0]["id"])}

    @schemathesis.hook
    def before_add_examples(context, examples):
        operation = context.operation
        path = {name: value for name, value in EXISTING.items() if f"{{{name}}}" in operation.path}
        examples.append(operation.Case(**{"path_parameters": path, **SEEDS.get(operation.label, {})}))

    @schemathesis.hook
    def after_call(context, case, response):
        with open(answers_path, "a", encoding="utf-8") as answers_log:
            answers_log.write(f"{response.status_code} {case.operation.label}\n")
