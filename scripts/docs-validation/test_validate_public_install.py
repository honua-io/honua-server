#!/usr/bin/env python3
"""Unit tests for public install verification."""
from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import validate_public_install as public


class VerifyPublicationTests(unittest.TestCase):
    def test_restart_readback_queries_geoservices_layer_id_not_storage_layer_id(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            (work / "secrets").mkdir()
            (work / "secrets/honua_admin_password").write_text("secret-key\n", encoding="utf-8")
            receipt = {"project": "fixture", "passed": False}
            install = public.IsolatedInstall(work, receipt)
            commands: list[list[str]] = []
            features = [
                {"attributes": {"id": 1, "name": "west"}, "geometry": {"x": -157.875, "y": 21.3125}},
                {"attributes": {"id": 2, "name": "east"}, "geometry": {"x": -155.0625, "y": 19.6875}},
            ]

            def fake_run(command: list[str], timeout: int = 300) -> str:
                commands.append(command)
                if command[:2] == ["docker", "compose"]:
                    return ""
                return json.dumps(features)

            install.run = fake_run  # type: ignore[method-assign]
            with (
                patch.object(public, "publish_sample", return_value=("7", features)),
                patch.object(public, "verify_geoservices_layer", return_value=0),
                patch.object(public, "wait_ready"),
            ):
                install.verify_publication("http://127.0.0.1:8080", {})

            readback_cmd = next(cmd for cmd in commands if "query_features" in " ".join(cmd))
            self.assertEqual("0", readback_cmd[-1])
            self.assertEqual(0, receipt["geoservicesLayerId"])
            self.assertEqual(0, receipt["layerId"])
            self.assertEqual(7, receipt["storageLayerId"])
            self.assertTrue(receipt["restartReadback"])
            self.assertTrue(receipt["passed"])


if __name__ == "__main__":
    unittest.main()
