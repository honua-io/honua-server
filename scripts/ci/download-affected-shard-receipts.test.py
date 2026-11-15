#!/usr/bin/env python3
"""Prove affected-shard receipt selection downloads one id per selected shard."""

from __future__ import annotations

import http.server
import importlib.util
import io
import json
import threading
import unittest
import urllib.request
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "download_affected_shard_receipts",
    ROOT / "scripts/ci/download-affected-shard-receipts.py",
)
module = importlib.util.module_from_spec(SPEC)
assert SPEC and SPEC.loader
SPEC.loader.exec_module(module)

SHARDS = [
    {"shard_name": "Core", "artifact_suffix": "core"},
    {"shard_name": "Editing", "artifact_suffix": "editing"},
    {"shard_name": "Core extra", "artifact_suffix": "core-extra"},
]


def row(name: str, artifact_id: int, created_at: str) -> dict:
    return {"id": artifact_id, "name": name, "created_at": created_at, "expired": False}


class _QuietHandler(http.server.BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        return

    def do_GET(self):
        self.server.hits.append((self.path, self.headers.get("Authorization")))
        status, headers, body = self.server.routes[self.path]
        self.send_response(status)
        for name, value in headers:
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def _serve(routes: dict) -> http.server.ThreadingHTTPServer:
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _QuietHandler)
    server.routes = routes
    server.hits = []
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server


def _url(server: http.server.ThreadingHTTPServer, path: str) -> str:
    return f"http://127.0.0.1:{server.server_address[1]}{path}"


def _auth_request(url: str) -> urllib.request.Request:
    return urllib.request.Request(url, headers={"Authorization": "Bearer secret-token", "Accept": "application/zip"})


def zip_bytes(files: dict[str, bytes]) -> bytes:
    blob = io.BytesIO()
    with zipfile.ZipFile(blob, "w") as archive:
        for name, content in files.items():
            archive.writestr(name, content)
    return blob.getvalue()


class SelectionTests(unittest.TestCase):
    def test_failed_job_rerun_keeps_the_earlier_receipt_for_a_shard_it_did_not_repeat(self) -> None:
        artifacts = [
            row("pr-gate-affected-shard-core-attempt-1", 10, "2026-11-15T01:00:00Z"),
            row("pr-gate-affected-shard-editing-attempt-1", 11, "2026-11-15T01:00:00Z"),
            row("pr-gate-affected-shard-editing-attempt-2", 12, "2026-11-15T02:00:00Z"),
            row("pr-gate-affected-shard-other-attempt-2", 13, "2026-11-15T02:00:00Z"),
        ]
        suffixes = module.artifact_suffixes(
            [{"shard_name": "Core"}, {"shard_name": "Editing"}], SHARDS
        )
        chosen = module.select_receipts(artifacts, suffixes)
        self.assertEqual([10, 12], [item["id"] for item in chosen])

    def test_highest_attempt_wins_over_a_later_timestamp_on_an_older_attempt(self) -> None:
        artifacts = [
            row("pr-gate-affected-shard-core-attempt-1", 20, "2026-11-15T04:00:00Z"),
            row("pr-gate-affected-shard-core-attempt-2", 21, "2026-11-15T01:00:00Z"),
        ]
        chosen = module.select_receipts(artifacts, ["core"])
        self.assertEqual(21, chosen[0]["id"])

    def test_same_attempt_tie_uses_newest_created_at_then_id(self) -> None:
        artifacts = [
            row("pr-gate-affected-shard-core-attempt-2", 30, "2026-11-15T01:00:00Z"),
            row("pr-gate-affected-shard-core-attempt-2", 31, "2026-11-15T03:00:00Z"),
            row("pr-gate-affected-shard-core-attempt-2", 32, "2026-11-15T02:00:00Z"),
            row("pr-gate-affected-shard-core-attempt-2", 29, "2026-11-15T03:00:00Z"),
        ]
        chosen = module.select_receipts(artifacts, ["core"])
        self.assertEqual(31, chosen[0]["id"])

    def test_current_attempt_filter_is_not_applied(self) -> None:
        names = (
            "scripts/ci/download-affected-shard-receipts.py",
            "scripts/ci/affected-shard-receipt-fetch.py",
        )
        source = "\n".join((ROOT / name).read_text(encoding="utf-8") for name in names)
        self.assertNotIn("run_attempt", source)
        artifacts = [row("pr-gate-affected-shard-core-attempt-1", 10, "2026-11-15T01:00:00Z")]
        chosen = module.select_receipts(artifacts, ["core"])
        self.assertEqual(10, chosen[0]["id"])

    def test_longer_suffix_is_not_captured_by_a_shorter_one(self) -> None:
        artifacts = [
            row("pr-gate-affected-shard-core-attempt-1", 10, "2026-11-15T01:00:00Z"),
            row("pr-gate-affected-shard-core-extra-attempt-4", 11, "2026-11-15T02:00:00Z"),
        ]
        chosen = module.select_receipts(artifacts, ["core", "core-extra"])
        self.assertEqual([10, 11], [item["id"] for item in chosen])

    def test_missing_selected_shard_fails_closed(self) -> None:
        with self.assertRaises(module.ReceiptSelectionError):
            module.select_receipts([], ["core"])

    def test_duplicate_and_unknown_suffixes_fail_closed(self) -> None:
        with self.assertRaises(module.ReceiptSelectionError):
            module.artifact_suffixes([{"shard_name": "Core"}, {"shard_name": "Core"}], SHARDS)
        with self.assertRaises(module.ReceiptSelectionError):
            module.artifact_suffixes([{"shard_name": "Missing"}], SHARDS)

    def test_catalog_must_return_every_reported_row(self) -> None:
        def fetch(path: str, query: dict) -> dict:
            self.assertEqual(1, query["page"])
            return {"total_count": 2, "artifacts": [row("one", 1, "2026-11-15T01:00:00Z")]}

        with self.assertRaises(module.ReceiptSelectionError):
            module.list_run_artifacts(fetch, "honua-io/honua-server", "43657318712")

    def test_extract_flattens_one_receipt_and_rejects_unsafe_members(self) -> None:
        import tempfile

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            module.extract_receipt(zip_bytes({"nested/control.timing.json": b"{}"}), root / "receipt")
            self.assertEqual(b"{}", (root / "receipt" / "control.timing.json").read_bytes())
            with self.assertRaises(module.ReceiptSelectionError):
                module.extract_receipt(zip_bytes({"../escape.timing.json": b"{}"}), root / "escape")

    def test_two_selected_receipts_land_in_attempt_directories(self) -> None:
        import tempfile

        rows = [
            row("pr-gate-affected-shard-core-attempt-1", 10, "2026-11-15T01:00:00Z"),
            row("pr-gate-affected-shard-editing-attempt-2", 12, "2026-11-15T02:00:00Z"),
        ]
        bodies = {
            10: zip_bytes({"core.timing.json": b"core"}),
            12: zip_bytes({"editing.timing.json": b"editing"}),
        }
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "out"
            module.download_selected(root, rows, lambda artifact_id: bodies[artifact_id])
            self.assertEqual(b"core", (root / rows[0]["name"] / "core.timing.json").read_bytes())
            self.assertEqual(b"editing", (root / rows[1]["name"] / "editing.timing.json").read_bytes())

    def test_cross_host_redirect_does_not_forward_the_token(self) -> None:
        blob = _serve({"/file": (200, [], b"zip-bytes")})
        api = _serve({"/zip": (302, [("Location", _url(blob, "/file"))], b"")})
        try:
            response = module._open_github(_auth_request(_url(api, "/zip")))
            try:
                self.assertEqual(b"zip-bytes", response.read())
            finally:
                response.close()
        finally:
            api.shutdown()
            blob.shutdown()
            api.server_close()
            blob.server_close()
        self.assertEqual("Bearer secret-token", api.hits[0][1])
        self.assertIsNone(blob.hits[0][1])

    def test_same_host_redirect_keeps_the_token(self) -> None:
        api = _serve({})
        api.routes = {
            "/zip": (302, [("Location", _url(api, "/file"))], b""),
            "/file": (200, [], b"same-host"),
        }
        try:
            response = module._open_github(_auth_request(_url(api, "/zip")))
            try:
                self.assertEqual(b"same-host", response.read())
            finally:
                response.close()
        finally:
            api.shutdown()
            api.server_close()
        self.assertEqual(["Bearer secret-token", "Bearer secret-token"], [hit[1] for hit in api.hits])

    def test_read_stops_at_the_size_budget(self) -> None:
        class _Body:
            def read(self, _size: int) -> bytes:
                return b"x" * 32

        with self.assertRaises(module.ReceiptSelectionError):
            module._read_capped(_Body(), 8, "artifact")

    def test_workflow_downloads_explicit_ids_for_the_pr_aggregate_only(self) -> None:
        import yaml

        gate = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text(encoding="utf-8"))
        upload = next(step for step in gate["jobs"]["affected-shard"]["steps"]
                      if str(step.get("with", {}).get("name", "")).startswith(PREFIX := "pr-gate-affected-shard-"))
        self.assertTrue(upload["with"]["name"].endswith("-attempt-${{ github.run_attempt }}"))
        pattern_downloads = [step for job in gate["jobs"].values() for step in job.get("steps", [])
                             if step.get("with", {}).get("pattern") == f"{PREFIX}*"]
        self.assertEqual(pattern_downloads, [])
        download = next(step for step in gate["jobs"]["affected-shards"]["steps"]
                        if step.get("name") == "Download affected shard receipts")
        self.assertNotIn("continue-on-error", download)
        self.assertNotIn("uses", download)
        self.assertIn("download-affected-shard-receipts.py", download["run"])
        self.assertNotIn("matrix_include", json.dumps(download.get("env", {})))
        self.assertIn("outputs.receipt_matrix", download["env"]["SELECT_MATRIX"])
        full = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8"))
        full_downloads = [step for job in full["jobs"].values() for step in job.get("steps", [])
                          if step.get("with", {}).get("pattern") == "server-test-results-*"]
        self.assertTrue(full_downloads)
        for step in full_downloads:
            self.assertFalse(step["with"].get("merge-multiple", False))


if __name__ == "__main__":
    unittest.main()
