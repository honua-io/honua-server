#!/usr/bin/env python3
"""Writes the existing collection and features to test with, and a Schemathesis configuration that names them."""

from __future__ import annotations

import json
import os
import sys
import urllib.parse
import urllib.request
from pathlib import Path


def read(url: str) -> dict:
    with urllib.request.urlopen(url, timeout=30) as response:
        return json.load(response)


def main(api_url: str, collection: str, directory: str) -> None:
    features = read(f"{api_url}/collections/{urllib.parse.quote(collection, safe='')}/items?limit=50&f=json")["features"]
    if not features:
        raise SystemExit(f"collection {collection} has no feature to test with")
    api_key = os.environ.get("HONUA_API_KEY")
    # JSON strings and lists are also TOML. Without a generated token next to the key, the key signs in.
    lines = [
        *([f"headers = {{ X-API-Key = {json.dumps(api_key)} }}"] if api_key else []),
        "[generation]",
        'mode = "positive"',
        "with-security-parameters = false",
        "[dictionaries.features]",
        f"values = {json.dumps([str(feature['id']) for feature in features])}",
        "[parameters]",
        f'"path.collectionId" = {json.dumps(collection)}',
        '"path.featureId" = { dictionary = "features", probability = 1.0 }',
    ]
    target = Path(directory)
    (target / "schemathesis.toml").write_text("\n".join(lines) + "\n", encoding="utf-8")
    others = [other["id"] for other in read(f"{api_url}/collections?f=json")["collections"] if other["id"] != collection]
    seeds = {"collection": collection, "features": features, "join": next(iter(others), collection)}
    (target / "target.json").write_text(json.dumps(seeds), encoding="utf-8")


if __name__ == "__main__":
    main(*sys.argv[1:])
