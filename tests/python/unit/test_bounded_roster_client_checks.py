import contextlib
import types
import unittest

try:
    from bounded_roster_fakes import (
        DENIED_LABELS,
        FakeApiError,
        RecordingCell,
        import_lane_module,
        label_for,
    )
except ImportError:
    from .bounded_roster_fakes import (
        DENIED_LABELS,
        FakeApiError,
        RecordingCell,
        import_lane_module,
        label_for,
    )


def _load_maplibre_cells(auth_statuses):
    class _FakeSession:
        def render(self, style, **kwargs):
            url = style["sources"]["r"]["tiles"][0]
            if "/collections/2010/" in url:
                label = label_for(kwargs.get("headers"))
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
    return import_lane_module("maplibre", "maplibre_cells", {"browserkit": browserkit})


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
            raise cfg.get("unknown_error") or FakeApiError("not found", status_code=404)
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
    exc_mod.APIError = FakeApiError
    io_mod = types.ModuleType("pystac_client.stac_api_io")
    io_mod.StacApiIO = lambda: types.SimpleNamespace(read_json=lambda _u: {"stac_version": "1.0.0", "type": "Catalog"})
    return import_lane_module("python", "pystac_cells", {
        "pystac": pystac_mod,
        "pystac_client": client_mod,
        "pystac_client.exceptions": exc_mod,
        "pystac_client.stac_api_io": io_mod,
    })


class MaplibreMapsAuthTests(unittest.TestCase):
    def _run_auth(self, auth_statuses):
        mod = _load_maplibre_cells(auth_statuses)
        cell = RecordingCell()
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


class PystacChecksTests(unittest.TestCase):
    def _run_stac(self, client_factory):
        mod = _load_pystac_cells(client_factory)
        cell = RecordingCell()
        mod.Cell = lambda *_args, **_kwargs: cell
        mod.stac()
        return cell.checks

    def _default_factory(self, **overrides):
        def factory(_endpoint, headers=None):
            label = label_for(headers)
            if label in overrides:
                value = overrides[label]
                if isinstance(value, Exception):
                    raise value
                return value
            if label in ("wrong-api-key", "expired-bearer"):
                raise FakeApiError("Unauthorized", status_code=401)
            if label in ("api-key", "oidc-bearer"):
                return _make_stac_client({"collections": ["0", "2011"]})
            return _make_stac_client({
                "unknown_error": overrides.get("unknown_error"),
                "bbox_error": overrides.get("bbox_error", FakeApiError("Bad bbox", status_code=400)),
                "collections": ["0"],
                "get_collection_error": FakeApiError("Unauthorized", status_code=401),
            })

        return factory

    def test_negative_passes_on_404_and_400(self):
        self.assertEqual("pass", self._run_stac(self._default_factory())["negative"].outcome)

    def test_negative_fails_when_latitude_out_of_range_returns_500_or_missing_status(self):
        for error in (FakeApiError("Server error", status_code=500), FakeApiError("Server error", status_code=None)):
            with self.subTest(status=error.status_code):
                self.assertEqual("fail", self._run_stac(self._default_factory(bbox_error=error))["negative"].outcome)

    def test_negative_fails_when_unknown_collection_returns_500_or_string_404(self):
        for error in (FakeApiError("upstream 404 failed", status_code=500), FakeApiError("error mentioning 404")):
            with self.subTest(status=error.status_code):
                self.assertEqual("fail", self._run_stac(self._default_factory(unknown_error=error))["negative"].outcome)

    def test_auth_passes_for_expected_denied_statuses(self):
        for anon_status in (401, 403, 404):
            with self.subTest(anon_status=anon_status):
                anon_client = _make_stac_client({
                    "bbox_error": FakeApiError("Bad bbox", status_code=400),
                    "collections": ["0"],
                    "get_collection_error": FakeApiError("denied", status_code=anon_status),
                })
                self.assertEqual("pass", self._run_stac(self._default_factory(anonymous=anon_client))["auth"].outcome)

    def test_auth_fails_when_denied_credentials_return_500_or_wrong_status(self):
        cases = (
            {"anonymous": FakeApiError("boom", status_code=500)},
            {"wrong-api-key": FakeApiError("boom", status_code=500)},
            {"expired-bearer": FakeApiError("boom", status_code=500)},
            {"wrong-api-key": FakeApiError("unknown", status_code=None)},
            {"wrong-api-key": _make_stac_client({"collections": ["0"], "get_collection_error": FakeApiError("forbidden", status_code=403)})},
            {"anonymous": _make_stac_client({"bbox_error": FakeApiError("Bad bbox", status_code=400), "collections": ["0", "2011"], "get_collection_error": FakeApiError("denied", status_code=401)})},
        )
        for overrides in cases:
            with self.subTest(overrides=list(overrides.keys())):
                self.assertEqual("fail", self._run_stac(self._default_factory(**overrides))["auth"].outcome)


if __name__ == "__main__":
    unittest.main()
