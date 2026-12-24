"""Responses recorded from the seeded server image, shared by the gate script tests."""

from __future__ import annotations

import json
from pathlib import Path

SAMPLES = Path(__file__).with_name("fixtures") / "feature-responses"

QUERY_JSON = ("application/json", (SAMPLES / "query.json").read_bytes())
QUERY_GEOJSON = ("application/geo+json", (SAMPLES / "query.geojson").read_bytes())
QUERY_PBF = ("application/x-protobuf", (SAMPLES / "query.pbf").read_bytes())
QUERY_PARQUET = ("application/vnd.apache.parquet", (SAMPLES / "query.parquet").read_bytes())
VECTOR_TILE = ("application/vnd.mapbox-vector-tile", (SAMPLES / "tile.mvt").read_bytes())
MAP_IMAGE = ("image/png", (SAMPLES / "map.png").read_bytes())
GEOSERVICES_ERROR = ("application/json; charset=utf-8", (SAMPLES / "error.json").read_bytes())


def single_feature_collection() -> tuple[str, bytes]:
    """Return the recorded FeatureCollection cut to its first feature."""
    document = json.loads(QUERY_GEOJSON[1])
    return QUERY_GEOJSON[0], json.dumps({**document, "features": document["features"][:1]}).encode()


def feature_query_sample(path: str) -> tuple[str, bytes]:
    """Return the recorded answer for the f= format of a FeatureServer query path."""
    if "f=pbf" in path:
        return QUERY_PBF
    if "f=parquet" in path:
        return QUERY_PARQUET
    return QUERY_GEOJSON if "f=geojson" in path else QUERY_JSON
