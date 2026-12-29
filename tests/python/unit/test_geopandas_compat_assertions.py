# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import io
import sys
import unittest
import urllib.error
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _client_compat_assertion_stubs import (
    FakeFrame,
    RecordingCollector,
    load_compat_module,
)

OWS_EXCEPTION_BODY = (
    b'<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">'
    b'<ows:Exception exceptionCode="InvalidParameterValue"><ows:ExceptionText>bad bbox'
    b"</ows:ExceptionText></ows:Exception></ows:ExceptionReport>"
)


def _http_error(code: int, body: bytes) -> urllib.error.HTTPError:
    return urllib.error.HTTPError(
        url="http://honua.test/wfs",
        code=code,
        msg="Error",
        hdrs=None,
        fp=io.BytesIO(body),
    )


def _run_nb_sch01(read_items_side_effect) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    with load_compat_module("geopandas_client.test_ogc_features") as mod:
        collector = RecordingCollector()
        with mock.patch.object(mod, "read_items", side_effect=read_items_side_effect):
            mod.test_nb_sch01_declared_queryable_reaches_the_client(
                "http://honua.test/ogc/features/collections/0/items",
                collector,
            )
        return collector.records


def _run_nb_wfs_bbx01(swapped_effect) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    with load_compat_module("geopandas_client.test_wfs") as mod:
        collector = RecordingCollector()
        lat_lon_frame = FakeFrame(["name", "geometry"], mod.fixture.SUBSET_BBOX_FEATURE_COUNT)
        with mock.patch.object(mod, "read_get_feature", return_value=lat_lon_frame), mock.patch.object(
            mod, "read_get_feature_page", side_effect=swapped_effect
        ):
            mod.test_nb_wfs_bbx01_bbox_axis_order(
                "http://honua.test/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=honua:test_layer",
                collector,
            )
        return collector.records


class GeoPandasCompatAssertionTests(unittest.TestCase):
    def test_nb_sch01_rejects_empty_cql2_filter_result(self) -> None:
        responses = [
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 0),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 1),
        ]
        with self.assertRaises(AssertionError):
            _run_nb_sch01(responses)

    def test_nb_sch01_rejects_properties_http_error_on_passing_path(self) -> None:
        responses = [
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
            _http_error(400, b'{"detail": "invalid property"}'),
        ]
        with self.assertRaises((AssertionError, urllib.error.HTTPError)):
            _run_nb_sch01(responses)

    def test_nb_sch01_rejects_properties_response_missing_queryable(self) -> None:
        responses = [
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
            FakeFrame(["name", "geometry"], 1),
        ]
        with self.assertRaises(AssertionError):
            _run_nb_sch01(responses)

    def test_nb_sch01_passes_when_queryable_is_readable_filterable_and_selectable(self) -> None:
        responses = [
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 10),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 3),
            FakeFrame(["name", "eo:cloud_cover", "geometry"], 1),
        ]
        records = _run_nb_sch01(responses)
        self.assertEqual(len(records), 1)
        self.assertEqual(records[0][0][:2], ("NB-GPD-SCH-01", "pass"))

    def test_nb_wfs_bbx01_rejects_http_500_on_swapped_bbox(self) -> None:
        with self.assertRaises((AssertionError, urllib.error.HTTPError)):
            _run_nb_wfs_bbx01(_http_error(500, b"Internal Server Error"))

    def test_nb_wfs_bbx01_rejects_http_404_on_swapped_bbox(self) -> None:
        with self.assertRaises((AssertionError, urllib.error.HTTPError)):
            _run_nb_wfs_bbx01(_http_error(404, OWS_EXCEPTION_BODY))

    def test_nb_wfs_bbx01_rejects_http_400_without_exception_report(self) -> None:
        with self.assertRaises(AssertionError):
            _run_nb_wfs_bbx01(_http_error(400, b"bad request"))

    def test_nb_wfs_bbx01_passes_on_http_400_with_exception_report(self) -> None:
        records = _run_nb_wfs_bbx01(_http_error(400, OWS_EXCEPTION_BODY))
        self.assertEqual(len(records), 1)
        self.assertEqual(records[0][0][:2], ("NB-GPD-WFS-BBX-01", "pass"))


if __name__ == "__main__":
    unittest.main()
