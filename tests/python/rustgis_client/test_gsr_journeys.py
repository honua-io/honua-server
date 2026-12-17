# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""GeoServices REST journeys driven through the RustGIS engine."""

from __future__ import annotations

from typing import NamedTuple

import httpx
import pytest
import rustgis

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

FIXTURE_LAYER = canonical_fixture.COLLECTION_ID


class TokenedService(NamedTuple):
    url: str
    token: str


@pytest.fixture(scope="module")
def services_url(base_url: str) -> str:
    return f"{base_url}/rest/services"


@pytest.fixture(scope="module")
def feature_service_url(services_url: str) -> str:
    return f"{services_url}/{canonical_fixture.SERVICE_ID}/FeatureServer"


@pytest.fixture(scope="module")
def gsr_token(base_url: str) -> str:
    response = httpx.post(
        f"{base_url}/sharing/rest/generateToken",
        data={
            "username": canonical_fixture.ADMIN_USERNAME,
            "password": canonical_fixture.ADMIN_PASSWORD,
            "client": "requestip",
            "f": "json",
        },
        timeout=30.0,
    )
    response.raise_for_status()
    return response.json()["token"]


@pytest.fixture(scope="module")
def secured_service_url(services_url: str, secured_service_id: str) -> str:
    return f"{services_url}/{secured_service_id}/FeatureServer"


@pytest.fixture(scope="module")
def tokened_secured_service(secured_service_url: str, gsr_token: str) -> TokenedService:
    return TokenedService(secured_service_url, gsr_token)


@pytest.fixture(scope="module")
def raster_service_root(services_url: str, raster_service_id: str) -> str:
    return f"{services_url}/{raster_service_id}"


@pytest.fixture
def raster_endpoint(request: pytest.FixtureRequest, raster_service_root: str) -> tuple[str, str, str]:
    """(protocol, service URL, layer name) for one GSR raster or tile service of the raster fixture."""
    protocol, resource, layer = request.param
    return protocol, f"{raster_service_root}/{resource}", layer


@pytest.fixture
def fixture_layer(session: rustgis.Session, feature_service_url: str) -> rustgis.Layer:
    return add_feature_layer(session, feature_service_url, FIXTURE_LAYER)


# --- Services directory ------------------------------------------------------------------


@pytest.mark.journey("geoservices-root", "CERT-CONN-01", "CERT-DISC-01")
def test_services_directory_catalog_lists_seeded_gsr_services(session, services_url, evidence):
    with journey(evidence("geoservices-root"), "CERT-CONN-01", services_url) as measured:
        listing = session.run("service.layers", url=services_url)
        names = layers_named(listing)
        assert f"{canonical_fixture.SERVICE_ID}/FeatureServer" in names
        measured["measured_count"] = listing["count"]
    with journey(evidence("geoservices-root"), "CERT-DISC-01", services_url) as measured:
        assert f"{canonical_fixture.SERVICE_ID}/MapServer" in names
        assert f"{canonical_fixture.SERVICE_ID}/VectorTileServer" in names
        measured["measured_count"] = listing["count"]


# --- FeatureServer -----------------------------------------------------------------------


@pytest.mark.journey("featureserver", "CERT-CONN-01")
def test_services_directory_browse_lists_fixture_feature_service(session, services_url, evidence):
    with journey(evidence("featureserver"), "CERT-CONN-01", services_url) as measured:
        listing = session.run("service.layers", url=services_url)
        assert f"{canonical_fixture.SERVICE_ID}/FeatureServer" in layers_named(listing)
        measured["measured_count"] = listing["count"]


@pytest.mark.journey("featureserver", "CERT-DISC-01")
def test_feature_service_listing_offers_fixture_layer_with_its_extent(
    session, feature_service_url, evidence
):
    with journey(evidence("featureserver"), "CERT-DISC-01", feature_service_url) as measured:
        listing = session.run("service.layers", url=feature_service_url)
        entry = layers_named(listing)[FIXTURE_LAYER]
        west, south, east, north = entry["bbox"]
        fixture_west, fixture_south, fixture_east, fixture_north = canonical_fixture.FIXTURE_BBOX
        assert west <= fixture_west and south <= fixture_south
        assert east >= fixture_east and north >= fixture_north
        assert entry["offer"]["type"] == "features"
        measured["measured_count"] = listing["count"]


@pytest.mark.journey("featureserver", "CERT-DISC-02")
def test_feature_layer_loads_every_fixture_feature(fixture_layer, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-DISC-02", feature_service_url) as measured:
        assert fixture_layer.count == canonical_fixture.TOTAL_FEATURES
        measured["measured_count"] = fixture_layer.count


@pytest.mark.journey("featureserver", "CERT-SCHM-01")
def test_feature_layer_fields_cover_fixture_schema(fixture_layer, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-SCHM-01", feature_service_url) as measured:
        missing = set(canonical_fixture.ATTRIBUTE_FIELDS) - set(fixture_layer.fields)
        assert not missing, f"fields the client did not see: {sorted(missing)}"
        measured["measured_count"] = len(fixture_layer.fields)


@pytest.mark.journey("featureserver", "CERT-SCHM-02")
def test_feature_layer_reports_point_geometry(fixture_layer, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-SCHM-02", feature_service_url):
        assert fixture_layer.type == "Point"


@pytest.mark.journey("featureserver", "CERT-QFLT-01", "RG-FS-SELECT-01")
def test_where_clause_and_client_selection_return_active_subset(
    session, feature_service_url, evidence
):
    where = f"{canonical_fixture.FILTER_FIELD} = '{canonical_fixture.FILTER_VALUE}'"
    with journey(evidence("featureserver"), "CERT-QFLT-01", feature_service_url) as measured:
        filtered = add_feature_layer(session, feature_service_url, FIXTURE_LAYER, where=where)
        assert filtered.count == canonical_fixture.ACTIVE_FEATURES
        measured["measured_count"] = filtered.count
    with journey(evidence("featureserver"), "RG-FS-SELECT-01", feature_service_url) as measured:
        everything = add_feature_layer(session, feature_service_url, FIXTURE_LAYER)
        assert everything.select(where) == canonical_fixture.ACTIVE_FEATURES
        measured["measured_count"] = everything.selected


@pytest.mark.journey("featureserver", "CERT-QFLT-02")
def test_area_filter_returns_subset_bbox_features(session, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-QFLT-02", feature_service_url) as measured:
        subset = add_feature_layer(
            session, feature_service_url, FIXTURE_LAYER, bbox=list(canonical_fixture.SUBSET_BBOX)
        )
        assert subset.count == canonical_fixture.SUBSET_BBOX_FEATURE_COUNT
        measured["measured_count"] = subset.count


@pytest.mark.journey("featureserver", "CERT-GEOM-01")
def test_anchor_feature_coordinates_match_fixture(fixture_layer, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-GEOM-01", feature_service_url) as measured:
        delta = anchor_delta(fixture_layer.to_geojson())
        assert delta <= GEOGRAPHIC_TOLERANCE_DEGREES
        measured["measured_delta"] = delta


@pytest.mark.journey("featureserver", "CERT-GEOM-02")
def test_feature_layer_is_read_in_requested_geographic_reference(
    fixture_layer, feature_service_url, evidence
):
    with journey(evidence("featureserver"), "CERT-GEOM-02", feature_service_url):
        assert "outSR=4326" in fixture_layer.info["source"]
        west, south, east, north = fixture_layer.bounds
        assert -180 <= west <= east <= 180 and -90 <= south <= north <= 90


@pytest.mark.journey("featureserver", "CERT-ERRH-01")
def test_unknown_service_surfaces_service_error(session, services_url, evidence):
    unknown = f"{services_url}/{canonical_fixture.UNKNOWN_COLLECTION_ID}/FeatureServer"
    with journey(evidence("featureserver"), "CERT-ERRH-01", unknown):
        with pytest.raises(rustgis.RustGISError, match="Not Found"):
            session.run("service.layers", url=unknown)


@pytest.mark.journey("featureserver", "CERT-ERRH-02")
def test_malformed_where_clause_is_rejected(session, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-ERRH-02", feature_service_url):
        with pytest.raises(rustgis.RustGISError, match="rejected the query"):
            session.run(
                "service.add",
                url=feature_service_url,
                layer=FIXTURE_LAYER,
                where=canonical_fixture.MALFORMED_CQL2_FILTER,
            )


@pytest.mark.journey("featureserver", "CERT-AUTH-01")
def test_secured_service_refuses_anonymous_client(session, secured_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-AUTH-01", secured_service_url):
        with pytest.raises(rustgis.RustGISError, match="Unauthorized"):
            session.run("service.layers", url=secured_service_url)


@pytest.mark.journey("featureserver", "CERT-AUTH-02")
def test_token_in_service_address_opens_secured_service(session, tokened_secured_service, evidence):
    secured = tokened_secured_service.url
    with journey(evidence("featureserver"), "CERT-AUTH-02", secured) as measured:
        listing = session.run("service.layers", url=f"{secured}?token={tokened_secured_service.token}")
        assert listing["count"] >= 1
        measured["measured_count"] = listing["count"]
        measured["notes"] = "Token minted by generateToken and given to the client in the service address."


@pytest.mark.journey("featureserver", "CERT-RNDR-01", "RG-FS-IDENT-01")
@pytest.mark.usefixtures("fixture_layer")
def test_feature_layer_draws_and_identifies_anchor(session, feature_service_url, evidence):
    with journey(evidence("featureserver"), "CERT-RNDR-01", feature_service_url) as measured:
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn
    with journey(evidence("featureserver"), "RG-FS-IDENT-01", feature_service_url):
        found = session.run(
            "identify",
            lon=canonical_fixture.ANCHOR_LON,
            lat=canonical_fixture.ANCHOR_LAT,
            tolerancePx=5,
            mode="visible",
        )
        assert found["attributes"]["name"] == canonical_fixture.ANCHOR_NAME


# --- MapServer, ImageServer, VectorTileServer ---------------------------------------------


@pytest.mark.parametrize(
    "raster_endpoint",
    [
        pytest.param(endpoint, marks=pytest.mark.journey(endpoint[0], *DRAWN_CASES), id=endpoint[0])
        for endpoint in (
            ("mapserver", "MapServer", "map"),
            ("imageserver", "ImageServer", "image"),
            ("vectortileserver", "VectorTileServer", "style"),
        )
    ],
    indirect=True,
)
def test_raster_and_tile_services_are_listed_and_drawn(session, raster_endpoint, evidence):
    protocol, url, layer = raster_endpoint
    with journey(evidence(protocol), "CERT-DISC-01", url) as measured:
        listing = session.run("service.layers", url=url)
        assert layer in layers_named(listing)
        measured["measured_count"] = listing["count"]
    with journey(evidence(protocol), "CERT-RNDR-01", url) as measured:
        session.run("service.add", url=url, layer=layer)
        drawn = rendered_pixels(session, canonical_fixture.FIXTURE_BBOX)
        assert drawn >= MIN_RENDERED_PIXELS
        measured["measured_count"] = drawn


def test_map_service_feature_layer_loads(session, raster_service_root):
    url = f"{raster_service_root}/MapServer"
    layer = add_feature_layer(session, url, "2000")
    assert layer.count > 0
