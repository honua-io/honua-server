# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import json
import os
import sys
import unittest
from copy import deepcopy
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _gdal_compat_assertion_stubs import (
    FakeHttpClient,
    FakeHttpResponse,
    RecordingCollector,
    load_gdal_module,
)

CANONICAL_NAMES = (
    "alpha", "beta", "gamma", "delta", "epsilon",
    "zeta", "eta", "theta", "iota", "lambda",
)


def _canonical_source_document() -> dict[str, object]:
    features: list[dict[str, object]] = []
    for index, name in enumerate(CANONICAL_NAMES):
        geometry = (
            {"type": "Point", "coordinates": [round(-122.49 + index * 0.015, 4), round(37.71 + index * 0.01, 4)]}
            if index < 9
            else None
        )
        feature_id = index + 1
        features.append(
            {
                "type": "Feature",
                "id": feature_id,
                "properties": {"objectid": feature_id, "name": name},
                "geometry": geometry,
            }
        )
    return {"type": "FeatureCollection", "features": features}


def _run_missing_layer(error_code: int | None) -> tuple[list[tuple], int]:
    with load_gdal_module("gdal_ogr.conftest") as conftest, load_gdal_module(
        "gdal_ogr.test_featureserver_errors"
    ) as mod:
        collector = RecordingCollector()
        dsn_calls = 0
        original_dsn = mod.gsrjson_dsn

        def _counting_dsn(layer_url: str, **params: str) -> str:
            nonlocal dsn_calls
            dsn_calls += 1
            return original_dsn(layer_url, **params)

        def _ogr_run(args: list[str]):
            return conftest.OgrResult(args, 1, "", "FAILURE: Unable to open datasource")

        with mock.patch.object(mod, "gsrjson_dsn", _counting_dsn), mock.patch.object(
            mod, "geoservices_error_code", lambda _dsn: error_code
        ):
            mod.TestFeatureServerErrors().test_missing_layer_fails_to_open(
                "http://honua.test/rest/services/browser_compat/FeatureServer/2000",
                _ogr_run,
                collector,
            )
        return collector.records, dsn_calls


def _run_discovery_count(module_name: str, class_name: str, stdout: str) -> list[tuple]:
    with load_gdal_module("gdal_ogr.conftest") as conftest, load_gdal_module(module_name) as mod:
        collector = RecordingCollector()

        def _ogr_run(args: list[str]):
            return conftest.OgrResult(args, 0, stdout, "")

        getattr(mod, class_name)().test_feature_count(
            "OAPIF:http://honua.test/ogc/features", _ogr_run, "0", collector
        )
        return collector.records


def _run_oapif_bbox_query(
    document: dict[str, object], ogr_output: dict[str, object]
) -> tuple[list[str], list[tuple]]:
    with mock.patch.dict(os.environ, {"HONUA_BASE_URL": "http://controlled"}), load_gdal_module(
        "gdal_ogr.conftest"
    ) as conftest, load_gdal_module("gdal_ogr.test_oapif_query") as mod:
        collector = RecordingCollector()
        captured_args: list[str] = []
        client = FakeHttpClient([FakeHttpResponse(200, document)])
        fixtures = {
            "http_client": client,
            "oapif_dsn": "OAPIF:http://controlled/ogc/features",
            "test_collection_id": "0",
            "evidence_collector": collector,
        }
        request = type("FakeRequest", (), {"getfixturevalue": lambda _self, name: fixtures[name]})()

        def _ogr_run(args: list[str]):
            captured_args.extend(args)
            return conftest.OgrResult(args, 0, json.dumps(ogr_output), "")

        mod.TestOapifQuery().test_spatial_query_bbox(request, _ogr_run)
        return captured_args, collector.records


class FeatureServerErrorAssertionTests(unittest.TestCase):
    def test_rejects_500_403_and_none_error_codes(self) -> None:
        for code in (500, 403, None):
            with self.subTest(error_code=code), self.assertRaises(AssertionError):
                _run_missing_layer(code)

    def test_accepts_400_and_404_and_builds_dsn_once(self) -> None:
        for code in (400, 404):
            with self.subTest(error_code=code):
                records, dsn_calls = _run_missing_layer(code)
                self.assertEqual(dsn_calls, 1)
                self.assertEqual(len(records), 1)


class DiscoveryFeatureCountAssertionTests(unittest.TestCase):
    def test_oapif_and_wfs_reject_zero_negative_and_missing_counts(self) -> None:
        bad_outputs = (
            "Layer name: 0\nFeature Count: 0\n",
            "Layer name: 0\nFeature Count: -1\n",
            "Layer name: 0\nFeature Count: unknown\n",
            "Layer name: 0\nGeometry: Point\n",
        )
        targets = (
            ("gdal_ogr.test_oapif_discovery", "TestOapifDiscovery"),
            ("gdal_ogr.test_wfs_discovery", "TestWfsDiscovery"),
        )
        for module_name, class_name in targets:
            for stdout in bad_outputs:
                with self.subTest(module=module_name, stdout=stdout), self.assertRaises(AssertionError):
                    _run_discovery_count(module_name, class_name, stdout)

    def test_oapif_and_wfs_accept_positive_feature_counts(self) -> None:
        for module_name, class_name in (
            ("gdal_ogr.test_oapif_discovery", "TestOapifDiscovery"),
            ("gdal_ogr.test_wfs_discovery", "TestWfsDiscovery"),
        ):
            with self.subTest(module=module_name):
                records = _run_discovery_count(module_name, class_name, "Layer name: 0\nFeature Count: 10\n")
                self.assertEqual(len(records), 1)


class OapifSpatialQueryAssertionTests(unittest.TestCase):
    def test_uses_discriminating_window_and_verifies_exact_subset(self) -> None:
        document = _canonical_source_document()
        selected = {
            "type": "FeatureCollection",
            "features": deepcopy(document["features"][:3]),
        }
        args, records = _run_oapif_bbox_query(document, selected)
        spat_idx = args.index("-spat")
        self.assertEqual(args[spat_idx + 1 : spat_idx + 5], ["-122.495", "37.705", "-122.455", "37.735"])
        self.assertEqual(len(records), 1)

    def test_rejects_unfiltered_empty_wrong_name_and_shifted_geometry(self) -> None:
        document = _canonical_source_document()
        subset = deepcopy(document["features"][:3])

        wrong_name = deepcopy(subset)
        wrong_name[0]["properties"]["name"] = "theta"

        shifted = deepcopy(subset)
        shifted[0]["geometry"]["coordinates"][0] += 0.001

        cases = {
            "unfiltered": deepcopy(document),
            "empty": {"type": "FeatureCollection", "features": []},
            "wrong_name": {"type": "FeatureCollection", "features": wrong_name},
            "shifted_geometry": {"type": "FeatureCollection", "features": shifted},
        }
        for label, bad_output in cases.items():
            with self.subTest(case=label), self.assertRaises(AssertionError):
                _run_oapif_bbox_query(document, bad_output)


if __name__ == "__main__":
    unittest.main()
