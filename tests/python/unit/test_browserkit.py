"""Origin-binding tests for the headless browser request interceptor."""
import importlib
import json
import subprocess
import sys
import types
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "certification" / "bounded-roster" / "lib"))
_playwright_mod = types.ModuleType("playwright")
_playwright_sync = types.ModuleType("playwright.sync_api")
_playwright_sync.sync_playwright = None
with mock.patch.dict(sys.modules, {"playwright": _playwright_mod, "playwright.sync_api": _playwright_sync}):
    browserkit = importlib.import_module("browserkit")


def _evaluate_transform_request(origin: str, headers: dict, urls: list[str]) -> list[dict]:
    script = browserkit._MAP_SCRIPT
    harness = """
const location = {origin: process.argv[1], href: process.argv[1] + '/__roster/index.html'};
const headers = JSON.parse(process.argv[2]);
const urls = JSON.parse(process.argv[3]);
const captured = {};
globalThis.maplibregl = {
  Map: function(opts) {
    captured.transformRequest = opts.transformRequest;
    this.on = () => {};
    this.once = () => {};
    this.getCanvas = () => ({getContext: () => ({})});
    this.remove = () => {};
  }
};
globalThis.setTimeout = () => 0;
globalThis.window = {devicePixelRatio: 1};
const fn = """ + script + """;
fn({style: {}, center: [0, 0], zoom: 0, headers, probes: [], terrain: null, timeout: 1});
const out = urls.map((u) => {
  const res = captured.transformRequest(u);
  return {url: u, hasHeaders: Boolean(res && res.headers)};
});
process.stdout.write(JSON.stringify(out));
"""
    proc = subprocess.run(
        ["node", "-e", harness, origin, json.dumps(headers), json.dumps(urls)],
        capture_output=True,
        text=True,
        check=True,
    )
    return json.loads(proc.stdout)


class TransformRequestOriginTests(unittest.TestCase):
    def test_headers_attached_only_to_exact_origin_outside_roster_prefix(self) -> None:
        origin = "http://honua:5000"
        cases = [
            ("http://honua:5000/ogc/features", True),
            ("/ogc/features", True),
            ("http://honua:5000/ogc/features?note=/__roster/info", True),
            ("http://honua:5000/__roster/index.html", False),
            ("/__roster/maplibre.js", False),
            ("http://honua:5000.example.test/ogc/features", False),
            ("http://honua:5000@example.test/ogc/features", False),
            ("https://honua:5000/ogc/features", False),
            ("http://other.example.test/ogc/features", False),
            ("http://[::invalid", False),
        ]
        results = _evaluate_transform_request(origin, {"Authorization": "Bearer t"}, [u for u, _ in cases])
        for (url, expected), actual in zip(cases, results, strict=True):
            with self.subTest(url=url):
                self.assertEqual(expected, actual["hasHeaders"])
