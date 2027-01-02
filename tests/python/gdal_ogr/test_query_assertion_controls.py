# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Assertion controls do not certify a candidate or enter the live GDAL report."""
import json
from copy import deepcopy
from types import SimpleNamespace

import httpx
import pytest

from . import test_featureserver_errors as fs_errors
from . import test_raster_cog_wcs_roundtrip as raster_roundtrip
from . import test_wcs_read as wcs_read
from .conftest import OgrResult
from .controlled_wfs import source_document
from .query_oracles import (
    exact_rows,
    identity,
    source_subset,
)
from .test_oapif_discovery import TestOapifDiscovery as OapifDiscovery
from .test_oapif_query import TestOapifQuery as OapifQueries
from .test_wfs_discovery import TestWfsDiscovery as WfsDiscovery
from .test_wfs_export import TestWfsExport as WfsExports
from .test_wfs_query import TestWfsQuery as WfsQueries


@pytest.fixture(scope="session", autouse=True)
def gdal_available():
    """Pure assertion controls execute even where the native client is unavailable."""
    yield


@pytest.fixture(scope="session", autouse=True)
def _write_evidence_report():
    yield


def canonical_lane_script():
    """Exercise the checkout source, or its actual installed container entrypoint."""
    import shutil
    from pathlib import Path

    checkout = Path(__file__).parents[3] / "docker/client-compat/gdal/run.sh"
    if checkout.is_file():
        return checkout
    installed = shutil.which("run-gdal-lane")
    assert installed, "canonical GDAL entrypoint is unavailable"
    return Path(installed)



def run_probe(document, output, operation, *, filtered=None, collector=None):
    collector = collector if collector is not None else SimpleNamespace(records=[])
    collector.record = lambda *args, **kwargs: collector.records.append((args, kwargs))
    raw = deepcopy(document)
    if operation == "attribute":
        raw["features"] = raw["features"][:1]
    def respond(request):
        response = (filtered if filtered is not None else raw) if "FILTER" in request.url.params else document
        return httpx.Response(200, json=response)
    with httpx.Client(base_url="http://controlled", trust_env=False, transport=httpx.MockTransport(respond)) as client:
        def ogr(args):
            return OgrResult(args, 0, json.dumps(output), "")
        if operation == "attribute":
            WfsQueries().test_attribute_query(client, "WFS:http://controlled/wfs", ogr, "fixture:points", collector)
        elif operation == "bbox":
            WfsQueries().test_spatial_query_bbox(client, "WFS:http://controlled/wfs", ogr, "fixture:points", collector)
        else:
            WfsQueries().test_spatial_query_empty_bbox("WFS:http://controlled/wfs", ogr, "fixture:points")
    return collector.records


@pytest.mark.parametrize("canonical", [True, False])
def test_authored_window_is_a_discriminating_exact_source_subset(monkeypatch, canonical):
    if canonical:
        monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    else:
        monkeypatch.delenv("HONUA_BASE_URL", raising=False)
    document = source_document()
    expected, bounds = source_subset(document, "fixture:points")
    selected = {"type": "FeatureCollection", "features": [feature for feature in document["features"] if feature["id"] in expected]}
    assert len(run_probe(document, selected, "bbox")) == 1
    exact_rows(selected, expected, "fixture:points", bounds=bounds)
    with pytest.raises(AssertionError, match="exact feature count"):
        run_probe(document, document, "bbox")


@pytest.mark.parametrize("fault", ["ignored", "empty", "duplicate", "substituted-id", "wrong-name", "conflicting-id", "missing-id"])
def test_actual_attribute_probe_rejects_nonsemantic_success(monkeypatch, fault):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    output = deepcopy(document)
    output["features"] = output["features"][:1]
    if fault == "ignored":
        output = deepcopy(document)
    elif fault == "empty":
        output["features"] = []
    elif fault == "duplicate":
        output["features"] *= 2
    elif fault == "substituted-id":
        output["features"][0].update(id=2)
        output["features"][0]["properties"]["objectid"] = 2
    elif fault == "wrong-name":
        output["features"][0]["properties"]["name"] = "beta"
    elif fault == "conflicting-id":
        output["features"][0]["properties"]["objectid"] = 2
    else:
        del output["features"][0]["id"]
        del output["features"][0]["properties"]["objectid"]
    with pytest.raises(AssertionError):
        run_probe(document, output, "attribute")


def test_attribute_probe_refuses_matching_identity_corruption_in_both_filtered_paths(monkeypatch):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    filtered = deepcopy(document)
    filtered["features"] = filtered["features"][:1]
    filtered["features"][0]["id"] = 999
    filtered["features"][0]["properties"]["objectid"] = 999
    collector = SimpleNamespace(records=[])
    with pytest.raises(AssertionError, match="unexpected feature identity"):
        run_probe(document, filtered, "attribute", filtered=filtered, collector=collector)
    assert collector.records == []


@pytest.mark.parametrize("fault", ["changed-type", "moved-interior", "removed-vertex", "extra-hole"])
def test_worker_spatial_probe_rejects_same_bounds_geometry_corruption(monkeypatch, fault):
    from shapely.geometry import shape

    monkeypatch.delenv("HONUA_BASE_URL", raising=False)
    document = source_document()
    expected, _ = source_subset(document, "fixture:points")
    output = {"type": "FeatureCollection", "features": [deepcopy(row) for row in document["features"] if row["id"] in expected]}
    target = next(row for row in output["features"] if row["properties"]["name"] == ("beta" if fault in {"changed-type", "moved-interior"} else "epsilon"))
    original = deepcopy(target["geometry"])
    if fault == "changed-type":
        target["geometry"]["type"] = "LineString"
    elif fault == "moved-interior":
        target["geometry"]["coordinates"][1][0] += .0002
    elif fault == "removed-vertex":
        del target["geometry"]["coordinates"][0][1]
    else:
        target["geometry"]["coordinates"].append([
            [-122.418, 37.776], [-122.417, 37.776], [-122.417, 37.777], [-122.418, 37.777], [-122.418, 37.776]])
    assert shape(target["geometry"]).is_valid
    assert shape(target["geometry"]).bounds == shape(original).bounds
    with pytest.raises(AssertionError, match="geometry structure or coordinates"):
        run_probe(document, output, "bbox")


def test_worker_spatial_probe_accepts_ring_and_component_representation_normalization(monkeypatch):
    monkeypatch.delenv("HONUA_BASE_URL", raising=False)
    document = source_document()
    expected, _ = source_subset(document, "fixture:points")
    output = {"type": "FeatureCollection", "features": [deepcopy(row) for row in document["features"] if row["id"] in expected]}
    for row in output["features"]:
        if row["properties"]["name"] == "beta":
            row["geometry"]["coordinates"].reverse()
        elif row["properties"]["name"] == "epsilon":
            ring = row["geometry"]["coordinates"][0][:-1]
            ring = list(reversed(ring[1:] + ring[:1]))
            row["geometry"]["coordinates"][0] = [*ring, ring[0]]
    assert len(run_probe(document, output, "bbox")) == 1


def test_canonical_point_probe_rejects_unexpected_extra_ordinate(monkeypatch):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    output = deepcopy(document)
    output["features"] = output["features"][:3]
    output["features"][0]["geometry"]["coordinates"].append(1)
    with pytest.raises(AssertionError, match="geometry structure or coordinates"):
        run_probe(document, output, "bbox")


@pytest.mark.parametrize("fault", [None, "missing", "duplicate", "wrong-name", "wrong-id"])
def test_actual_csv_export_probe_requires_exact_persisted_rows(monkeypatch, tmp_path, fault):
    import csv

    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    rows = [{"objectid": row["id"], "name": row["properties"]["name"]} for row in document["features"]]
    if fault == "missing":
        rows.pop()
    elif fault == "duplicate":
        rows[-1] = deepcopy(rows[0])
    elif fault == "wrong-name":
        rows[0]["name"] = "substituted"
    elif fault == "wrong-id":
        rows[0]["objectid"] = 999
    collector = SimpleNamespace(records=[])
    collector.record = lambda *args, **kwargs: collector.records.append((args, kwargs))
    def ogr(args):
        assert args[-2:] == ["-nln", "wfs_export"]
        directory = tmp_path / "wfs_csv_out"
        directory.mkdir()
        with (directory / "wfs_export.csv").open("w", newline="", encoding="utf-8") as stream:
            writer = csv.DictWriter(stream, fieldnames=["objectid", "name"])
            writer.writeheader()
            writer.writerows(rows)
        return OgrResult(args, 0, "", "")
    with httpx.Client(base_url="http://controlled", trust_env=False, transport=httpx.MockTransport(lambda request: httpx.Response(200, json=document))) as client:
        def execute():
            WfsExports().test_export_csv(client, "WFS:http://controlled/wfs", ogr, "fixture:points", tmp_path, collector)
        if fault:
            with pytest.raises(AssertionError):
                execute()
            assert collector.records == []
        else:
            execute()
            assert len(collector.records) == 1


@pytest.mark.parametrize("fault", ["outside", "changed-bounds", "small-coordinate-drift", "null", "empty", "duplicate", "null-only-empty-window"])
def test_actual_spatial_probes_reject_wrong_rows_and_coordinates(monkeypatch, fault):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    output = deepcopy(document)
    output["features"] = output["features"][:3]
    operation = "bbox"
    if fault == "outside":
        output["features"][0]["geometry"]["coordinates"] = [0, 0]
    elif fault == "changed-bounds":
        output["features"][0]["geometry"]["coordinates"][0] += .001
    elif fault == "small-coordinate-drift":
        output["features"][0]["geometry"]["coordinates"][0] += .00001
    elif fault == "null":
        output["features"][0]["geometry"] = None
    elif fault == "empty":
        output["features"] = []
    elif fault == "duplicate":
        output["features"][1] = deepcopy(output["features"][0])
    else:
        output["features"] = [deepcopy(document["features"][-1])]
        operation = "empty"
    with pytest.raises(AssertionError):
        run_probe(document, output, operation)


@pytest.mark.parametrize("identifier", [True, 1.0, "unrelated.1", "points.extra.1", "fixture:points.1.extra", "", None])
def test_invalid_or_unrelated_wfs_identity_is_refused(identifier):
    with pytest.raises(AssertionError):
        identity({"id": identifier, "properties": {}}, "fixture:points")


@pytest.mark.parametrize("identifier", [1, "1", "points.1", "fixture:points.1", "fixture.points.1"])
def test_documented_wfs_fid_forms_retain_one_identity(identifier):
    assert identity({"id": identifier, "properties": {"objectid": 1}}, "fixture:points") == 1


def test_actual_attribute_and_empty_window_probes_accept_correct_results(monkeypatch):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    output = deepcopy(document)
    output["features"] = output["features"][:1]
    assert len(run_probe(document, output, "attribute")) == 1
    assert run_probe(document, {"type": "FeatureCollection", "features": []}, "empty") == []




@pytest.mark.parametrize("missing", ["ogrinfo", "ogr2ogr", "gdalinfo", "gdal_translate"])
def test_canonical_lane_refuses_missing_native_tool_before_connecting(tmp_path, missing):
    import os
    import subprocess

    for tool in ("ogrinfo", "ogr2ogr", "gdalinfo", "gdal_translate"):
        if tool != missing:
            executable = tmp_path / tool
            executable.write_text("#!/bin/sh\nexit 0\n")
            executable.chmod(0o755)
    script = canonical_lane_script()
    result = subprocess.run(["/bin/bash", str(script)], env={**os.environ, "PATH": str(tmp_path)},
                            capture_output=True, text=True, timeout=10, check=False)
    assert result.returncode == 1
    assert f"GDAL lane requires {missing}" in result.stderr


def test_canonical_lane_refuses_unusable_native_client_before_connecting(tmp_path):
    import os
    import subprocess

    for tool in ("ogrinfo", "ogr2ogr", "gdalinfo", "gdal_translate"):
        executable = tmp_path / tool
        executable.write_text("#!/bin/sh\nexit 9\n")
        executable.chmod(0o755)
    script = canonical_lane_script()
    result = subprocess.run(["/bin/bash", str(script)], env={**os.environ, "PATH": str(tmp_path)},
                            capture_output=True, text=True, timeout=10, check=False)
    assert result.returncode == 9


def test_canonical_lane_does_not_swallow_failed_assertion_controls(tmp_path):
    import os
    import shlex
    import subprocess

    for tool in ("ogrinfo", "ogr2ogr", "gdalinfo", "gdal_translate"):
        executable = tmp_path / tool
        executable.write_text("#!/bin/sh\nexit 0\n")
        executable.chmod(0o755)
    executable = tmp_path / "pytest"
    executable.write_text('#!/bin/sh\nprintf "%s\\n" "$*" >> "$CALLS"\nexit 17\n')
    executable.chmod(0o755)
    calls = tmp_path / "calls"
    script = canonical_lane_script().read_text()
    assert script.count("cd /workspace") == 1
    result = subprocess.run(["/bin/bash"], input=script.replace("cd /workspace", f"cd {shlex.quote(str(tmp_path))}"),
                            env={**os.environ, "PATH": str(tmp_path), "CALLS": str(calls)},
                            capture_output=True, text=True, timeout=10, check=False)
    assert result.returncode == 17
    assert calls.read_text().splitlines() == [
        'tests/python/gdal_ogr/test_query_assertion_controls.py tests/python/gdal_ogr/test_wfs_query_native_controls.py --tb=short -v --override-ini=addopts=']


def _collector():
    collector = SimpleNamespace(records=[])
    collector.record = lambda *args, **kwargs: collector.records.append((args, kwargs))
    return collector


def _fake_request(fixtures):
    return SimpleNamespace(getfixturevalue=fixtures.__getitem__)


def _geotiff_info(size, geo_transform, pixel_value):
    return {
        "driverShortName": "GTiff",
        "size": size,
        "geoTransform": geo_transform,
        "coordinateSystem": {"wkt": 'GEOGCRS["WGS 84",ID["EPSG",4326]]'},
        "bands": [{"computedMin": pixel_value, "computedMax": pixel_value}],
    }


def _run_missing_layer(monkeypatch, error_code):
    collector, dsn_calls, original_dsn = _collector(), 0, fs_errors.gsrjson_dsn

    def counting_dsn(layer_url, **params):
        nonlocal dsn_calls
        dsn_calls += 1
        return original_dsn(layer_url, **params)

    monkeypatch.setattr(fs_errors, "gsrjson_dsn", counting_dsn)
    monkeypatch.setattr(fs_errors, "geoservices_error_code", lambda _dsn: error_code)
    fs_errors.TestFeatureServerErrors().test_missing_layer_fails_to_open(
        "http://controlled/rest/services/browser_compat/FeatureServer/2000",
        lambda args: OgrResult(args, 1, "", "FAILURE: Unable to open datasource"),
        collector,
    )
    return collector.records, dsn_calls


@pytest.mark.parametrize("error_code", [500, 403, None])
def test_featureserver_missing_layer_rejects_unexpected_error_codes(monkeypatch, error_code):
    with pytest.raises(AssertionError):
        _run_missing_layer(monkeypatch, error_code)


@pytest.mark.parametrize("error_code", [400, 404])
def test_featureserver_missing_layer_accepts_400_and_404_with_single_dsn(monkeypatch, error_code):
    records, dsn_calls = _run_missing_layer(monkeypatch, error_code)
    assert dsn_calls == 1 and len(records) == 1


@pytest.mark.parametrize("cls", [OapifDiscovery, WfsDiscovery])
@pytest.mark.parametrize("stdout", [
    "Layer name: 0\nFeature Count: 0\n",
    "Layer name: 0\nFeature Count: -1\n",
    "Layer name: 0\nFeature Count: unknown\n",
    "Layer name: 0\nGeometry: Point\n",
])
def test_discovery_feature_count_rejects_non_positive_and_missing(cls, stdout):
    collector = _collector()
    with pytest.raises(AssertionError):
        cls().test_feature_count("OAPIF:http://controlled/ogc/features", lambda args: OgrResult(args, 0, stdout, ""), "0", collector)
    assert collector.records == []


@pytest.mark.parametrize("cls", [OapifDiscovery, WfsDiscovery])
def test_discovery_feature_count_accepts_positive(cls):
    collector = _collector()
    cls().test_feature_count("OAPIF:http://controlled/ogc/features", lambda args: OgrResult(args, 0, "Layer name: 0\nFeature Count: 10\n", ""), "0", collector)
    assert len(collector.records) == 1


def _corrupt_oapif_subset(document, subset, fault):
    if fault == "ogr-unfiltered":
        return deepcopy(document)
    if fault == "ogr-includes-null":
        return {"type": "FeatureCollection", "features": [*subset["features"], deepcopy(document["features"][-1])]}
    if fault == "empty":
        return {"type": "FeatureCollection", "features": []}
    if fault == "wrong-name":
        subset["features"][0]["properties"]["name"] = "theta"
    elif fault == "shifted-geometry":
        subset["features"][0]["geometry"]["coordinates"][0] += 0.001
    return subset


@pytest.mark.parametrize(
    "fault",
    [None, "server-unfiltered", "server-missing-null", "ogr-unfiltered", "ogr-includes-null", "empty", "wrong-name", "shifted-geometry"],
)
def test_oapif_bbox_probe_enforces_server_and_ogr_filtering(monkeypatch, fault):
    monkeypatch.setenv("HONUA_BASE_URL", "http://controlled")
    document = source_document()
    selected = {"type": "FeatureCollection", "features": deepcopy(document["features"][:3])}
    null_feature = deepcopy(document["features"][-1])
    assert null_feature["geometry"] is None
    server_expected = {"type": "FeatureCollection", "features": [*deepcopy(selected["features"]), null_feature]}
    if fault == "server-unfiltered":
        server_bbox = deepcopy(document)
    elif fault == "server-missing-null":
        server_bbox = deepcopy(selected)
    else:
        server_bbox = server_expected
    ogr_output = _corrupt_oapif_subset(document, deepcopy(selected), fault)
    seen_bbox, captured_args, collector = [], [], _collector()

    def respond(request):
        if "bbox" in request.url.params:
            seen_bbox.append(request.url.params["bbox"])
            return httpx.Response(200, json=server_bbox)
        return httpx.Response(200, json=document)

    with httpx.Client(base_url="http://controlled", trust_env=False, transport=httpx.MockTransport(respond)) as client:
        req = _fake_request({"http_client": client, "oapif_dsn": "OAPIF:http://controlled/ogc/features", "test_collection_id": "0", "evidence_collector": collector})
        def ogr(args):
            captured_args.extend(args)
            return OgrResult(args, 0, json.dumps(ogr_output), "")
        if fault:
            with pytest.raises(AssertionError):
                OapifQueries().test_spatial_query_bbox(req, ogr)
            assert collector.records == []
        else:
            OapifQueries().test_spatial_query_bbox(req, ogr)
            assert seen_bbox == ["-122.495,37.705,-122.455,37.735"]
            assert "-preserve_fid" in captured_args
            assert captured_args[captured_args.index("-spat") + 1 : captured_args.index("-spat") + 5] == ["-122.495", "37.705", "-122.455", "37.735"]
            assert len(collector.records) == 1


@pytest.mark.parametrize("case", [
    (wcs_read.BROWSER_COMPAT_BOUNDS, (-122.44, 37.75, -122.40, 37.78), [-122.44015625, 0.04046875 / 32, 0.0, 37.7803125, 0.0, -0.030625 / 32], wcs_read.BROWSER_COMPAT_PIXEL),
    (wcs_read.TEST_SERVICE_BOUNDS, (-122.48, 37.72, -122.38, 37.82), [-122.48125, 0.103125 / 32, 0.0, 37.8203125, 0.0, -0.100625 / 32], wcs_read.TEST_SERVICE_PIXEL),
])
def test_geotiff_bounds_accept_whole_cell_snapped_wcs_subsets(case):
    bounds, subset, snapped_gt, pixel = case
    tol = ((bounds[2] - bounds[0]) / wcs_read.SEEDED_RASTER_DIM, (bounds[3] - bounds[1]) / wcs_read.SEEDED_RASTER_DIM)
    expected = wcs_read.ExpectedGeoTiff(size=[32, 32], pixel_value=pixel, bounds=subset, bounds_tolerance=tol)
    wcs_read.assert_valid_geotiff_info(_geotiff_info([32, 32], snapped_gt, pixel), expected)


@pytest.mark.parametrize("gt", [
    [-122.45, 0.07 / 32, 0.0, 37.80, 0.0, -0.07 / 32],
    [-122.445, 0.04 / 32, 0.0, 37.78, 0.0, -0.03 / 32],
    [-122.44, 0.04 / 32, 0.0, 37.79, 0.0, -0.03 / 32],
    [-122.44, 0.06 / 32, 0.0, 37.78, 0.0, -0.03 / 32],
    [-122.44, 0.04 / 32, 0.0, 37.78, 0.0, -0.05 / 32],
    [-122.44, 0.04 / 32, 0.001, 37.78, 0.0, -0.03 / 32],
])
def test_geotiff_bounds_reject_full_extent_wrong_origin_scale_and_skew(gt):
    expected = wcs_read.ExpectedGeoTiff(size=[32, 32], pixel_value=wcs_read.BROWSER_COMPAT_PIXEL, bounds=(-122.44, 37.75, -122.40, 37.78), bounds_tolerance=(0.07 / 64, 0.07 / 64))
    with pytest.raises(AssertionError):
        wcs_read.assert_valid_geotiff_info(_geotiff_info([32, 32], gt, wcs_read.BROWSER_COMPAT_PIXEL), expected)


def test_wcs_subset_roundtrip_enforces_geotransform_bounds(monkeypatch, tmp_path):
    monkeypatch.setenv("HONUA_GDAL_WCS_SERVICE", "svc-browser-compat-image")
    monkeypatch.setattr(raster_roundtrip, "_download_geotiff", lambda _url, dest: dest)

    def run_case(gt):
        collector = _collector()
        info = _geotiff_info([32, 32], gt, 180.0)
        ogr = lambda args, timeout=30.0: OgrResult(args, 0, json.dumps(info) if args[0] == "gdalinfo" else "", "")
        raster_roundtrip.test_wcs_subset_and_scalesize_geotiff(_fake_request({"base_url": "http://controlled", "evidence_collector": collector}), ogr, tmp_path)
        return collector.records

    with pytest.raises(AssertionError):
        run_case([-122.45, 0.07 / 32, 0.0, 37.80, 0.0, -0.07 / 32])
    records = run_case([-122.44015625, 0.04046875 / 32, 0.0, 37.7803125, 0.0, -0.030625 / 32])
    assert len(records) == 1 and records[0][0] == ("test_wcs_subset_and_scalesize_geotiff", "wcs", "read", "pass")


def test_imageserver_export_requests_subwindow_and_enforces_bounds(monkeypatch, tmp_path):
    monkeypatch.setenv("HONUA_GDAL_GEOSERVICES_SERVICE", "browser_compat")
    monkeypatch.setattr(raster_roundtrip, "_imageserver_available", lambda _b, _s: True)
    seen_urls = []
    monkeypatch.setattr(raster_roundtrip, "_download_geotiff", lambda url, dest: (seen_urls.append(url), dest)[1])

    def run_case(gt):
        collector = _collector()
        info = _geotiff_info([32, 32], gt, 180.0)
        ogr = lambda args, timeout=30.0: OgrResult(args, 0, json.dumps(info) if args[0] == "gdalinfo" else "", "")
        raster_roundtrip.test_imageserver_export_geotiff_via_gdalinfo(_fake_request({"base_url": "http://controlled", "evidence_collector": collector}), ogr, tmp_path)
        return collector.records

    with pytest.raises(AssertionError):
        run_case([-122.45, 0.07 / 32, 0.0, 37.80, 0.0, -0.07 / 32])
    assert len(run_case([-122.4325, 0.035 / 32, 0.0, 37.7825, 0.0, -0.035 / 32])) == 1
    assert "bbox=-122.4325%2C37.7475%2C-122.3975%2C37.7825" in seen_urls[-1] and "size=32%2C32" in seen_urls[-1]


def test_published_cog_roundtrip_enforces_window_geotransform_bounds(monkeypatch, tmp_path):
    monkeypatch.setattr(raster_roundtrip, "http_status", lambda _u, method="GET": 200)
    full_info = _geotiff_info([64, 64], [-122.5, 0.15 / 64, 0.0, 37.84, 0.0, -0.14 / 64], 128.0)

    def run_case(window_gt):
        collector, infos = _collector(), [full_info, _geotiff_info([32, 32], window_gt, 128.0)]
        ogr = lambda args, timeout=30.0: OgrResult(args, 0, json.dumps(infos.pop(0)) if args[0] == "gdalinfo" else "", "")
        raster_roundtrip.test_published_cog_vsicurl_roundtrip(_fake_request({"base_url": "http://controlled", "evidence_collector": collector}), ogr, tmp_path)
        return collector.records

    with pytest.raises(AssertionError):
        run_case([-122.5, 0.15 / 32, 0.0, 37.84, 0.0, -0.14 / 32])
    assert len(run_case([-122.5, 0.15 / 64, 0.0, 37.84, 0.0, -0.14 / 64])) == 1
