#!/usr/bin/env python3
"""Refusal controls for archived Console bundles and their HTTPS endpoint."""
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import test_shipped_quickstart as fixtures
import validate_shipped_quickstart as proof


class ConsoleBundleTests(unittest.TestCase):
    def setUp(self):
        fixtures.ArchiveTests.setUp(self)
        self.lock.pop("console")
        self.lock.update(consoleWeb="docker.io/nginxinc/nginx-unprivileged:1.29-alpine@sha256:" + "b" * 64,
                         consoleBundle={"sha256": "c" * 64, "files": 3})
        self.files.update({"console/index.html": b'<base href="/console/">',
                           "console/config.json": b"{}", "console/_framework/app.js": b"app",
                           "console.nginx.conf": b"server {}"})

    def package(self, extra=None):
        self.files["images.json"] = json.dumps(self.lock).encode()
        fixtures.ArchiveTests.package(self, extra)

    def test_static_console_package_accepts_verified_release_metadata(self):
        self.package()
        self.assertEqual(self.lock, proof.unpack(self.archive, self.destination))

    def test_mutable_console_web_image_is_refused(self):
        self.lock["consoleWeb"] = "docker.io/nginxinc/nginx-unprivileged:latest"
        self.package()
        with self.assertRaisesRegex(ValueError, "immutable release digest"):
            proof.unpack(self.archive, self.destination)

    def test_malformed_bundle_provenance_is_refused(self):
        for bundle in (None, [], {"sha256": None}, {"sha256": 123}, {"sha256": "c" * 63}):
            with self.subTest(bundle=bundle):
                self.lock["consoleBundle"] = bundle
                self.package()
                with self.assertRaisesRegex(ValueError, "released SHA256"):
                    proof.unpack(self.archive, self.destination)

    def test_bundle_file_count_must_match_the_archive(self):
        for count in (True, "3", 0, 2, 4, 20001):
            with self.subTest(count=count):
                self.lock["consoleBundle"]["files"] = count
                self.package()
                with self.assertRaisesRegex(ValueError, "file count"):
                    proof.unpack(self.archive, self.destination)

    def test_missing_application_files_are_refused(self):
        for name in ("console/index.html", "console/config.json", "console/_framework/app.js"):
            contents = self.files.pop(name)
            self.lock["consoleBundle"]["files"] = 2
            self.package()
            with tempfile.TemporaryDirectory() as directory, self.assertRaisesRegex(ValueError, "entrypoints"):
                proof.unpack(self.archive, Path(directory))
            self.files[name] = contents

    def test_missing_web_configuration_is_refused(self):
        del self.files["console.nginx.conf"]
        self.package()
        with self.assertRaisesRegex(ValueError, "HTTPS web configuration"):
            proof.unpack(self.archive, self.destination)


class ConsoleEndpointTests(unittest.TestCase):
    def test_https_console_uses_its_certificate_and_same_origin_configuration(self):
        for defect in ("none", "entrypoint", "configuration"):
            with self.subTest(defect=defect), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                certificate = root / "secrets/console_tls_certificate"
                certificate.parent.mkdir()
                certificate.write_text("local certificate")
                page = io.BytesIO(b"invalid" if defect == "entrypoint" else b'<base href="/console/">')
                config = io.BytesIO(json.dumps({"apiBaseUrl": "https://elsewhere/" if defect == "configuration" else "/"}).encode())
                page.status = config.status = 200
                with patch.object(proof.ssl, "create_default_context") as tls, patch.object(
                        proof.urllib.request, "urlopen", side_effect=[page, config]) as request:
                    if defect == "none":
                        proof.check_console_endpoint(root)
                        self.assertEqual(2, request.call_count)
                        for call in request.call_args_list:
                            self.assertTrue(call.args[0].startswith("https://localhost:18083/console/"))
                            self.assertIs(tls.return_value, call.kwargs["context"])
                    else:
                        with self.assertRaises(ValueError):
                            proof.check_console_endpoint(root)
                    tls.assert_called_once_with(cafile=str(certificate))


    def test_static_console_cannot_fall_back_to_plain_http_without_its_certificate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "console").mkdir()
            with patch.object(proof.urllib.request, "urlopen") as request:
                with self.assertRaisesRegex(ValueError, "TLS certificate"):
                    proof.check_console_endpoint(root)
                request.assert_not_called()


if __name__ == "__main__":
    unittest.main()
