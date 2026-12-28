# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""OGC, STAC and cloud-native journeys driven through the RustGIS engine."""

from __future__ import annotations

import pytest

from shared import canonical_fixture
from shared.cert_envelope import GEOGRAPHIC_TOLERANCE_DEGREES

from .journeys import (
    DRAWN_CASES,
    MIN_RENDERED_PIXELS,
    add_feature_layer,
    anchor_delta,
    journey,
    layers_named,
    rendered_pixels,
)

WFS_FIXTURE_TYPE_NAME = f"{canonical_fixture.SERVICE_ID}:Test_Layer"
BROWSER_POINTS_LAYER = "browser_compat:Browser_Points"

#: The first point seeded into browser_compat layer 2000 by tests/seed/browser-compat.yaml.
BROWSER_POINT_NAME = "pt-alpha"
BROWSER_POINT_LON = -122.4194
BROWSER_POINT_LAT = 37.7749
BROWSER_POINT_SCALE = 20_000

PMTILES_PATH = (
    f"/api/v1/tiles/pmtiles/pmtiles/t-public/{canonical_fixture.SERVICE_ID}/"
    f"{canonical_fixture.COLLECTION_ID}/WebMercatorQuad.pmtiles"
)
COG_PATH = f"/api/v1/rasters/cog/cog/{canonical_fixture.COLLECTION_ID}/1.tif"
COG_SIZE_PX = 64


@pytest.fixture(scope="module")
def map_service_url(base_url: str, raster_service_id: str) -> str:
    return f"{base_url}/rest/services/{raster_service_id}/MapServer"


@pytest.fixture
def ogc_feature_endpoint(request: pytest.FixtureRequest, base_url: str) -> tuple[str, str, str]:
    """(protocol, collection listing URL, layer name) for one OGC feature service."""
    protocol, path, layer = request.param
    return protocol, f"{base_url}{path}", layer


@pytest.fixture
def ogc_map_endpoint(request: pytest.FixtureRequest, map_service_url: str) -> tuple[str, str, str]:
    """(protocol, endpoint URL, layer name) for one OGC map endpoint of the raster fixture's MapServer."""
    protocol, suffix, layer = request.param
    return protocol, f"{map_service_url}/{suffix}", layer


FEATURE_SERVICES = [
    pytest.param(
        (protocol, path, layer),
        id=protocol,
        marks=pytest.mark.journey(
            protocol, "CERT-DISC-01", "CERT-SCHM-01", "CERT-QFLT-02", "CERT-GEOM-01"
        ),
    )
    for protocol, path, layer in (
        ("wfs", "/wfs", WFS_FIXTURE_TYPE_NAME),
        ("ogc-features", "/ogc/features/collections", canonical_fixture.COLLECTION_ID),
    )
]


@pytest.mark.parametrize("ogc_feature_endpoint", FEATURE_SERVICES, indirect=True)
def test_feature_service_journey_matches_fixture(session, ogc_feature_endpoint, evidence):
    protocol, url, layer = ogc_feature_endpoint
    collector = evidence(protocol)
    with journey(collector, "CERT-DISC-01", url) as measured:
        listing = session.run("service.layers", url=url)
        assert layer in layers_named(listing)
        measured["measured_count"] = listing["count"]
    fixture_layer = add_feature_layer(session, url, layer)
    with journey(collector, "CERT-SCHM-01", url) as measured:
        missing = set(canonical_fixture.ATTRIBUTE_FIELDS) - set(fixture_layer.fields)
        assert not missing, f"fields the client did not see: {sorted(missing)}"
        measured["measured_count"] = len(fixture_layer.fields)
    with journey(collector, "CERT-GEOM-01", url) as measured:
        delta = anchor_delta(fixture_layer.to_geojson())
        assert delta <= GEOGRAPHIC_TOLERANCE_DEGREES
        measured["measured_delta"] = delta
    with journey(collector, "CERT-QFLT-02", url) as measured:
        subset = add_feature_layer(session, url, layer, bbox=list(canonical_fixture.SUBSET_BBOX))
        expected = (
            canonical_fixture.SUBSET_BBOX_FEATURE_COUNT
            + (canonical_fixture.TOTAL_FEATURES - canonical_fixture.FEATURES_WITH_GEOMETRY)
            if protocol == "ogc-features"
            else canonical_fixture.SUBSET_BBOX_FEATURE_COUNT
        )
        assert subset.count == expected
        measured["measured_count"] = subset.count


DRAWN_OGC_SERVICES = [
    pytest.param((protocol, suffix, layer), marks=pytest.mark.journey(protocol, *DRAWN_CASES), id=protocol)
    for protocol, suffix, layer in (
        ("wms", "WMS", BROWSER_POINTS_LAYER),
        ("wmts", "WMTS", BROWSER_POINTS_LAYER),
    )
]


@pytest.mark.parametrize("ogc_map_endpoint", DRAWN_OGC_SERVICES, indirect=True)
def test_map_service_ogc_endpoint_is_listed_and_drawn(session, ogc_map_endpoint, evidence):
    protocol, url, layer = ogc_map_endpoint
    with journey(evidence(protocol), "CERT-DISC-01", url) as measured:
        listing = session.run("service.layers", url=url)
        assert layer in layers_named(listing)
        measured["measured_count"] = listing["count"]
    with journey(evidence(protocol), "CERT-RNDR-01", url) as measured:
        session.run("service.add", url=url, layer=layer)
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn


@pytest.mark.journey("wms", "RG-WMS-GFI-01")
def test_wms_feature_info_identifies_seeded_point(session, map_service_url, evidence):
    url = f"{map_service_url}/WMS"
    with journey(evidence("wms"), "RG-WMS-GFI-01", url):
        added = session.run("service.add", url=url, layer=BROWSER_POINTS_LAYER)
        session.set_center(BROWSER_POINT_LON, BROWSER_POINT_LAT, scale=BROWSER_POINT_SCALE)
        answer = session.run(
            "identify.featureInfo",
            layer=added["name"],
            lon=BROWSER_POINT_LON,
            lat=BROWSER_POINT_LAT,
        )
        names = {result["attributes"].get("name") for result in answer["results"]}
        assert BROWSER_POINT_NAME in names


@pytest.mark.journey("ogc-tiles", *DRAWN_CASES)
def test_ogc_tiles_map_tileset_is_listed_and_drawn(session, base_url, evidence):
    url = f"{base_url}/ogc/tiles"
    with journey(evidence("ogc-tiles"), "CERT-DISC-01", url) as measured:
        listing = session.run("service.layers", url=url)
        assert layers_named(listing)["map"]["offer"]["type"] == "tiles"
        measured["measured_count"] = listing["count"]
    with journey(evidence("ogc-tiles"), "CERT-RNDR-01", url) as measured:
        session.run("service.add", url=url, layer="map")
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn


@pytest.mark.journey("stac", "CERT-DISC-01", "CERT-QFLT-02")
def test_stac_collections_and_area_search(session, base_url, evidence):
    url = f"{base_url}/stac"
    with journey(evidence("stac"), "CERT-DISC-01", url) as measured:
        listed = session.run("stac.collections", url=url)["collections"]
        assert canonical_fixture.COLLECTION_ID in {collection["id"] for collection in listed}
        measured["measured_count"] = len(listed)
    with journey(evidence("stac"), "CERT-QFLT-02", f"{url}/search") as measured:
        found = session.run(
            "stac.search",
            url=url,
            collections=canonical_fixture.COLLECTION_ID,
            bbox=list(canonical_fixture.SUBSET_BBOX),
            limit=50,
            footprints=False,
        )
        assert found["count"] == canonical_fixture.SUBSET_BBOX_FEATURE_COUNT
        measured["measured_count"] = found["count"]


@pytest.mark.journey("pmtiles", "CERT-RNDR-01")
def test_pmtiles_export_is_drawn_by_address(session, base_url, evidence):
    url = f"{base_url}{PMTILES_PATH}"
    with journey(evidence("pmtiles"), "CERT-RNDR-01", url) as measured:
        session.add_pmtiles(url)
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn


@pytest.mark.journey("cog", "CERT-DISC-02", "CERT-RNDR-01")
def test_cog_export_is_read_in_place_and_drawn(session, base_url, evidence):
    url = f"{base_url}{COG_PATH}"
    with journey(evidence("cog"), "CERT-DISC-02", url):
        raster = session.run("layer.addUrl", url=url)
        assert raster["kind"] == "raster" and raster["bands"] == 1
        assert (raster["width"], raster["height"]) == (COG_SIZE_PX, COG_SIZE_PX)
    with journey(evidence("cog"), "CERT-RNDR-01", url) as measured:
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn
