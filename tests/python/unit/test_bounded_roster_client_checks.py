"""Regression tests for strict 4xx/401 assertions in bounded-roster client lanes."""
import contextlib
import importlib
import sys
import types
import unittest
from pathlib import Path
from unittest import mock
from xml.etree import ElementTree

ROSTER_DIR = Path(__file__).resolve().parents[3] / "certification" / "bounded-roster"
OWS_EXCEPTION_XML = (
    '<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/2.0" version="2.0.0">'
    '<ows:Exception exceptionCode="NoApplicableCode"/>'
    '</ows:ExceptionReport>'
)
HEADER_LABELS = {
    ("X-API-Key", "good"): "api-key",
    ("Authorization", "Bearer good"): "oidc-bearer",
    ("X-API-Key", "wrong"): "wrong-api-key",
    ("Authorization", "Bearer expired"): "expired-bearer",
}
DENIED_LABELS = ("anonymous", "wrong-api-key", "expired-bearer")


class _CheckFailed(AssertionError):
    pass


def _expect(condition, message=""):
    if not condition:
        raise _CheckFailed(message)


def _label_for(headers):
    for pair, label in HEADER_LABELS.items():
        if headers and headers.get(pair[0]) == pair[1]:
            return label
    return "anonymous"


class _RecordingCell:
    def __init__(self, *_args, **_kwargs):
        self.primary_request_url = ""
        self.checks = {}

    @contextlib.contextmanager
    def check(self, facet, name):
        record = types.SimpleNamespace(facet=facet, name=name, outcome="pass", detail="", error=None)
        try:
            yield record
        except Exception as error:  # noqa: BLE001
            record.outcome, record.error = "fail", error
        self.checks[facet] = record

    def write(self):
        pass


class _FakeHttpError(Exception):
    def __init__(self, status_code, content=b""):
        super().__init__(f"HTTP {status_code}")
        self.response = types.SimpleNamespace(status_code=status_code, content=content)


class _FakeServiceException(Exception):
    pass


class _FakeApiError(Exception):
    def __init__(self, message, status_code=None):
        super().__init__(message)
        self.status_code = status_code


def _import_lane_module(lane_subdir, module_name, extra_modules):
    rosterenv = types.ModuleType("rosterenv")
    rosterenv.BASE_URL = "http://honua:5000"
    rosterenv.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv.MAP_LAYER = "browser_compat:Browser_Points"
    rosterenv.MAP_PROTECTED_LAYER = "cert_auth_raster:Authenticated_Browser_Points"
    rosterenv.api_key_headers = lambda: {"X-API-Key": "good"}
    rosterenv.bearer_headers = lambda: {"Authorization": "Bearer good"}
    rosterenv.url = lambda path: "http://honua:5000" + path
    cellkit = types.ModuleType("cellkit")
    cellkit.Cell, cellkit.expect = _RecordingCell, _expect
    lane_dir = str(ROSTER_DIR / "lanes" / lane_subdir)
    with mock.patch.dict(sys.modules, {"cellkit": cellkit, "rosterenv": rosterenv, **extra_modules}):
        sys.modules.pop(module_name, None)
        sys.path.insert(0, lane_dir)
        try:
            return importlib.import_module(module_name)
        finally:
            sys.path.remove(lane_dir)


def _load_maplibre_cells(auth_statuses):
    class _FakeSession:
        def render(self, style, **kwargs):
            url = style["sources"]["r"]["tiles"][0]
            if "/collections/2010/" in url:
                label = _label_for(kwargs.get("headers"))
                painted = 12 if label in ("api-key", "oidc-bearer") else 0
                responses = [
                    {"url": f"http://honua:5000/ogc/maps/collections/2010/map?t={i}", "status": s, "content_type": "image/png"}
                    for i, s in enumerate(auth_statuses[label])
                ]
                return {"probes": {"alpha": {"painted": painted}, "empty": {"painted": 0}}, "responses": responses, "errors": []}
            if "no-such-collection" in url:
                resp = [{"url": "http://honua:5000/ogc/maps/collections/no-such-collection/map", "status": 404, "content_type": "application/problem+json"}]
                return {"probes": {"alpha": {"painted": 0}, "empty": {"painted": 0}}, "responses": resp, "errors": []}
            if kwargs.get("center") == [-123.5, 37.0]:
                return {"probes": {"sea": {"painted": 0}}, "responses": [], "errors": []}
            resp = [{"url": "http://honua:5000/ogc/maps/collections/2000/map?x=1", "status": 200, "content_type": "image/png"}]
            return {"probes": {"alpha": {"painted": 12}, "empty": {"painted": 0}}, "responses": resp, "errors": []}

    browserkit = types.ModuleType("browserkit")
    browserkit.browser = lambda *_args, **_kwargs: contextlib.nullcontext(_FakeSession())
    browserkit.summarize = str
    return _import_lane_module("maplibre", "maplibre_cells", {"browserkit": browserkit})


def _owslib_submodules():
    extras = {}
    for sub, cls_name in (
        ("coverages", "Coverages"),
        ("edr", "EnvironmentalDataRetrieval"),
        ("processes", "Processes"),
        ("records", "Records"),
    ):
        mod = types.ModuleType(f"owslib.ogcapi.{sub}")
        setattr(mod, cls_name, object)
        extras[f"owslib.ogcapi.{sub}"] = mod
    return extras


def _load_owslib_cells():
    owslib_mod = types.ModuleType("owslib")
    owslib_mod.__version__ = "0.36.0"
    ogcapi_mod = types.ModuleType("owslib.ogcapi")
    ogcapi_mod.REQUEST_HEADERS = {}
    util_mod = types.ModuleType("owslib.util")
    util_mod.ServiceException, util_mod.http_get = _FakeServiceException, lambda *_a, **_k: None
    wcs_mod = types.ModuleType("owslib.wcs")
    wcs_mod.WebCoverageService = lambda *_a, **_k: None
    requests_mod = types.ModuleType("requests")
    requests_mod.HTTPError = _FakeHttpError
    pil_mod = types.ModuleType("PIL")
    pil_mod.Image = types.SimpleNamespace(Image=object, open=lambda *_a: None)
    lxml_mod = types.ModuleType("lxml")
    lxml_mod.etree = types.SimpleNamespace(
        fromstring=ElementTree.fromstring,
        QName=lambda el: types.SimpleNamespace(localname=el.tag.split("}", 1)[-1]),
    )
    extras = {
        "owslib": owslib_mod,
        "owslib.ogcapi": ogcapi_mod,
        "owslib.util": util_mod,
        "owslib.wcs": wcs_mod,
        "requests": requests_mod,
        "PIL": pil_mod,
        "lxml": lxml_mod,
        **_owslib_submodules(),
    }
    return _import_lane_module("python", "owslib_cells", extras)


class _FakeSearch:
    def __init__(self, items):
        self._items = items

    def items(self):
        return iter(self._items)

    def pages_as_dicts(self):
        return []

    def matched(self):
        return len(self._items)

    def item_collection(self):
        raise ValueError("limit must be > 0")


def _make_stac_client(config=None):
    cfg = config or {}
    items = [
        types.SimpleNamespace(id=str(i), geometry=None, bbox=None, datetime=None, assets={}, to_dict=lambda: {"type": "Feature"})
        for i in range(10)
    ]

    def _get_collection(cid):
        if cid == "no-such-collection":
            raise cfg.get("unknown_error") or _FakeApiError("not found", status_code=404)
        if cid == "2011" and cfg.get("get_collection_error") is not None:
            raise cfg["get_collection_error"]
        extent = types.SimpleNamespace(spatial=types.SimpleNamespace(bboxes=[[-122.5, 37.7, -122.3, 37.8]]))
        return types.SimpleNamespace(id=cid, extent=extent, license="CC-BY-4.0")

    def _search(*, bbox=None, **_kwargs):
        if bbox is not None and cfg.get("bbox_error") is not None:
            raise cfg["bbox_error"]
        return _FakeSearch(items)

    collections = [types.SimpleNamespace(id=cid) for cid in cfg.get("collections", ["0"])]
    return types.SimpleNamespace(
        id="honua-stac",
        conforms_to=lambda _name: True,
        get_collection=_get_collection,
        get_collections=lambda: collections,
        search=_search,
    )


def _load_pystac_cells(client_factory):
    pystac_mod = types.ModuleType("pystac")
    pystac_mod.__version__ = "1.15.2"
    pystac_mod.Collection = type("Collection", (), {})
    pystac_mod.Item = types.SimpleNamespace(from_dict=lambda payload: payload)
    client_mod = types.ModuleType("pystac_client")
    client_mod.__version__ = "0.9.0"
    client_mod.Client = types.SimpleNamespace(open=client_factory)
    exc_mod = types.ModuleType("pystac_client.exceptions")
    exc_mod.APIError = _FakeApiError
    io_mod = types.ModuleType("pystac_client.stac_api_io")
    io_mod.StacApiIO = lambda: types.SimpleNamespace(read_json=lambda _u: {"stac_version": "1.0.0", "type": "Catalog"})
    return _import_lane_module("python", "pystac_cells", {
        "pystac": pystac_mod,
        "pystac_client": client_mod,
        "pystac_client.exceptions": exc_mod,
        "pystac_client.stac_api_io": io_mod,
    })


class MaplibreMapsAuthTests(unittest.TestCase):
    def _run_auth(self, auth_statuses):
        mod = _load_maplibre_cells(auth_statuses)
        cell = _RecordingCell()
        mod._cell = lambda *_args: cell
        mod.maps_service()
        return cell.checks["auth"]

    def _statuses(self, **overrides):
        base = {"anonymous": [401], "wrong-api-key": [401], "expired-bearer": [401], "api-key": [200], "oidc-bearer": [200]}
        return {**base, **overrides}

    def test_maps_service_auth_passes_when_denied_credentials_return_401(self):
        self.assertEqual("pass", self._run_auth(self._statuses()).outcome)

    def test_maps_service_auth_fails_on_denied_non_401_statuses(self):
        for label in DENIED_LABELS:
            for statuses in ([500], [404], [403], [401, 500], []):
                with self.subTest(label=label, statuses=statuses):
                    self.assertEqual("fail", self._run_auth(self._statuses(**{label: statuses})).outcome)


class OwslibWcsAuthTests(unittest.TestCase):
    def _run_wcs_auth(self, wcs_behavior, status_behavior):
        mod = _load_owslib_cells()
        cell = _RecordingCell()
        mod.WebCoverageService, mod._status_of = wcs_behavior, status_behavior
        mod._wcs_auth(cell)
        return cell.checks["auth"]

    def _http_401(self, _target, headers=None):
        return 401, "application/xml", b""

    def test_wcs_auth_passes_on_http_401_for_all_denied_credentials(self):
        def wcs(_url, version, headers):
            if _label_for(headers) in DENIED_LABELS:
                raise _FakeHttpError(401)
            return object()

        self.assertEqual("pass", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_passes_on_ows_exception_with_http_401(self):
        def wcs(_url, version, headers):
            if _label_for(headers) in DENIED_LABELS:
                raise _FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        self.assertEqual("pass", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_when_denied_credential_gets_http_500(self):
        for bad_label in DENIED_LABELS:
            with self.subTest(label=bad_label):
                def wcs(_url, version, headers, _bad=bad_label):
                    label = _label_for(headers)
                    if label == _bad:
                        raise _FakeHttpError(500)
                    if label in DENIED_LABELS:
                        raise _FakeHttpError(401)
                    return object()

                self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_on_non_http_exception_for_denied_credential(self):
        def wcs(_url, version, headers):
            label = _label_for(headers)
            if label == "wrong-api-key":
                raise ConnectionError("connection reset")
            if label in DENIED_LABELS:
                raise _FakeHttpError(401)
            return object()

        self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_when_getcapabilities_probe_returns_500(self):
        def wcs(_url, version, headers):
            if _label_for(headers) in DENIED_LABELS:
                raise _FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        status_of = lambda _t, headers=None: (500 if _label_for(headers) == "expired-bearer" else 401, "application/xml", b"")
        self.assertEqual("fail", self._run_wcs_auth(wcs, status_of).outcome)

    def test_wcs_auth_fails_on_malformed_service_exception_xml(self):
        def wcs(_url, version, headers):
            label = _label_for(headers)
            if label == "wrong-api-key":
                raise _FakeServiceException("<html>500 Internal Server Error</html>")
            if label in DENIED_LABELS:
                raise _FakeHttpError(401)
            return object()

        self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)


class OwslibWcsNegativeTests(unittest.TestCase):
    def _run_wcs_negative(self, get_coverage):
        mod = _load_owslib_cells()
        cell = _RecordingCell()
        mod.WebCoverageService = lambda *_a, **_k: types.SimpleNamespace(getCoverage=get_coverage)
        mod._wcs_negative(cell)
        return cell.checks["negative"]

    def test_wcs_negative_passes_on_4xx_ows_exception(self):
        def get_coverage(**_kwargs):
            raise _FakeHttpError(400, OWS_EXCEPTION_XML.encode())

        self.assertEqual("pass", self._run_wcs_negative(get_coverage).outcome)

    def test_wcs_negative_fails_on_5xx_or_non_4xx_ows_exception(self):
        for status in (500, 503, 200):
            with self.subTest(status=status):
                def get_coverage(_status=status, **_kwargs):
                    raise _FakeHttpError(_status, OWS_EXCEPTION_XML.encode())

                self.assertEqual("fail", self._run_wcs_negative(get_coverage).outcome)


class OwslibCoveragesAuthTests(unittest.TestCase):
    def _run_coverages_auth(self, admitted_status):
        mod = _load_owslib_cells()
        cell = _RecordingCell()
        mod.Cell = lambda *_args, **_kwargs: cell
        mod.Image = types.SimpleNamespace(open=lambda *_a: types.SimpleNamespace(
            load=lambda: None, size=(64, 64), getdata=lambda: [180], format="TIFF"))
        mod._ogcapi = self._make_ogcapi(admitted_status)
        mod._status_of = lambda *_a, **_k: (400, "application/problem+json", b"{}")
        mod.coverages()
        return cell.checks["auth"]

    def test_coverages_auth_allows_200_and_404_for_admitted_credentials(self):
        for status in (200, 404):
            with self.subTest(status=status):
                self.assertEqual("pass", self._run_coverages_auth(status).outcome)

    def test_coverages_auth_fails_on_500_for_admitted_credentials(self):
        self.assertEqual("fail", self._run_coverages_auth(500).outcome)

    def _make_ogcapi(self, admitted_status):
        def fake_ogcapi(_cls, _endpoint, headers=None):
            label = _label_for(headers)

            def _collection(_cid):
                if label in DENIED_LABELS:
                    raise RuntimeError('{"status": 401, "title": "Unauthorized"}')
                if admitted_status != 200:
                    raise RuntimeError(f'{{"status": {admitted_status}, "title": "Status"}}')
                return {"id": "2010"}

            return types.SimpleNamespace(collection=_collection)

        return fake_ogcapi


class PystacChecksTests(unittest.TestCase):
    def _run_stac(self, client_factory):
        mod = _load_pystac_cells(client_factory)
        cell = _RecordingCell()
        mod.Cell = lambda *_args, **_kwargs: cell
        mod.stac()
        return cell.checks

    def _default_factory(self, **overrides):
        def factory(_endpoint, headers=None):
            label = _label_for(headers)
            if label in overrides:
                value = overrides[label]
                if isinstance(value, Exception):
                    raise value
                return value
            if label in ("wrong-api-key", "expired-bearer"):
                raise _FakeApiError("Unauthorized", status_code=401)
            if label in ("api-key", "oidc-bearer"):
                return _make_stac_client({"collections": ["0", "2011"]})
            return _make_stac_client({
                "unknown_error": overrides.get("unknown_error"),
                "bbox_error": overrides.get("bbox_error", _FakeApiError("Bad bbox", status_code=400)),
                "collections": ["0"],
                "get_collection_error": _FakeApiError("Unauthorized", status_code=401),
            })

        return factory

    def test_negative_passes_on_404_and_400(self):
        self.assertEqual("pass", self._run_stac(self._default_factory())["negative"].outcome)

    def test_negative_fails_when_latitude_out_of_range_returns_500_or_missing_status(self):
        for error in (_FakeApiError("Server error", status_code=500), _FakeApiError("Server error", status_code=None)):
            with self.subTest(status=error.status_code):
                self.assertEqual("fail", self._run_stac(self._default_factory(bbox_error=error))["negative"].outcome)

    def test_negative_fails_when_unknown_collection_returns_500_or_string_404(self):
        for error in (_FakeApiError("upstream 404 failed", status_code=500), _FakeApiError("error mentioning 404")):
            with self.subTest(status=error.status_code):
                self.assertEqual("fail", self._run_stac(self._default_factory(unknown_error=error))["negative"].outcome)

    def test_auth_passes_for_expected_denied_statuses(self):
        for anon_status in (401, 403, 404):
            with self.subTest(anon_status=anon_status):
                anon_client = _make_stac_client({
                    "bbox_error": _FakeApiError("Bad bbox", status_code=400),
                    "collections": ["0"],
                    "get_collection_error": _FakeApiError("denied", status_code=anon_status),
                })
                self.assertEqual("pass", self._run_stac(self._default_factory(anonymous=anon_client))["auth"].outcome)

    def test_auth_fails_when_denied_credentials_return_500_or_wrong_status(self):
        cases = (
            {"anonymous": _FakeApiError("boom", status_code=500)},
            {"wrong-api-key": _FakeApiError("boom", status_code=500)},
            {"expired-bearer": _FakeApiError("boom", status_code=500)},
            {"wrong-api-key": _FakeApiError("unknown", status_code=None)},
            {"wrong-api-key": _make_stac_client({"collections": ["0"], "get_collection_error": _FakeApiError("forbidden", status_code=403)})},
            {"anonymous": _make_stac_client({"bbox_error": _FakeApiError("Bad bbox", status_code=400), "collections": ["0", "2011"], "get_collection_error": _FakeApiError("denied", status_code=401)})},
        )
        for overrides in cases:
            with self.subTest(overrides=list(overrides.keys())):
                self.assertEqual("fail", self._run_stac(self._default_factory(**overrides))["auth"].outcome)


if __name__ == "__main__":
    unittest.main()
