# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
GDAL/OGR interoperability: OGC API Features — attribute and spatial queries.
"""

from __future__ import annotations

import json

import httpx
import pytest

from .conftest import EvidenceCollector, OgrResult
from .query_oracles import exact_rows, identity, source_subset


def _null_geometry_rows(document: dict, collection_id: str) -> dict[int, dict[str, str]]:
    return {
        identity(feature, collection_id): {"name": feature["properties"]["name"]}
        for feature in document["features"]
        if feature.get("geometry") is None
    }


def _partition_by_geometry(document: dict) -> tuple[dict, dict]:
    assert document.get("type") == "FeatureCollection", "expected a GeoJSON feature collection"
    features = document.get("features")
    assert isinstance(features, list), "expected a GeoJSON feature list"
    spatial = [feature for feature in features if feature.get("geometry") is not None]
    null_geometry = [feature for feature in features if feature.get("geometry") is None]
    return (
        {"type": "FeatureCollection", "features": spatial},
        {"type": "FeatureCollection", "features": null_geometry},
    )


@pytest.mark.integration
@pytest.mark.gdal
class TestOapifQuery:
    """Verify OGR attribute and spatial queries against the OAPIF driver."""

    def test_attribute_query(
        self,
        http_client: httpx.Client,
        oapif_dsn: str,
        ogr_run,
        test_collection_id: str,
        evidence_collector: EvidenceCollector,
    ):
        """ogr2ogr -where filters features by attribute."""
        server_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={
                "filter": "name = 'alpha'",
                "filter-lang": "cql2-text",
            },
        )
        assert server_response.status_code == 200, server_response.text

        server_data = server_response.json()
        server_features = server_data["features"]
        assert len(server_features) >= 1, "Server-side OAPIF filter returned no features"
        server_names = {f["properties"]["name"] for f in server_features}
        assert server_names == {"alpha"}, (
            f"Expected server-side OAPIF filter to return only 'alpha', got {server_names}"
        )

        result: OgrResult = ogr_run(
            [
                "ogr2ogr", "-f", "GeoJSON",
                "/vsistdout/", oapif_dsn, test_collection_id,
                "-where", "name = 'alpha'",
            ],
        )
        result.assert_success("attribute query failed")

        data = json.loads(result.stdout)
        features = data["features"]
        assert len(features) >= 1, "Attribute query returned no features"
        names = {f["properties"]["name"] for f in features}
        assert "alpha" in names, f"Expected 'alpha' in results, got {names}"
        evidence_collector.record(
            "test_attribute_query", "oapif", "attribute_query", "pass",
        )

    def test_spatial_query_bbox(self, request: pytest.FixtureRequest, ogr_run):
        """ogr2ogr -spat filters features by bounding box."""
        http_client: httpx.Client = request.getfixturevalue("http_client")
        oapif_dsn: str = request.getfixturevalue("oapif_dsn")
        test_collection_id: str = request.getfixturevalue("test_collection_id")
        evidence_collector: EvidenceCollector = request.getfixturevalue("evidence_collector")

        baseline = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"limit": 100},
        )
        assert baseline.status_code == 200, baseline.text
        baseline_doc = baseline.json()
        expected, bounds = source_subset(baseline_doc, test_collection_id)
        expected_nulls = _null_geometry_rows(baseline_doc, test_collection_id)

        server_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"bbox": ",".join(map(str, bounds)), "limit": 100},
        )
        assert server_response.status_code == 200, server_response.text
        # OGC API - Features Part 1 Req 24 C: bbox matches null-geometry features too.
        server_spatial, server_nulls = _partition_by_geometry(server_response.json())
        exact_rows(server_spatial, expected, test_collection_id, bounds=bounds)
        exact_rows(server_nulls, expected_nulls, test_collection_id)

        # OAPIF maps integer feature ids to OGR FID; GeoJSON has no FID LCO, so preserve_fid retains them.
        result: OgrResult = ogr_run(
            [
                "ogr2ogr", "-preserve_fid", "-f", "GeoJSON", "/vsistdout/",
                oapif_dsn, test_collection_id, "-spat", *map(str, bounds),
            ],
        )
        result.assert_success("spatial bbox query failed")
        exact_rows(json.loads(result.stdout), expected, test_collection_id, bounds=bounds)
        evidence_collector.record("test_spatial_query_bbox", "oapif", "spatial_query", "pass")

    def test_spatial_query_empty_bbox(
        self,
        oapif_dsn: str,
        ogr_run,
        test_collection_id: str,
    ):
        """ogr2ogr -spat with bbox outside data area returns zero features."""
        # Bbox in the Gulf of Guinea — no test data here
        result: OgrResult = ogr_run(
            [
                "ogr2ogr", "-f", "GeoJSON",
                "/vsistdout/", oapif_dsn, test_collection_id,
                "-spat", "0.0", "0.0", "1.0", "1.0",
            ],
        )
        result.assert_success("spatial query with empty bbox failed")

        data = json.loads(result.stdout)
        assert len(data["features"]) == 0, (
            f"Expected 0 features for distant bbox, got {len(data['features'])}"
        )
