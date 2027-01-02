"""Temporary header file cleanup tests for the QGIS lane."""
import contextlib
import importlib
import os
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock


class _FakeCheck:
    detail = ""

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return True


class _FakeCell:
    primary_request_url = ""

    def check(self, *_args):
        return _FakeCheck()

    def write(self):
        pass


class _FakeError:
    def summary(self):
        return ""


class _FakeRecorder:
    gdal_fetched = []


def _make_layer_class():
    class _FakeLayer:
        def __init__(self, *_args):
            pass

        def isValid(self):
            return False

        def error(self):
            return _FakeError()

    return _FakeLayer


def _make_failing_layer_class(gdal_state: dict):
    class _FailingLayer:
        def __init__(self, *_args):
            if gdal_state.get("GDAL_HTTP_HEADER_FILE"):
                raise RuntimeError("boom")

        def isValid(self):
            return False

        def error(self):
            return _FakeError()

    return _FailingLayer


def _fake_qgis_modules(layer_cls) -> dict[str, types.ModuleType]:
    qgis_mod = types.ModuleType("qgis")
    qgis_core = types.ModuleType("qgis.core")
    for name in (
        "QgsFeature", "QgsFeatureRequest", "QgsGeometry", "QgsPointXY",
        "QgsRaster", "QgsRectangle", "QgsVectorLayer", "QgsVectorTileLayer", "QgsWkbTypes",
    ):
        setattr(qgis_core, name, lambda *_args, **_kwargs: None)
    qgis_core.Qgis = types.SimpleNamespace(version=lambda: "3.44.13")
    qgis_core.QgsRasterLayer = layer_cls
    qgis_pyqt = types.ModuleType("qgis.PyQt")
    qgis_qtcore = types.ModuleType("qgis.PyQt.QtCore")
    qgis_qtcore.QVariant = object
    return {
        "qgis": qgis_mod,
        "qgis.core": qgis_core,
        "qgis.PyQt": qgis_pyqt,
        "qgis.PyQt.QtCore": qgis_qtcore,
    }


def _fake_harness_modules(gdal_state: dict) -> dict[str, types.ModuleType]:
    qgiskit_mod = types.ModuleType("qgiskit")
    qgiskit_mod.recording = lambda: contextlib.nullcontext(_FakeRecorder())
    qgiskit_mod.render = lambda *_args: (0,)

    cellkit_mod = types.ModuleType("cellkit")
    cellkit_mod.Cell = _FakeCell
    cellkit_mod.expect = lambda *_args: None

    rosterenv_mod = types.ModuleType("rosterenv")
    rosterenv_mod.url = lambda path: "http://honua:5000" + path
    rosterenv_mod.WFS_TYPE = "service:layer"
    rosterenv_mod.WFS_PROTECTED_TYPE = "protected:layer"
    rosterenv_mod.MAP_LAYER = "service:layer"
    rosterenv_mod.MAP_PROTECTED_LAYER = "protected:layer"
    rosterenv_mod.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv_mod.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv_mod.api_key_headers = lambda: {"X-API-Key": "good"}
    rosterenv_mod.bearer_headers = lambda: {"Authorization": "Bearer good"}

    osgeo_mod = types.ModuleType("osgeo")
    gdal_mod = types.ModuleType("osgeo.gdal")
    gdal_mod.SetConfigOption = lambda k, v: gdal_state.__setitem__(k, v)
    osgeo_mod.gdal = gdal_mod
    return {
        "qgiskit": qgiskit_mod,
        "cellkit": cellkit_mod,
        "rosterenv": rosterenv_mod,
        "osgeo": osgeo_mod,
        "osgeo.gdal": gdal_mod,
    }


def _load_qgis_cells(modules: dict[str, types.ModuleType]):
    lane_dir = str(Path(__file__).resolve().parents[3] / "certification" / "bounded-roster" / "lanes" / "qgis")
    with mock.patch.dict(sys.modules, modules):
        sys.modules.pop("qgis_assertions", None)
        sys.modules.pop("qgis_cells", None)
        sys.path.insert(0, lane_dir)
        try:
            mod = importlib.import_module("qgis_cells")
        finally:
            sys.path.remove(lane_dir)
        mod._cell = lambda *_args: _FakeCell()
        return mod


class QgisHeaderCleanupTests(unittest.TestCase):
    def test_maps_service_unlinks_header_temp_files(self) -> None:
        gdal_state: dict = {}
        self._assert_cleanup(_make_layer_class(), gdal_state)

    def test_maps_service_unlinks_header_temp_files_on_error(self) -> None:
        gdal_state: dict = {}
        self._assert_cleanup(_make_failing_layer_class(gdal_state), gdal_state)

    def _assert_cleanup(self, layer_cls, gdal_state: dict) -> None:
        modules = {**_fake_qgis_modules(layer_cls), **_fake_harness_modules(gdal_state)}
        mod = _load_qgis_cells(modules)
        seen_paths: list[str] = []
        orig_set = modules["osgeo.gdal"].SetConfigOption

        def _record_set(key: str, value: str | None) -> None:
            if key == "GDAL_HTTP_HEADER_FILE" and value:
                seen_paths.append(value)
            orig_set(key, value)

        modules["osgeo.gdal"].SetConfigOption = _record_set
        with tempfile.TemporaryDirectory() as tmp:
            with (
                mock.patch.dict(sys.modules, modules),
                mock.patch.dict(os.environ, {"TMPDIR": tmp}),
                mock.patch.object(tempfile, "tempdir", tmp),
            ):
                mod.maps_service()
            leftovers = list(Path(tmp).glob("*.headers"))
        self.assertGreaterEqual(len(seen_paths), 1, "expected at least one credential header file")
        self.assertEqual([], leftovers, f"header temp files leaked: {leftovers}")
        self.assertIsNone(gdal_state.get("GDAL_HTTP_HEADER_FILE"))


PNG_BYTES = b"\x89PNG\r\n\x1a\nfake-png-payload"


class _CheckFailed(AssertionError):
    pass


def _expect(condition, message=""):
    if not condition:
        raise _CheckFailed(message)


class _RecordedCheck:
    def __init__(self, facet, name):
        self.facet = facet
        self.name = name
        self.outcome = "pass"
        self.detail = ""
        self.error = None


class _RecordingCell:
    primary_request_url = ""

    def __init__(self):
        self.checks = {}

    @contextlib.contextmanager
    def check(self, facet, name):
        record = _RecordedCheck(facet, name)
        try:
            yield record
        except Exception as error:  # noqa: BLE001
            record.outcome = "fail"
            record.error = error
        self.checks[facet] = record

    def write(self):
        pass


class _FakeExtent:
    def __init__(self, bounds):
        self._bounds = bounds

    def xMinimum(self):
        return self._bounds[0]

    def yMinimum(self):
        return self._bounds[1]

    def xMaximum(self):
        return self._bounds[2]

    def yMaximum(self):
        return self._bounds[3]

    def toString(self, *_args):
        return str(self._bounds)


def _exchange(method, url, status_and_type):
    status, content_type = status_and_type
    return types.SimpleNamespace(method=method, url=url, status=status, content_type=content_type)


class _ListRecorder:
    def __init__(self, exchanges=None, gdal_fetched=None):
        self.exchanges = list(exchanges or [])
        self.gdal_fetched = list(gdal_fetched or [])

    def matching(self, fragment, method=None):
        return [item for item in self.exchanges if fragment in item.url and (method is None or item.method == method)]


class _FakeReply:
    def __init__(self, status, content_type, body):
        self._status, self._type, self._body = status, content_type, body

    def attribute(self, _attr):
        return self._status

    def rawHeader(self, name):
        return self._type.encode("latin-1") if name == b"Content-Type" and self._type else b""

    def content(self):
        return self._body


def _resolve_fake_response(url, cfg):
    if "REQUEST=DescribeFeatureType" in url:
        probe = cfg.get("probe") or {"status": 400, "content_type": "application/xml", "body": b"<ows:ExceptionReport/>"}
        return _FakeReply(probe["status"], probe["content_type"], probe["body"]), 0 if probe["status"] == 200 else 1
    path = url.split("?", 1)[0].split("#", 1)[0].rstrip("/")
    if path.endswith("/collections/2000"):
        return _FakeReply(200, "application/json", b'{"id":"2000"}'), 0
    reply = _FakeReply(cfg.get("status", 200), cfg.get("content_type", "image/png"), cfg.get("body", PNG_BYTES))
    return reply, cfg.get("error", 0)


def _make_blocking_request_cls(spec=None, requested_urls=None):
    cfg = spec or {}

    class _FakeBlockingRequest:
        NoError = 0

        def __init__(self):
            self._reply = _FakeReply(cfg.get("status", 200), cfg.get("content_type", "image/png"), cfg.get("body", PNG_BYTES))

        def get(self, request):
            if requested_urls is not None:
                requested_urls.append(request.url)
            self._reply, err = _resolve_fake_response(request.url, cfg)
            return err

        def errorMessage(self):
            return f"network error {cfg.get('error', 0)}"

        def reply(self):
            return self._reply

    return _FakeBlockingRequest


def _make_strict_modules(layer_cls, recorder, blocking_cls):
    gdal_state = {}
    modules = {**_fake_qgis_modules(layer_cls), **_fake_harness_modules(gdal_state)}
    modules["cellkit"].Cell = _RecordingCell
    modules["cellkit"].expect = _expect
    modules["qgiskit"].recording = lambda: contextlib.nullcontext(recorder)
    modules["qgiskit"].AUTHCFG = {
        "api-key": "cfg-api",
        "oidc-bearer": "cfg-oidc",
        "wrong-api-key": "cfg-wrong",
        "expired-bearer": "cfg-expired",
    }
    modules["qgis.core"].QgsBlockingNetworkRequest = blocking_cls
    modules["qgis.PyQt.QtCore"].QUrl = lambda url: url
    qt_network = types.ModuleType("qgis.PyQt.QtNetwork")
    qt_network.QNetworkRequest = type("QNetworkRequest", (), {
        "HttpStatusCodeAttribute": 0,
        "__init__": lambda self, url: setattr(self, "url", url),
    })
    modules["qgis.PyQt.QtNetwork"] = qt_network
    return modules


class QgisMapsAssertionTests(unittest.TestCase):
    def _run_maps(self, overrides=None, requested_urls=None):
        cfg = overrides or {}
        authid = cfg.get("authid", "EPSG:4326")
        extent = cfg.get("extent", (-122.45, 37.73, -122.38, 37.80))
        bands = cfg.get("bands", 4)
        gdal_fetched = cfg.get("gdal_fetched", [
            "http://honua:5000/ogc/maps/collections/2000",
            "http://honua:5000/ogc/maps/collections/2000/map?bbox=-122.45,37.73,-122.38,37.80",
        ])

        class _Layer:
            def __init__(self, *_args):
                pass

            def isValid(self):
                return True

            def error(self):
                return _FakeError()

            def crs(self):
                return types.SimpleNamespace(authid=lambda: authid)

            def extent(self):
                return _FakeExtent(extent)

            def bandCount(self):
                return bands

        recorder = _ListRecorder(gdal_fetched=gdal_fetched)
        blocking_cls = _make_blocking_request_cls(cfg, requested_urls=requested_urls)
        modules = _make_strict_modules(_Layer, recorder, blocking_cls)
        cell = _RecordingCell()
        with mock.patch.dict(sys.modules, modules):
            mod = _load_qgis_cells(modules)
            mod._cell = lambda *_args: cell
            mod.maps_service()
        return cell.checks

    def test_crs_axis_passes_for_lon_lat_extent(self) -> None:
        self.assertEqual("pass", self._run_maps()["crs-axis"].outcome)
        self.assertEqual("pass", self._run_maps({"authid": "OGC:CRS84"})["crs-axis"].outcome)

    def test_crs_axis_fails_for_web_mercator_crs_or_extent_or_world_extent(self) -> None:
        web_mercator_extent = (-13631000, 4543000, -13622000, 4552000)
        self.assertEqual("fail", self._run_maps({"authid": "EPSG:3857", "extent": web_mercator_extent})["crs-axis"].outcome)
        self.assertEqual("fail", self._run_maps({"authid": "EPSG:4326", "extent": web_mercator_extent})["crs-axis"].outcome)
        self.assertEqual("fail", self._run_maps({"authid": "EPSG:4326", "extent": (-180, -90, 180, 90)})["crs-axis"].outcome)

    def test_media_schema_skips_collection_json_and_requests_map_url(self) -> None:
        requested = []
        checks = self._run_maps(requested_urls=requested)
        self.assertEqual("pass", checks["media-schema"].outcome)
        self.assertEqual(["http://honua:5000/ogc/maps/collections/2000/map?bbox=-122.45,37.73,-122.38,37.80"], requested)

    def test_media_schema_falls_back_when_only_collection_url_fetched(self) -> None:
        requested = []
        checks = self._run_maps({"gdal_fetched": ["http://honua:5000/ogc/maps/collections/2000"]}, requested_urls=requested)
        self.assertEqual("pass", checks["media-schema"].outcome)
        self.assertEqual(["http://honua:5000/ogc/maps/collections/2000/map?width=64&height=64&f=png"], requested)

    def test_media_schema_fails_for_non_png_or_zero_bands_or_500(self) -> None:
        self.assertEqual("fail", self._run_maps({"content_type": "image/jpeg", "body": b"\xff\xd8\xffjpeg"})["media-schema"].outcome)
        self.assertEqual("fail", self._run_maps({"content_type": "image/png", "body": b"II*\x00tiff"})["media-schema"].outcome)
        self.assertEqual("fail", self._run_maps({"bands": 0})["media-schema"].outcome)
        self.assertEqual("fail", self._run_maps({"status": 500})["media-schema"].outcome)


class QgisOwsNegativeAssertionTests(unittest.TestCase):
    def _run_invalid_negative(self, operation_name, exchanges):
        return self._execute_negative(operation_name, exchanges)

    def _run_valid_wms_negative(self, exchanges):
        return self._execute_negative("wms_operation", exchanges, {"valid": True})

    def _execute_negative(self, operation_name, exchanges, options=None):
        opts = options or {}
        valid = opts.get("valid", False)
        probe = opts.get("probe")
        fresh_calls = opts.get("fresh_calls")

        class _Layer:
            def __init__(self, *_args):
                pass

            def isValid(self):
                return valid

            def error(self):
                return _FakeError()

        recorder = _ListRecorder(exchanges=exchanges)
        blocking_spec = {"probe": probe} if probe is not None else None
        modules = _make_strict_modules(_Layer, recorder, _make_blocking_request_cls(blocking_spec))
        modules["qgis.core"].QgsVectorLayer = _Layer
        modules["qgiskit"].render = lambda *_args, **_kwargs: (0, 0)
        cell = _RecordingCell()
        with mock.patch.dict(sys.modules, modules):
            mod = _load_qgis_cells(modules)

            def _dispatch(module_name, func_name, *args):
                if fresh_calls is not None:
                    fresh_calls.append((module_name, func_name, args))
                if func_name == "wfs_negative_probe":
                    return mod.wfs_negative_probe()
                return ["invalid", [401]]

            modules["qgiskit"].in_fresh_process = _dispatch
            mod._cell = lambda *_args: cell
            getattr(mod, operation_name)()
        return cell.checks["negative"]

    def test_wfs_negative_runs_in_fresh_process_and_validates_describe_probe(self) -> None:
        caps = [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetCapabilities", (200, "text/xml"))]
        fresh_calls = []
        ok_check = self._execute_negative("wfs_operation", caps, {"fresh_calls": fresh_calls})
        self.assertEqual("pass", ok_check.outcome)
        self.assertIn(("qgis_cells", "wfs_negative_probe", ()), fresh_calls)
        self.assertIn("client refused locally", ok_check.detail)
        for bad_probe in (
            {"status": 500, "content_type": "text/plain", "body": b"boom"},
            {"status": None, "content_type": None, "body": b""},
            {"status": 200, "content_type": "application/xml", "body": b"<xsd:schema/>"},
        ):
            with self.subTest(probe_status=bad_probe["status"]):
                self.assertEqual("fail", self._execute_negative("wfs_operation", caps, {"probe": bad_probe}).outcome)
        exc_probe = {"status": 200, "content_type": "application/xml", "body": b"<ows:ExceptionReport/>"}
        self.assertEqual("pass", self._execute_negative("wfs_operation", caps, {"probe": exc_probe}).outcome)

    def test_negative_fails_on_http_500_for_wfs_wms_wmts(self) -> None:
        cases = (
            ("wfs_operation", [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetFeature", (500, "text/plain"))]),
            ("wfs_operation", [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetCapabilities", (500, "text/plain"))]),
            ("wms_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetMap", (500, "text/plain"))]),
            ("wms_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetCapabilities", (500, "text/plain"))]),
            ("wmts_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMTS/no-such-layer/default/WebMercatorQuad/0/0/0.png", (500, "text/plain"))]),
            ("wmts_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities", (500, "text/plain"))]),
        )
        for operation_name, exchanges in cases:
            with self.subTest(operation=operation_name, url=exchanges[0].url):
                self.assertEqual("fail", self._run_invalid_negative(operation_name, exchanges).outcome)

    def test_negative_fails_on_timeout_or_empty_exchanges_for_wfs_wms_wmts(self) -> None:
        for operation_name in ("wfs_operation", "wms_operation", "wmts_operation"):
            with self.subTest(operation=operation_name, case="empty"):
                self.assertEqual("fail", self._run_invalid_negative(operation_name, []).outcome)
            with self.subTest(operation=operation_name, case="none-status"):
                exchanges = [_exchange("GET", "http://honua:5000/ows?REQUEST=GetCapabilities", (None, None))]
                self.assertEqual("fail", self._run_invalid_negative(operation_name, exchanges).outcome)

    def test_wms_negative_fails_when_valid_layer_gets_500_on_getmap(self) -> None:
        exchanges = [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetMap", (500, "text/plain"))]
        self.assertEqual("fail", self._run_valid_wms_negative(exchanges).outcome)

    def test_negative_passes_on_400_404_or_xml_getcapabilities(self) -> None:
        cases = (
            ("wfs_operation", [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetFeature", (400, "application/xml"))]),
            ("wfs_operation", [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetCapabilities", (200, "text/xml"))]),
            ("wms_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetMap", (400, "text/xml"))]),
            ("wms_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetCapabilities", (200, "text/xml"))]),
            ("wmts_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMTS/no-such-layer/default/WebMercatorQuad/0/0/0.png", (404, "application/xml"))]),
            ("wmts_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities", (200, "application/xml"))]),
        )
        for operation_name, exchanges in cases:
            with self.subTest(operation=operation_name, status=exchanges[0].status):
                self.assertEqual("pass", self._run_invalid_negative(operation_name, exchanges).outcome)

    def test_negative_fails_when_data_request_returns_200(self) -> None:
        cases = (
            ("wfs_operation", [_exchange("GET", "http://honua:5000/wfs?REQUEST=GetFeature", (200, "application/gml+xml"))]),
            ("wms_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMS?REQUEST=GetMap", (200, "image/png"))]),
            ("wmts_operation", [_exchange("GET", "http://honua:5000/rest/services/browser_compat/MapServer/WMTS/no-such-layer/default/WebMercatorQuad/0/0/0.png", (200, "image/png"))]),
        )
        for operation_name, exchanges in cases:
            with self.subTest(operation=operation_name):
                self.assertEqual("fail", self._run_invalid_negative(operation_name, exchanges).outcome)
