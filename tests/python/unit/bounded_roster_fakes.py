import contextlib
import importlib
import sys
import types
from pathlib import Path
from unittest import mock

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


class CheckFailed(AssertionError):
    pass


def expect(condition, message=""):
    if not condition:
        raise CheckFailed(message)


def label_for(headers):
    for pair, label in HEADER_LABELS.items():
        if headers and headers.get(pair[0]) == pair[1]:
            return label
    return "anonymous"


class RecordingCell:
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


class FakeHttpError(Exception):
    def __init__(self, status_code, content=b""):
        super().__init__(f"HTTP {status_code}")
        self.response = types.SimpleNamespace(status_code=status_code, content=content)


class FakeServiceException(Exception):
    pass


class FakeApiError(Exception):
    def __init__(self, message, status_code=None):
        super().__init__(message)
        self.status_code = status_code


def import_lane_module(lane_subdir, module_name, extra_modules):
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
    cellkit.Cell, cellkit.expect = RecordingCell, expect
    lane_dir = str(ROSTER_DIR / "lanes" / lane_subdir)
    with mock.patch.dict(sys.modules, {"cellkit": cellkit, "rosterenv": rosterenv, **extra_modules}):
        sys.modules.pop(module_name, None)
        sys.path.insert(0, lane_dir)
        try:
            return importlib.import_module(module_name)
        finally:
            sys.path.remove(lane_dir)
