# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for MVT (vector tile) endpoint.

Endpoint: GET /tiles/{layerId}/{z}/{x}/{y}.mvt
"""

from collections.abc import Mapping

import pytest
import httpx

from shared.geoservices import assert_geoservices_error


def _has_non_negative_max_age(directives: set[str]) -> bool:
    for directive in directives:
        if directive.startswith("max-age="):
            return directive.removeprefix("max-age=").isdigit()
    return False


def _assert_valid_tile_cache_headers(headers: Mapping[str, str]) -> None:
    cache_control = headers.get("cache-control", "")
    assert cache_control.strip(), "Expected Cache-Control header on MVT tile response"
    directives = {
        part.strip().lower() for part in cache_control.split(",") if part.strip()
    }
    has_contradiction = "public" in directives and (
        "private" in directives or "no-store" in directives
    )
    assert not has_contradiction, f"Contradictory Cache-Control: {cache_control!r}"
    is_public_cacheable = "public" in directives and _has_non_negative_max_age(directives)
    is_private_guarded = "private" in directives and (
        "no-store" in directives or _has_non_negative_max_age(directives)
    )
    assert is_public_cacheable or is_private_guarded, (
        f"Unexpected Cache-Control directives: {cache_control!r}"
    )
    etag = headers.get("etag", "")
    assert etag.strip(), "Expected non-blank ETag header on MVT tile response"


class TestMvtTiles:
    """Tests for MVT tile endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_returns_200(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """Populated world overview tile must return 200 with non-empty bytes."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0.mvt")
        assert response.status_code == 200, response.text
        assert len(response.content) > 0

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_content_type(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """Populated MVT tile must return 200 with an MVT content type."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0.mvt")
        assert response.status_code == 200, response.text

        content_type = response.headers.get("content-type", "")
        assert any(
            ct in content_type
            for ct in (
                "application/vnd.mapbox-vector-tile",
                "application/x-protobuf",
                "application/octet-stream",
            )
        ), content_type

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_is_binary(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """MVT tile content should be binary (protobuf)."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0.mvt")
        assert response.status_code == 200, response.text
        content_type = response.headers.get("content-type", "")
        assert "json" not in content_type.lower() and "html" not in content_type.lower(), content_type
        content = response.content
        assert len(content) > 0, "Expected non-empty MVT tile payload"
        assert not content.lstrip().startswith((b"{", b"<")), "Expected binary MVT payload, not JSON/HTML"

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_invalid_layer_returns_404(self, http_client: httpx.Client):
        """MVT tile for invalid layer should return 404."""
        response = http_client.get("/tiles/99999/0/0/0.mvt")
        # PA-070/PA-117 (#2418): /tiles is a GeoServices-classified path, so an
        # unknown layer now yields HTTP 200 + {"error": {"code": 404}}.
        assert_geoservices_error(response, body_codes={400, 404})

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.parametrize("zoom_and_status", [(0, 200), (5, 204), (10, 204), (15, 204)])
    def test_mvt_tile_various_zoom_levels(
        self, http_client: httpx.Client, test_layer_id: int, zoom_and_status: tuple[int, int]
    ):
        """The world tile holds the fixture; centre tiles at higher zooms are empty."""
        zoom, expected_status = zoom_and_status
        # Use center tile for each zoom level
        max_tile = (1 << zoom) - 1  # 2^zoom - 1
        x = max_tile // 2
        y = max_tile // 2

        response = http_client.get(f"/tiles/{test_layer_id}/{zoom}/{x}/{y}.mvt")
        assert response.status_code == expected_status, response.text

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_out_of_bounds_returns_error(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """MVT tile with out-of-bounds coordinates should return error."""
        # At zoom 0, only tile 0/0/0 exists
        response = http_client.get(f"/tiles/{test_layer_id}/0/5/5.mvt")
        # PA-070/PA-117 (#2418): out-of-range coordinates yield either an empty tile
        # (204) or a GeoServices error (HTTP 200 + {"error": {...}}, or legacy 4xx).
        assert_geoservices_error(response, body_codes={400, 404}, allow_empty=True)

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_negative_coordinates_returns_error(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """MVT tile with negative coordinates should return error."""
        response = http_client.get(f"/tiles/{test_layer_id}/5/-1/0.mvt")
        # Negative coordinates are invalid. PA-070/PA-117 (#2418): a GeoServices
        # error now surfaces as HTTP 200 + {"error": {...}} (or a legacy 4xx/route 404).
        assert_geoservices_error(response, body_codes={400, 404}, allow_empty=True)

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_with_where_clause(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """MVT tile WHERE filter narrows the tile payload and empties unmatched tiles."""
        tile_path = f"/tiles/{test_layer_id}/0/0/0.mvt"
        unfiltered = http_client.get(tile_path, params={"where": "1=1"})
        assert unfiltered.status_code == 200, unfiltered.text
        assert len(unfiltered.content) > 0

        selective = http_client.get(tile_path, params={"where": "name = 'alpha'"})
        assert selective.status_code == 200, selective.text
        assert 0 < len(selective.content) < len(unfiltered.content)

        empty = http_client.get(
            tile_path, params={"where": "name = '__nonexistent_mvt_feature__'"}
        )
        assert empty.status_code == 204, empty.text

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_cache_headers(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """Populated MVT tile must return 200 with valid cache headers."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0.mvt")
        assert response.status_code == 200, response.text
        _assert_valid_tile_cache_headers(response.headers)

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_tile_zoom_too_high_returns_error(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """MVT tile with very high zoom should return error or empty."""
        # Zoom 30 is typically above max supported
        response = http_client.get(f"/tiles/{test_layer_id}/30/0/0.mvt")
        assert response.status_code == 400, response.text
        assert "outside supported range" in response.json()["detail"], response.text


class TestMvtTileFormats:
    """Tests for MVT tile format variations."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_extension_required(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """A tile path without the .mvt extension is not routed."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0")
        assert response.status_code == 404, response.text

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_mvt_pbf_extension(
        self, http_client: httpx.Client, test_layer_id: int
    ):
        """The MVT route serves only the .mvt extension."""
        response = http_client.get(f"/tiles/{test_layer_id}/0/0/0.pbf")
        assert response.status_code == 404, response.text
