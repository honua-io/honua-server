# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for GeoPandas NB-GPD-SCH-01 and NB-GPD-WFS-BBX-01 assertions."""
from __future__ import annotations

import io
import urllib.error
from unittest.mock import patch

import pytest

from shared.cert_test_doubles import ObservationRecorder
from . import test_ogc_features, test_wfs

pytestmark = pytest.mark.geopandas_client

OWS_EXCEPTION_BODY = (
    b'<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">'
    b'<ows:Exception exceptionCode="InvalidParameterValue"><ows:ExceptionText>bad bbox'
    b"</ows:ExceptionText></ows:Exception></ows:ExceptionReport>"
)


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Synthetic assertion controls must never emit live qualification evidence."""
    yield


class _FakeFrame:
    def __init__(self, columns: list[str], rows: int) -> None:
        self.columns = list(columns)
        self._rows = rows

    def __len__(self) -> int:
        return self._rows


def _http_error(code: int, body: bytes) -> urllib.error.HTTPError:
    return urllib.error.HTTPError(
        url="http://controlled.invalid/wfs",
        code=code,
        msg="Error",
        hdrs=None,
        fp=io.BytesIO(body),
    )


def _run_nb_sch01(read_items_side_effect) -> ObservationRecorder:
    observed = ObservationRecorder()
    with patch.object(test_ogc_features, "read_items", side_effect=read_items_side_effect):
        test_ogc_features.test_nb_sch01_declared_queryable_reaches_the_client(
            "http://controlled.invalid/ogc/features/collections/0/items",
            observed,
        )
    return observed


def _run_nb_wfs_bbx01(swapped_effect) -> ObservationRecorder:
    observed = ObservationRecorder()
    lat_lon_frame = _FakeFrame(["name", "geometry"], test_wfs.fixture.SUBSET_BBOX_FEATURE_COUNT)
    with patch.object(test_wfs, "read_get_feature", return_value=lat_lon_frame), patch.object(
        test_wfs, "read_get_feature_page", side_effect=swapped_effect
    ):
        test_wfs.test_nb_wfs_bbx01_bbox_axis_order(
            "http://controlled.invalid/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=honua:test_layer",
            observed,
        )
    return observed


def test_nb_sch01_rejects_empty_cql2_filter_result() -> None:
    observed = ObservationRecorder()
    responses = [
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 0),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 1),
    ]
    with patch.object(test_ogc_features, "read_items", side_effect=responses), pytest.raises(AssertionError):
        test_ogc_features.test_nb_sch01_declared_queryable_reaches_the_client(
            "http://controlled.invalid/ogc/features/collections/0/items",
            observed,
        )
    assert observed.records == []


def test_nb_sch01_rejects_properties_http_error_on_passing_path() -> None:
    observed = ObservationRecorder()
    responses = [
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
        _http_error(400, b'{"detail": "invalid property"}'),
    ]
    with patch.object(test_ogc_features, "read_items", side_effect=responses), pytest.raises(urllib.error.HTTPError):
        test_ogc_features.test_nb_sch01_declared_queryable_reaches_the_client(
            "http://controlled.invalid/ogc/features/collections/0/items",
            observed,
        )
    assert observed.records == []


def test_nb_sch01_rejects_properties_response_missing_queryable() -> None:
    observed = ObservationRecorder()
    responses = [
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
        _FakeFrame(["name", "geometry"], 1),
    ]
    with patch.object(test_ogc_features, "read_items", side_effect=responses), pytest.raises(AssertionError):
        test_ogc_features.test_nb_sch01_declared_queryable_reaches_the_client(
            "http://controlled.invalid/ogc/features/collections/0/items",
            observed,
        )
    assert observed.records == []


def test_nb_sch01_records_fail_when_queryable_missing_and_properties_rejected() -> None:
    observed = ObservationRecorder()
    responses = [
        _FakeFrame(["name", "geometry"], 10),
        _FakeFrame(["name", "geometry"], 3),
        _http_error(400, b'{"detail": "invalid property"}'),
    ]
    with patch.object(test_ogc_features, "read_items", side_effect=responses), pytest.raises(pytest.fail.Exception):
        test_ogc_features.test_nb_sch01_declared_queryable_reaches_the_client(
            "http://controlled.invalid/ogc/features/collections/0/items",
            observed,
        )
    assert len(observed.records) == 1
    assert observed.records[0][0][:2] == ("NB-GPD-SCH-01", "fail")
    assert "HTTP 400" in str(observed.records[0][1]["notes"])


def test_nb_sch01_passes_when_queryable_is_readable_filterable_and_selectable() -> None:
    responses = [
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
        _FakeFrame(["name", "eo:cloud_cover", "geometry"], 1),
    ]
    observed = _run_nb_sch01(responses)
    assert len(observed.records) == 1
    assert observed.records[0][0][:2] == ("NB-GPD-SCH-01", "pass")


@pytest.mark.parametrize(
    "code,body",
    [
        (500, b"Internal Server Error"),
        (404, OWS_EXCEPTION_BODY),
        (400, b"bad request without ows envelope"),
    ],
)
def test_nb_wfs_bbx01_rejects_non_400_or_non_ows_errors(code: int, body: bytes) -> None:
    observed = ObservationRecorder()
    lat_lon_frame = _FakeFrame(["name", "geometry"], test_wfs.fixture.SUBSET_BBOX_FEATURE_COUNT)
    with patch.object(test_wfs, "read_get_feature", return_value=lat_lon_frame), patch.object(
        test_wfs, "read_get_feature_page", side_effect=_http_error(code, body)
    ), pytest.raises(AssertionError):
        test_wfs.test_nb_wfs_bbx01_bbox_axis_order(
            "http://controlled.invalid/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=honua:test_layer",
            observed,
        )
    assert observed.records == []


def test_nb_wfs_bbx01_passes_on_http_400_with_exception_report() -> None:
    observed = _run_nb_wfs_bbx01(_http_error(400, OWS_EXCEPTION_BODY))
    assert len(observed.records) == 1
    assert observed.records[0][0][:2] == ("NB-GPD-WFS-BBX-01", "pass")
