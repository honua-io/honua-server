"""Regression tests for strict 4xx/401 assertions in bounded-roster client lanes."""
import contextlib
import importlib
import sys
import types
import unittest
from pathlib import Path
from unittest import mock
from xml.etree import ElementTree

REPO_ROOT = Path(__file__).resolve().parents[3]
ROSTER_DIR = REPO_ROOT / "certification" / "bounded-roster"

OWS_EXCEPTION_XML = (
    '<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/2.0" version="2.0.0">'
    '<ows:Exception exceptionCode="NoApplicableCode"/>'
    '</ows:ExceptionReport>'
)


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
    def __init__(self, *_args, **_kwargs):
        self.primary_request_url = ""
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


def _rosterenv_module():
    mod = types.ModuleType("rosterenv")
    mod.BASE_URL = "http://honua:5000"
    mod.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    mod.WRONG_API_KEY = {"X-API-Key": "wrong"}
    mod.MAP_LAYER = "browser_compat:Browser_Points"
    mod.MAP_PROTECTED_LAYER = "cert_auth_raster:Authenticated_Browser_Points"
    mod.api_key_headers = lambda: {"X-API-Key": "good"}
    mod.bearer_headers = lambda: {"Authorization": "Bearer good"}
    mod.url = lambda path: "http://honua:5000" + path
    return mod


def _cellkit_module():
    mod = types.ModuleType("cellkit")
    mod.Cell = _RecordingCell
    mod.expect = _expect
    return mod


def _import_lane_module(lane_subdir, module_name, extra_modules):
    lane_dir = str(ROSTER_DIR / "lanes" / lane_subdir)
    modules = {
        "cellkit": _cellkit_module(),
        "rosterenv": _rosterenv_module(),
        **extra_modules,
    }
    with mock.patch.dict(sys.modules, modules):
        sys.modules.pop(module_name, None)
        sys.path.insert(0, lane_dir)
        try:
            return importlib.import_module(module_name)
        finally:
            sys.path.remove(lane_dir)


def _load_maplibre_cells(auth_statuses):
    class _FakeSession:
        def render(self, style, *, center, zoom, headers=None, probes=None, **_kwargs):
            url = style["sources"]["r"]["tiles"][0]
            if "/collections/2010/" in url:
                if headers == {"X-API-Key": "good"}:
                    label = "api-key"
                elif headers == {"Authorization": "Bearer good"}:
                    label = "oidc-bearer"
                elif headers == {"X-API-Key": "wrong"}:
                    label = "wrong-api-key"
                elif headers == {"Authorization": "Bearer expired"}:
                    label = "expired-bearer"
                else:
                    label = "anonymous"
                statuses = auth_statuses[label]
                painted = 12 if label in ("api-key", "oidc-bearer") else 0
                responses = [
                    {"url": f"http://honua:5000/ogc/maps/collections/2010/map?tile={idx}", "status": status, "content_type": "image/png"}
                    for idx, status in enumerate(statuses)
                ]
                return {"probes": {"alpha": {"painted": painted}, "empty": {"painted": 0}}, "responses": responses, "errors": []}
            if "no-such-collection" in url:
                return {
                    "probes": {"alpha": {"painted": 0}, "empty": {"painted": 0}},
                    "responses": [{"url": "http://honua:5000/ogc/maps/collections/no-such-collection/map", "status": 404, "content_type": "application/problem+json"}],
                    "errors": [],
                }
            if center == [-123.5, 37.0]:
                return {"probes": {"sea": {"painted": 0}}, "responses": [], "errors": []}
            return {
                "probes": {"alpha": {"painted": 12}, "empty": {"painted": 0}},
                "responses": [{"url": "http://honua:5000/ogc/maps/collections/2000/map?x=1", "status": 200, "content_type": "image/png"}],
                "errors": [],
            }

    browserkit = types.ModuleType("browserkit")
    browserkit.browser = lambda *_args, **_kwargs: contextlib.nullcontext(_FakeSession())
    browserkit.summarize = lambda outcome: str(outcome)
    return _import_lane_module("maplibre", "maplibre_cells", {"browserkit": browserkit})


def _load_owslib_cells():
    owslib_mod = types.ModuleType("owslib")
    owslib_mod.__version__ = "0.36.0"
    ogcapi_mod = types.ModuleType("owslib.ogcapi")
    ogcapi_mod.REQUEST_HEADERS = {}
    util_mod = types.ModuleType("owslib.util")
    util_mod.ServiceException = _FakeServiceException
    util_mod.http_get = lambda *_args, **_kwargs: None
    wcs_mod = types.ModuleType("owslib.wcs")
    wcs_mod.WebCoverageService = lambda *_args, **_kwargs: None
    requests_mod = types.ModuleType("requests")
    requests_mod.HTTPError = _FakeHttpError
    pil_mod = types.ModuleType("PIL")
    pil_mod.Image = types.SimpleNamespace(Image=object, open=lambda *_args: None)

    class _FakeEtree:
        @staticmethod
        def fromstring(payload):
            return ElementTree.fromstring(payload)

        @staticmethod
        def QName(element):
            tag = element.tag
            local = tag.split("}", 1)[1] if "}" in tag else tag
            return types.SimpleNamespace(localname=local)

    lxml_mod = types.ModuleType("lxml")
    lxml_mod.etree = _FakeEtree

    extras = {
        "owslib": owslib_mod,
        "owslib.ogcapi": ogcapi_mod,
        "owslib.ogcapi.coverages": types.ModuleType("owslib.ogcapi.coverages"),
        "owslib.ogcapi.edr": types.ModuleType("owslib.ogcapi.edr"),
        "owslib.ogcapi.processes": types.ModuleType("owslib.ogcapi.processes"),
        "owslib.ogcapi.records": types.ModuleType("owslib.ogcapi.records"),
        "owslib.util": util_mod,
        "owslib.wcs": wcs_mod,
        "requests": requests_mod,
        "PIL": pil_mod,
        "lxml": lxml_mod,
    }
    extras["owslib.ogcapi.coverages"].Coverages = object
    extras["owslib.ogcapi.edr"].EnvironmentalDataRetrieval = object
    extras["owslib.ogcapi.processes"].Processes = object
    extras["owslib.ogcapi.records"].Records = object
    return _import_lane_module("python", "owslib_cells", extras)


def _load_pystac_cells(client_factory):
    pystac_mod = types.ModuleType("pystac")
    pystac_mod.__version__ = "1.15.2"
    pystac_mod.Collection = type("Collection", (), {})
    pystac_mod.Item = types.SimpleNamespace(from_dict=lambda payload: payload)

    pystac_client_mod = types.ModuleType("pystac_client")
    pystac_client_mod.__version__ = "0.9.0"
    pystac_client_mod.Client = types.SimpleNamespace(open=client_factory)

    exceptions_mod = types.ModuleType("pystac_client.exceptions")
    exceptions_mod.APIError = _FakeApiError

    io_mod = types.ModuleType("pystac_client.stac_api_io")
    io_mod.StacApiIO = lambda: types.SimpleNamespace(read_json=lambda _url: {"stac_version": "1.0.0", "type": "Catalog"})

    return _import_lane_module(
        "python",
        "pystac_cells",
        {
            "pystac": pystac_mod,
            "pystac_client": pystac_client_mod,
            "pystac_client.exceptions": exceptions_mod,
            "pystac_client.stac_api_io": io_mod,
        },
    )


def _make_stac_client(*, unknown_error=None, bbox_error=None, collections=None, get_collection_error=None):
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

    def _get_collection(collection_id):
        if collection_id == "no-such-collection":
            raise unknown_error or _FakeApiError("not found", status_code=404)
        if collection_id == "2011" and get_collection_error is not None:
            raise get_collection_error
        return types.SimpleNamespace(
            id=collection_id,
            extent=types.SimpleNamespace(spatial=types.SimpleNamespace(bboxes=[[-122.5, 37.7, -122.3, 37.8]])),
            license="CC-BY-4.0",
        )

    def _search(*, bbox=None, **_kwargs):
        if bbox is not None and bbox_error is not None:
            raise bbox_error
        items = [types.SimpleNamespace(id=str(i), geometry=None, bbox=None, datetime=None, assets={}, to_dict=lambda: {"type": "Feature"}) for i in range(10)]
        return _FakeSearch(items)

    return types.SimpleNamespace(
        id="honua-stac",
        conforms_to=lambda _name: True,
        get_collection=_get_collection,
        get_collections=lambda: [types.SimpleNamespace(id=cid) for cid in (collections or ["0"])],
        search=_search,
    )


class MaplibreMapsAuthTests(unittest.TestCase):
    def _run_auth(self, auth_statuses):
        mod = _load_maplibre_cells(auth_statuses)
        cell = _RecordingCell()
        mod._cell = lambda *_args: cell
        mod.maps_service()
        return cell.checks["auth"]

    def _statuses(self, **overrides):
        base = {
            "anonymous": [401],
            "wrong-api-key": [401],
            "expired-bearer": [401],
            "api-key": [200],
            "oidc-bearer": [200],
        }
        base.update(overrides)
        return base

    def test_maps_service_auth_passes_when_denied_credentials_return_401(self):
        self.assertEqual("pass", self._run_auth(self._statuses()).outcome)

    def test_maps_service_auth_fails_on_denied_non_401_statuses(self):
        for label in ("anonymous", "wrong-api-key", "expired-bearer"):
            for statuses in ([500], [404], [403], [401, 500], []):
                with self.subTest(label=label, statuses=statuses):
                    check = self._run_auth(self._statuses(**{label: statuses}))
                    self.assertEqual("fail", check.outcome)


class OwslibWcsAuthTests(unittest.TestCase):
    def _run_wcs_auth(self, wcs_behavior, status_behavior):
        mod = _load_owslib_cells()
        cell = _RecordingCell()
        mod.WebCoverageService = wcs_behavior
        mod._status_of = status_behavior
        mod._wcs_auth(cell)
        return cell.checks["auth"]

    def _label_for(self, headers):
        if headers == {"X-API-Key": "good"}:
            return "api-key"
        if headers == {"Authorization": "Bearer good"}:
            return "oidc-bearer"
        if headers == {"X-API-Key": "wrong"}:
            return "wrong-api-key"
        if headers == {"Authorization": "Bearer expired"}:
            return "expired-bearer"
        return "anonymous"

    def test_wcs_auth_passes_on_http_401_for_all_denied_credentials(self):
        def wcs(_url, version, headers):
            label = self._label_for(headers)
            if label in ("anonymous", "wrong-api-key", "expired-bearer"):
                raise _FakeHttpError(401)
            return object()

        check = self._run_wcs_auth(wcs, lambda _target, headers=None: (401, "application/xml", b""))
        self.assertEqual("pass", check.outcome)

    def test_wcs_auth_passes_on_ows_exception_with_http_401(self):
        def wcs(_url, version, headers):
            label = self._label_for(headers)
            if label in ("anonymous", "wrong-api-key", "expired-bearer"):
                raise _FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        check = self._run_wcs_auth(wcs, lambda _target, headers=None: (401, "application/xml", OWS_EXCEPTION_XML.encode()))
        self.assertEqual("pass", check.outcome)

    def test_wcs_auth_fails_when_denied_credential_gets_http_500(self):
        for bad_label in ("anonymous", "wrong-api-key", "expired-bearer"):
            with self.subTest(label=bad_label):
                def wcs(_url, version, headers, _bad=bad_label):
                    label = self._label_for(headers)
                    if label == _bad:
                        raise _FakeHttpError(500)
                    if label in ("anonymous", "wrong-api-key", "expired-bearer"):
                        raise _FakeHttpError(401)
                    return object()

                check = self._run_wcs_auth(wcs, lambda _target, headers=None: (401, "application/xml", b""))
                self.assertEqual("fail", check.outcome)

    def test_wcs_auth_fails_on_non_http_exception_for_denied_credential(self):
        def wcs(_url, version, headers):
            label = self._label_for(headers)
            if label == "wrong-api-key":
                raise ConnectionError("connection reset")
            if label in ("anonymous", "expired-bearer"):
                raise _FakeHttpError(401)
            return object()

        check = self._run_wcs_auth(wcs, lambda _target, headers=None: (401, "application/xml", b""))
        self.assertEqual("fail", check.outcome)

    def test_wcs_auth_fails_when_getcapabilities_probe_returns_500_for_denied_credential(self):
        def wcs(_url, version, headers):
            label = self._label_for(headers)
            if label in ("anonymous", "wrong-api-key", "expired-bearer"):
                raise _FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        def status_of(_target, headers=None):
            label = self._label_for(headers or {})
            return (500 if label == "expired-bearer" else 401), "application/xml", b""

        check = self._run_wcs_auth(wcs, status_of)
        self.assertEqual("fail", check.outcome)

    def test_wcs_auth_fails_on_malformed_service_exception_xml(self):
        def wcs(_url, version, headers):
            label = self._label_for(headers)
            if label == "wrong-api-key":
                raise _FakeServiceException("<html>500 Internal Server Error</html>")
            if label in ("anonymous", "expired-bearer"):
                raise _FakeHttpError(401)
            return object()

        check = self._run_wcs_auth(wcs, lambda _target, headers=None: (401, "application/xml", b""))
        self.assertEqual("fail", check.outcome)


class PystacChecksTests(unittest.TestCase):
    def _run_stac(self, client_factory):
        mod = _load_pystac_cells(client_factory)
        cell = _RecordingCell()
        mod._cell = lambda *_args: cell
        mod.Cell = lambda *_args, **_kwargs: cell
        mod.stac()
        return cell.checks

    def _default_factory(self, **overrides):
        def factory(_endpoint, headers=None):
            if headers == {"X-API-Key": "good"}:
                label = "api-key"
            elif headers == {"Authorization": "Bearer good"}:
                label = "oidc-bearer"
            elif headers == {"X-API-Key": "wrong"}:
                label = "wrong-api-key"
            elif headers == {"Authorization": "Bearer expired"}:
                label = "expired-bearer"
            else:
                label = "anonymous"

            if label in overrides:
                value = overrides[label]
                if isinstance(value, Exception):
                    raise value
                return value

            if label in ("wrong-api-key", "expired-bearer"):
                raise _FakeApiError("Unauthorized", status_code=401)
            if label in ("api-key", "oidc-bearer"):
                return _make_stac_client(collections=["0", "2011"])
            return _make_stac_client(
                unknown_error=overrides.get("unknown_error"),
                bbox_error=overrides.get("bbox_error", _FakeApiError("Bad bbox", status_code=400)),
                collections=["0"],
                get_collection_error=_FakeApiError("Unauthorized", status_code=401),
            )

        return factory

    def test_negative_passes_on_404_and_400(self):
        checks = self._run_stac(self._default_factory())
        self.assertEqual("pass", checks["negative"].outcome)

    def test_negative_fails_when_latitude_out_of_range_returns_500_or_missing_status(self):
        for error in (_FakeApiError("Server error", status_code=500), _FakeApiError("Server error", status_code=None)):
            with self.subTest(status=error.status_code):
                checks = self._run_stac(self._default_factory(bbox_error=error))
                self.assertEqual("fail", checks["negative"].outcome)

    def test_negative_fails_when_unknown_collection_returns_500_or_string_404(self):
        for error in (
            _FakeApiError("upstream 404 failed", status_code=500),
            _FakeApiError("error mentioning 404", status_code=None),
        ):
            with self.subTest(status=error.status_code):
                checks = self._run_stac(self._default_factory(unknown_error=error))
                self.assertEqual("fail", checks["negative"].outcome)

    def test_auth_passes_for_expected_denied_statuses(self):
        for anon_status in (401, 403, 404):
            with self.subTest(anon_status=anon_status):
                anon_client = _make_stac_client(
                    bbox_error=_FakeApiError("Bad bbox", status_code=400),
                    collections=["0"],
                    get_collection_error=_FakeApiError("denied", status_code=anon_status),
                )
                checks = self._run_stac(self._default_factory(anonymous=anon_client))
                self.assertEqual("pass", checks["auth"].outcome)

    def test_auth_fails_when_denied_credentials_return_500_or_wrong_status(self):
        cases = (
            {"anonymous": _FakeApiError("boom", status_code=500)},
            {"wrong-api-key": _FakeApiError("boom", status_code=500)},
            {"expired-bearer": _FakeApiError("boom", status_code=500)},
            {"wrong-api-key": _FakeApiError("unknown", status_code=None)},
            {
                "wrong-api-key": _make_stac_client(
                    collections=["0"],
                    get_collection_error=_FakeApiError("forbidden", status_code=403),
                )
            },
            {
                "anonymous": _make_stac_client(
                    bbox_error=_FakeApiError("Bad bbox", status_code=400),
                    collections=["0", "2011"],
                    get_collection_error=_FakeApiError("unauthorized", status_code=401),
                )
            },
        )
        for overrides in cases:
            with self.subTest(overrides=list(overrides.keys())):
                checks = self._run_stac(self._default_factory(**overrides))
                self.assertEqual("fail", checks["auth"].outcome)


if __name__ == "__main__":
    unittest.main()
