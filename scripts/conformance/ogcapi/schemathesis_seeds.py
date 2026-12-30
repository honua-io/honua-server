#!/usr/bin/env python3
"""Sends each operation of the OpenAPI document one request that should succeed, and checks the answer.

Generated requests rarely name what exists or carry a body that the server accepts, so without these
the gate could pass on refusals alone.
"""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path

import schemathesis
from schemathesis.checks import not_a_server_error
from schemathesis.core.failures import FailureGroup
from schemathesis.specs.openapi.checks import response_schema_conformance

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


def main(schema_url: str, api_url: str) -> int:
    target = json.loads(Path(os.environ["SCHEMATHESIS_TARGET"]).read_text(encoding="utf-8"))
    requests = seeds(**target)
    existing = {"collectionId": target["collection"], "featureId": str(target["features"][0]["id"])}
    api_key = os.environ.get("HONUA_API_KEY")
    failed = 0
    with open(os.environ["SCHEMATHESIS_ANSWERS"], "a", encoding="utf-8") as answers:
        for result in schemathesis.openapi.from_url(schema_url).get_all_operations():
            operation = result.ok()
            path = {name: value for name, value in existing.items() if f"{{{name}}}" in operation.path}
            case = operation.Case(**{"path_parameters": path, **requests.get(operation.label, {})})
            response = case.call(base_url=api_url, headers={"X-API-Key": api_key} if api_key else {})
            print(f"   {response.status_code} {operation.label}")
            answers.write(f"{response.status_code} {operation.label}\n")
            try:
                case.validate_response(response, checks=[not_a_server_error, response_schema_conformance])
            except (AssertionError, FailureGroup) as failure:
                failed += 1
                print(f"   FAIL: {operation.label}: {failure}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
