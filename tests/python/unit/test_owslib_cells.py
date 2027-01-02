import sys
import types
import unittest
from xml.etree import ElementTree

try:
    from bounded_roster_fakes import (
        DENIED_LABELS,
        OWS_EXCEPTION_XML,
        FakeHttpError,
        FakeServiceException,
        RecordingCell,
        import_lane_module,
        label_for,
    )
except ImportError:
    from .bounded_roster_fakes import (
        DENIED_LABELS,
        OWS_EXCEPTION_XML,
        FakeHttpError,
        FakeServiceException,
        RecordingCell,
        import_lane_module,
        label_for,
    )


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
    util_mod.ServiceException, util_mod.http_get = FakeServiceException, lambda *_a, **_k: None
    wcs_mod = types.ModuleType("owslib.wcs")
    wcs_mod.WebCoverageService = lambda *_a, **_k: None
    requests_mod = types.ModuleType("requests")
    requests_mod.HTTPError = FakeHttpError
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
    return import_lane_module("python", "owslib_cells", extras)


class OwslibWcsAuthTests(unittest.TestCase):
    def _run_wcs_auth(self, wcs_behavior, status_behavior):
        mod = _load_owslib_cells()
        cell = RecordingCell()
        mod.WebCoverageService, mod._status_of = wcs_behavior, status_behavior
        mod._wcs_auth(cell)
        return cell.checks["auth"]

    def _http_401(self, _target, headers=None):
        return 401, "application/xml", b""

    def test_wcs_auth_passes_on_http_401_for_all_denied_credentials(self):
        def wcs(_url, version, headers):
            if label_for(headers) in DENIED_LABELS:
                raise FakeHttpError(401)
            return object()

        self.assertEqual("pass", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_passes_on_ows_exception_with_http_401(self):
        def wcs(_url, version, headers):
            if label_for(headers) in DENIED_LABELS:
                raise FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        self.assertEqual("pass", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_when_denied_credential_gets_http_500(self):
        for bad_label in DENIED_LABELS:
            with self.subTest(label=bad_label):
                def wcs(_url, version, headers, _bad=bad_label):
                    label = label_for(headers)
                    if label == _bad:
                        raise FakeHttpError(500)
                    if label in DENIED_LABELS:
                        raise FakeHttpError(401)
                    return object()

                self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_on_non_http_exception_for_denied_credential(self):
        def wcs(_url, version, headers):
            label = label_for(headers)
            if label == "wrong-api-key":
                raise ConnectionError("connection reset")
            if label in DENIED_LABELS:
                raise FakeHttpError(401)
            return object()

        self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)

    def test_wcs_auth_fails_when_getcapabilities_probe_returns_500(self):
        def wcs(_url, version, headers):
            if label_for(headers) in DENIED_LABELS:
                raise FakeServiceException(OWS_EXCEPTION_XML)
            return object()

        status_of = lambda _t, headers=None: (500 if label_for(headers) == "expired-bearer" else 401, "application/xml", b"")
        self.assertEqual("fail", self._run_wcs_auth(wcs, status_of).outcome)

    def test_wcs_auth_fails_on_malformed_service_exception_xml(self):
        def wcs(_url, version, headers):
            label = label_for(headers)
            if label == "wrong-api-key":
                raise FakeServiceException("<html>500 Internal Server Error</html>")
            if label in DENIED_LABELS:
                raise FakeHttpError(401)
            return object()

        self.assertEqual("fail", self._run_wcs_auth(wcs, self._http_401).outcome)


class OwslibWcsNegativeTests(unittest.TestCase):
    def _run_wcs_negative(self, get_coverage):
        mod = _load_owslib_cells()
        cell = RecordingCell()
        mod.WebCoverageService = lambda *_a, **_k: types.SimpleNamespace(getCoverage=get_coverage)
        mod._wcs_negative(cell)
        return cell.checks["negative"]

    def test_wcs_negative_passes_on_4xx_ows_exception(self):
        def get_coverage(**_kwargs):
            raise FakeHttpError(400, OWS_EXCEPTION_XML.encode())

        self.assertEqual("pass", self._run_wcs_negative(get_coverage).outcome)

    def test_wcs_negative_fails_on_5xx_or_non_4xx_ows_exception(self):
        for status in (500, 503, 200):
            with self.subTest(status=status):
                def get_coverage(_status=status, **_kwargs):
                    raise FakeHttpError(_status, OWS_EXCEPTION_XML.encode())

                self.assertEqual("fail", self._run_wcs_negative(get_coverage).outcome)


class OwslibCoveragesAuthTests(unittest.TestCase):
    def _make_ogcapi(self, admitted_status):
        def fake_ogcapi(_cls, _endpoint, headers=None):
            label = label_for(headers)

            def _collection(_cid):
                if label in DENIED_LABELS:
                    raise RuntimeError('{"status": 401, "title": "Unauthorized"}')
                if admitted_status != 200:
                    raise RuntimeError(f'{{"status": {admitted_status}, "title": "Status"}}')
                return {"id": "2010"}

            return types.SimpleNamespace(collection=_collection)

        return fake_ogcapi

    def _run_coverages_auth(self, admitted_status):
        mod = _load_owslib_cells()
        cell = RecordingCell()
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


if __name__ == "__main__":
    unittest.main()
