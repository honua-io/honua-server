# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib.util
import json
import os
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[3]
STUB_DIR = ROOT / "docker" / "client-compat" / "geoservices-rest-stub"
SIX_CHECKS = (
    "CERT-DISC-02",
    "CERT-QFLT-01",
    "CERT-QFLT-02",
    "CERT-PAGE-01",
    "CERT-PAGE-02",
    "CERT-GEOM-02",
)
GEOSERVICES_ERROR = {"error": {"code": 400, "message": "Invalid query"}}


class _FakeHTTPError(Exception):
    pass


class _FakeHTTPStatusError(_FakeHTTPError):
    def __init__(self, response: _FakeResponse) -> None:
        super().__init__(f"HTTP {response.status_code}")
        self.response = response


class _FakeRequestError(_FakeHTTPError):
    pass


class _FakeResponse:
    def __init__(self, status_code: int, body: object) -> None:
        self.status_code = status_code
        self._body = body
        self.headers: dict[str, str] = {}
        self.text = body if isinstance(body, str) else json.dumps(body)

    def json(self) -> object:
        if isinstance(self._body, str):
            return json.loads(self._body)
        return self._body

    def raise_for_status(self) -> _FakeResponse:
        if self.status_code >= 400:
            raise _FakeHTTPStatusError(self)
        return self


class _FakeClient:
    def __init__(self, handler) -> None:
        self._handler = handler

    def __enter__(self) -> _FakeClient:
        return self

    def __exit__(self, exc_type, exc, tb) -> bool:
        return False

    def get(self, url: str, params: dict[str, str] | None = None) -> _FakeResponse:
        return self._handler("GET", url, params or {})

    def post(self, url: str, data: dict[str, str] | None = None) -> _FakeResponse:
        return self._handler("POST", url, data or {})


def _make_fake_httpx(handler) -> types.ModuleType:
    module = types.ModuleType("httpx")
    module.HTTPError = _FakeHTTPError
    module.HTTPStatusError = _FakeHTTPStatusError
    module.RequestError = _FakeRequestError
    module.Client = lambda **_kwargs: _FakeClient(handler)
    return module


def _healthy_response(method: str, url: str, params: dict[str, str]) -> _FakeResponse:
    if url == "/healthz/live":
        return _FakeResponse(200, "ok")
    if url == "/rest/services?f=json":
        return _FakeResponse(200, {"services": [{"name": "browser_compat", "type": "FeatureServer"}]})
    if url in (
        "/rest/services/browser_compat/FeatureServer?f=json",
        "/rest/services/browser_compat/MapServer?f=json",
    ):
        return _FakeResponse(200, {"layers": [{"id": 2000, "name": "Browser Points"}]})
    if url in (
        "/rest/services/browser_compat/FeatureServer/2000?f=json",
        "/rest/services/browser_compat/MapServer/2000?f=json",
    ):
        return _FakeResponse(
            200,
            {"fields": [{"name": "objectid", "type": "esriFieldTypeOID"}], "geometryType": "esriGeometryPoint"},
        )
    if url.endswith("/99999?f=json"):
        return _FakeResponse(200, {"error": {"code": 404, "message": "Layer not found"}})
    if url.endswith("/2000/query"):
        return _healthy_query_response(params)
    return _FakeResponse(404, {"error": {"code": 404, "message": "Not found"}})


def _healthy_query_response(params: dict[str, str]) -> _FakeResponse:
    if params.get("where") == "this is not a where clause":
        return _FakeResponse(200, {"error": {"code": 400, "message": "Invalid where clause"}})
    if params.get("returnCountOnly") == "true":
        return _FakeResponse(200, {"count": 3})
    if params.get("f") == "geojson":
        return _FakeResponse(
            200,
            {
                "type": "FeatureCollection",
                "features": [
                    {
                        "type": "Feature",
                        "geometry": {"type": "Point", "coordinates": [-122.4194, 37.7749]},
                        "properties": {"objectid": 1},
                    }
                ],
            },
        )
    oid = 2 if params.get("resultOffset") == "1" else 1
    return _FakeResponse(
        200,
        {"features": [{"attributes": {"objectid": oid}, "geometry": {"x": -122.4194, "y": 37.7749}}]},
    )


def _match_check_request(target: tuple[str, str], url: str, params: dict[str, str]) -> bool:
    service_type, check_id = target
    service_url = f"/rest/services/browser_compat/{service_type}?f=json"
    query_url = f"/rest/services/browser_compat/{service_type}/2000/query"
    if check_id == "CERT-DISC-02":
        return url == service_url
    if url != query_url:
        return False
    if check_id == "CERT-QFLT-01":
        return params.get("returnCountOnly") == "true" and "geometry" not in params
    if check_id == "CERT-QFLT-02":
        return params.get("returnCountOnly") == "true" and "geometry" in params
    if check_id == "CERT-PAGE-01":
        return params.get("f") == "json" and params.get("resultRecordCount") == "1" and "resultOffset" not in params
    if check_id == "CERT-PAGE-02":
        return params.get("f") == "json" and params.get("resultOffset") == "1"
    if check_id == "CERT-GEOM-02":
        return params.get("f") == "geojson"
    return False


def _override_check_response(target: tuple[str, str], body: object):
    def handler(method: str, url: str, params: dict[str, str]) -> _FakeResponse:
        if _match_check_request(target, url, params):
            return _FakeResponse(200, body)
        return _healthy_response(method, url, params)

    return handler


def _run_stub(handler) -> dict[str, dict[str, dict]]:
    with tempfile.TemporaryDirectory() as tmp_dir:
        env = {
            "HONUA_BASE_URL": "http://honua.test",
            "GEOSERVICES_STUB_SERVICE_NAME": "browser_compat",
            "GEOSERVICES_STUB_LAYER_ID": "2000",
            "GEOSERVICES_STUB_OUTPUT_DIR": tmp_dir,
            "CERT_RUN_ID": "unit-test",
        }
        fake_httpx = _make_fake_httpx(handler)
        spec = importlib.util.spec_from_file_location("stub_runner_under_test", STUB_DIR / "stub_runner.py")
        assert spec and spec.loader
        module = importlib.util.module_from_spec(spec)
        with (
            mock.patch.dict(os.environ, env, clear=False),
            mock.patch.dict(sys.modules, {"httpx": fake_httpx}),
            mock.patch.object(sys, "path", [str(STUB_DIR), *sys.path]),
        ):
            spec.loader.exec_module(module)
            with (
                mock.patch.object(module, "_exercise_portal", return_value={cid: module._new_result(cid, "skip") for cid in module.PORTAL_IDS}),
                mock.patch.object(module, "_exercise_additional_surfaces", return_value=True),
            ):
                module.run()

        envelopes: dict[str, dict[str, dict]] = {}
        for protocol in ("featureserver", "mapserver"):
            path = Path(tmp_dir) / f"unit-test-geoservices-rest-stub-{protocol}.cert.json"
            data = json.loads(path.read_text(encoding="utf-8"))
            envelopes[protocol] = {row["test_case_id"]: row for row in data["results"]}
        return envelopes


class ClientCompatStubRunnerTests(unittest.TestCase):
    def test_http_200_error_envelope_fails_all_six_checks_for_featureserver_and_mapserver(self) -> None:
        for service_type, protocol in (("FeatureServer", "featureserver"), ("MapServer", "mapserver")):
            for check_id in SIX_CHECKS:
                with self.subTest(protocol=protocol, check_id=check_id):
                    envelopes = _run_stub(_override_check_response((service_type, check_id), GEOSERVICES_ERROR))
                    self.assertEqual(envelopes[protocol][check_id]["status"], "fail")
                    if check_id == "CERT-GEOM-02":
                        self.assertEqual(envelopes[protocol]["CERT-GEOM-01"]["status"], "fail")

    def test_http_200_error_envelope_fails_service_directory_discovery(self) -> None:
        def handler(method: str, url: str, params: dict[str, str]) -> _FakeResponse:
            if url == "/rest/services?f=json":
                return _FakeResponse(200, GEOSERVICES_ERROR)
            return _healthy_response(method, url, params)

        envelopes = _run_stub(handler)
        self.assertEqual(envelopes["featureserver"]["CERT-DISC-01"]["status"], "fail")
        self.assertEqual(envelopes["mapserver"]["CERT-DISC-01"]["status"], "fail")

    def test_missing_or_malformed_payload_fields_fail_checks(self) -> None:
        cases = (
            ("CERT-DISC-02", {"serviceDescription": "missing layers"}),
            ("CERT-QFLT-01", {"count": "not-an-int"}),
            ("CERT-QFLT-02", {"count": True}),
            ("CERT-PAGE-01", {"features": [{"attributes": {"objectid": 1}}, {"attributes": {"objectid": 2}}]}),
            ("CERT-PAGE-01", {"features": []}),
            ("CERT-PAGE-02", {"records": []}),
            ("CERT-PAGE-02", {"features": []}),
            ("CERT-GEOM-02", {"type": "NotFeatureCollection", "features": []}),
            (
                "CERT-GEOM-02",
                {
                    "type": "FeatureCollection",
                    "features": [
                        {
                            "type": "Feature",
                            "geometry": {"type": "Point", "coordinates": [-13627665.0, 4547675.0]},
                            "properties": {},
                        }
                    ],
                },
            ),
        )
        for service_type, protocol in (("FeatureServer", "featureserver"), ("MapServer", "mapserver")):
            for check_id, bad_body in cases:
                with self.subTest(protocol=protocol, check_id=check_id, bad_body=bad_body):
                    envelopes = _run_stub(_override_check_response((service_type, check_id), bad_body))
                    self.assertEqual(envelopes[protocol][check_id]["status"], "fail")

    def test_valid_responses_pass_all_six_checks_for_featureserver_and_mapserver(self) -> None:
        envelopes = _run_stub(_healthy_response)
        for protocol in ("featureserver", "mapserver"):
            for check_id in (*SIX_CHECKS, "CERT-DISC-01", "CERT-SCHM-01", "CERT-SCHM-02", "CERT-GEOM-01"):
                with self.subTest(protocol=protocol, check_id=check_id):
                    self.assertEqual(envelopes[protocol][check_id]["status"], "pass")
            self.assertEqual(envelopes[protocol]["CERT-QFLT-01"]["measured_count"], 3)
            self.assertEqual(envelopes[protocol]["CERT-QFLT-02"]["measured_count"], 3)
            self.assertEqual(envelopes[protocol]["CERT-PAGE-01"]["measured_count"], 1)
            self.assertEqual(envelopes[protocol]["CERT-PAGE-02"]["measured_count"], 1)

    def test_empty_valid_layer_passes_count_and_paging_and_skips_geometry(self) -> None:
        def handler(method: str, url: str, params: dict[str, str]) -> _FakeResponse:
            if url.endswith("/2000/query") and params.get("where") != "this is not a where clause":
                if params.get("returnCountOnly") == "true":
                    return _FakeResponse(200, {"count": 0})
                if params.get("f") == "geojson":
                    return _FakeResponse(200, {"type": "FeatureCollection", "features": []})
                return _FakeResponse(200, {"features": []})
            return _healthy_response(method, url, params)

        envelopes = _run_stub(handler)
        for protocol in ("featureserver", "mapserver"):
            self.assertEqual(envelopes[protocol]["CERT-QFLT-01"]["status"], "pass")
            self.assertEqual(envelopes[protocol]["CERT-QFLT-01"]["measured_count"], 0)
            self.assertEqual(envelopes[protocol]["CERT-PAGE-01"]["status"], "pass")
            self.assertEqual(envelopes[protocol]["CERT-PAGE-02"]["status"], "pass")
            self.assertEqual(envelopes[protocol]["CERT-GEOM-01"]["status"], "skip")
            self.assertEqual(envelopes[protocol]["CERT-GEOM-02"]["status"], "skip")


if __name__ == "__main__":
    unittest.main()
