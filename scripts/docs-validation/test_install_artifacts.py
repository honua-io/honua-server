#!/usr/bin/env python3
"""Regression checks for artifact consistency, proof routing and public replay."""
import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import call, patch

import install_artifacts as artifacts
import validate_public_install as public


class ArtifactTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        for path in (artifacts.MANIFEST, *artifacts.INSTALL_PAGES, *artifacts.CLIENT_PAGES):
            dest = self.root / path
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(artifacts.ROOT / path, dest)

    def replace(self, path, old, new):
        file = self.root / path
        file.write_text(file.read_text().replace(old, new))

    def test_current_installation_examples_are_consistent(self):
        self.assertEqual([], artifacts.check(self.root))

    def test_unpublished_release_channel_pulls_the_qualified_preview(self):
        manifest = json.loads((artifacts.ROOT / artifacts.MANIFEST).read_text())
        self.assertEqual("ghcr.io/honua-io/honua-server:2026.1-rc", manifest["serverImage"])
        self.assertEqual("ghcr.io/honua-io/honua-server@sha256:e5c72b9d88d8484fe11ae04b76efbf38bddd642282c69363e965a17a7cda7278", artifacts.image_to_pull(manifest))
        manifest["serverImage"] = "ghcr.io/honua-io/honua-server:already-published"
        self.assertEqual(manifest["serverImage"], artifacts.image_to_pull(manifest))

    def test_historical_procedure_requires_exact_preview_pair_and_revision(self):
        manifest = json.loads((self.root / artifacts.MANIFEST).read_text())
        baseline = "4dfeab6800dc96c8d753585d92093f38b2de1914"
        self.assertEqual(baseline, artifacts.historical_procedure_sha(manifest))
        with self.assertRaisesRegex(ValueError, "historical.*checkout"):
            public.procedure_root(manifest, None)
        with patch.object(public.subprocess, "check_output", return_value="0" * 40):
            with self.assertRaisesRegex(ValueError, "historical.*revision"):
                public.procedure_root(manifest, self.root)
        with patch.object(public.subprocess, "check_output", return_value=baseline):
            self.assertEqual(self.root, public.procedure_root(manifest, self.root))
            changed = dict(manifest, serverImageProof="ghcr.io/honua-io/honua-server@sha256:" + "0" * 64)
            (self.root / artifacts.MANIFEST).write_text(json.dumps(changed))
            with self.assertRaisesRegex(ValueError, "historical.*image"):
                public.procedure_root(manifest, self.root)
            self.assertIsNone(artifacts.historical_procedure_sha(changed))
            self.assertEqual(artifacts.ROOT, public.procedure_root(changed, None))

    def test_historical_checkout_fetches_only_the_pinned_revision(self):
        manifest = json.loads((self.root / artifacts.MANIFEST).read_text())
        baseline = artifacts.historical_procedure_sha(manifest)
        destination = self.root / "historical-procedure"
        with patch.object(public.subprocess, "run") as run:
            run.return_value.returncode = 1
            public.fetch_historical_procedure(baseline, destination)
        self.assertEqual([
            call(["git", "init", "--quiet"], cwd=destination, check=True, timeout=120),
            call(["git", "cat-file", "-e", baseline + "^{commit}"], cwd=artifacts.ROOT,
                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False, timeout=10),
            call(["git", "fetch", "--quiet", "--depth=1", "--no-tags",
                  "https://github.com/honua-io/honua-server.git", baseline],
                 cwd=destination, check=True, timeout=120),
            call(["git", "sparse-checkout", "set", "docs/get-started", "docker/proj-grids"],
                 cwd=destination, check=True, timeout=120),
            call(["git", "checkout", "--quiet", "--detach", "FETCH_HEAD"],
                 cwd=destination, check=True, timeout=120),
        ], run.call_args_list)

    def test_historical_checkout_reuses_a_local_revision(self):
        source = self.root / "source"
        source.mkdir()
        subprocess.run(["git", "init", "--quiet"], cwd=source, check=True)
        for relative in (artifacts.MANIFEST, "docker/proj-grids/fixture"):
            path = source / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("pinned")
        subprocess.run(["git", "add", "."], cwd=source, check=True)
        subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
                        "commit", "--quiet", "-m", "Pinned revision"], cwd=source, check=True)
        revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
        (source / artifacts.MANIFEST).write_text("changed")
        destination = self.root / "historical-procedure"

        with patch.object(public, "ROOT", source):
            public.fetch_historical_procedure(revision, destination)

        head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=destination, text=True).strip()
        self.assertEqual(revision, head)
        self.assertEqual("pinned", (destination / artifacts.MANIFEST).read_text())
        self.assertEqual("pinned", (destination / "docker/proj-grids/fixture").read_text())

    def test_each_installation_page_retains_the_customer_manifest_pointer(self):
        for path in artifacts.INSTALL_PAGES:
            with self.subTest(path=path):
                file = self.root / path
                original = file.read_text()
                self.assertIn("customer-install-manifest.json", original)
                file.write_text(original.replace("customer-install-manifest.json", "missing-manifest.json"))
                try:
                    self.assertTrue(any(path in error and "customer-install-manifest.json" in error
                                        for error in artifacts.check(self.root)))
                finally:
                    file.write_text(original)

    def test_new_image_needs_no_test_code_change(self):
        manifest = json.loads((self.root / artifacts.MANIFEST).read_text())
        old = manifest["serverImage"]
        for file in self.root.rglob("*"):
            if file.is_file():
                file.write_text(file.read_text().replace(old, "ghcr.io/honua-io/honua-server:example-2"))
        self.assertEqual([], artifacts.check(self.root))

    def test_stale_windows_default_is_rejected(self):
        path = "docs/get-started/windows-packages.md"
        image = json.loads((self.root / artifacts.MANIFEST).read_text())["serverImage"]
        self.replace(path, f"$Image = '{image}'", "$Image = 'ghcr.io/honua-io/honua-server:stale'")
        self.assertTrue(any(path in error for error in artifacts.check(self.root)))

    def test_stale_executable_client_pin_is_rejected(self):
        path = "docs/get-started/quickstart.md"
        version = json.loads((self.root / artifacts.MANIFEST).read_text())["packages"]["honua-sdk"]
        self.replace(path, f"honua-sdk=={version}", "honua-sdk==0.0.1")
        self.assertTrue(any("honua-sdk" in error for error in artifacts.check(self.root)))

    def test_release_prose_is_not_a_contract_assertion(self):
        # The GA tag is prose. The executable pin is the rc channel assignment.
        self.replace(
            "docs/get-started/quickstart.md",
            "(`ghcr.io/honua-io/honua-server:2026.1` at GA)",
            "(a later generally available tag)",
        )
        self.assertEqual([], artifacts.check(self.root))

    def test_public_recipe_extraction_and_missing_annotation(self):
        with patch.object(public, "ROOT", self.root):
            self.assertIn("CREATE TABLE public.places", public.public_blocks()["seed"])
            self.replace("docs/get-started/quickstart.md",
                         "<!-- docs-validation:install.start mode=run -->", "")
            with self.assertRaisesRegex(ValueError, "no docs-validation annotation"):
                public.public_blocks()

    def test_wrong_coordinates_and_duplicates_are_not_a_success(self):
        features = [
            {"attributes": {"id": 1, "name": "west"}, "geometry": {"x": -157.875, "y": 21.3125}},
            {"attributes": {"id": 2, "name": "east"}, "geometry": {"x": -155.0625, "y": 19.6875}},
        ]
        public.verify_features(features)
        with self.assertRaises(ValueError):
            public.verify_features(features + [features[0]])
        features[1]["geometry"]["x"] = 0
        with self.assertRaises(ValueError):
            public.verify_features(features)

    def test_fixed_geoservices_layer_number_is_rejected(self):
        path = "docs/get-started/quickstart.md"
        self.replace(path, "/rest/services/quickstart/FeatureServer/{id}",
                     "/rest/services/quickstart/FeatureServer/0")
        self.assertTrue(any("layer id" in error for error in artifacts.check(self.root)))

    def geoservices(self, layers, layer, features):
        def fetch(url, key):
            self.assertEqual("key", key)
            path = url.removeprefix("http://host/rest/services/quickstart/FeatureServer")
            if path == "?f=json":
                return {"layers": layers}
            if path.startswith("/1/query?"):
                return {"features": features}
            return {"error": {"code": 404}} if "/query?" in path else layer(path)
        return fetch

    def test_geoservices_layer_url_uses_the_listed_id(self):
        features = [
            {"attributes": {"id": 1, "name": "west"}, "geometry": {"x": -157.875, "y": 21.3125}},
            {"attributes": {"id": 2, "name": "east"}, "geometry": {"x": -155.0625, "y": 19.6875}},
        ]
        found = lambda path: {"id": 1} if path == "/1?f=json" else {"error": {"code": 404}}
        fetch = self.geoservices([{"id": 1, "name": "places"}], found, features)
        self.assertEqual(1, public.verify_geoservices_layer("http://host", "key", fetch))
        other = self.geoservices([{"id": 2}], lambda path: {"id": 2}, features)
        with self.assertRaisesRegex(ValueError, "GeoServices layer URL"):
            public.verify_geoservices_layer("http://host", "key", other)

    def test_malformed_geoservices_answers_fail_with_a_reason(self):
        broken = [{"attributes": {"name": "west"}, "geometry": None}]
        for layers, layer, rows in (
                (None, lambda path: {"id": 1}, []), ([1], lambda path: {"id": 1}, []),
                ([{"id": 1}], lambda path: [], []), ([{"id": 1}], lambda path: {"id": 1}, broken)):
            with self.assertRaisesRegex(ValueError, "GeoServices layer URL"):
                public.verify_geoservices_layer("http://host", "key", self.geoservices(layers, layer, rows))

    def test_unresolved_or_unlisted_geoservices_layer_is_not_a_success(self):
        missing = lambda path: {"error": {"code": 404, "message": "Service layer was not found."}}
        for layers in ([], [{"id": 1}, {"id": 2}], [{"id": "1"}], [{"id": 1}]):
            with self.assertRaises(ValueError):
                public.verify_geoservices_layer("http://host", "key", self.geoservices(layers, missing, []))
        with self.assertRaises(ValueError):
            public.verify_geoservices_layer(
                "http://host", "key", self.geoservices([{"id": 1}], lambda path: {"id": 1}, []))

    def test_public_replay_stages_the_documented_grid_build_context(self):
        compose = public.public_blocks()["compose"]
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            public.stage_compose(work, compose)
            self.assertEqual(compose, (work / "compose.yaml").read_text())
            self.assertIn("context: ./docker/proj-grids", compose)
            for name in ("Dockerfile", "grids.txt", "fetch-grids.sh"):
                self.assertEqual(
                    (artifacts.ROOT / "docker/proj-grids" / name).read_bytes(),
                    (work / "docker/proj-grids" / name).read_bytes(),
                )
    def test_documented_publication_preserves_the_packaged_initializer(self):
        document = (artifacts.ROOT / "docs/get-started/quickstart.md").read_text()
        self.assertIn("Save this as `publish-quickstart.py`", document)
        self.assertEqual("python publish-quickstart.py", public.public_blocks()["query"])


class RoutingTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.git("init", "-q")
        self.git("config", "user.name", "Fixture")
        self.git("config", "user.email", "fixture@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        for path in (artifacts.MANIFEST, *artifacts.INSTALL_PAGES):
            dest = self.root / path
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_text('{"serverImage":"old"}' if path == artifacts.MANIFEST
                            else "# Install\n\n```bash\ndocker compose up -d\n```\n")
        self.commit()
        self.base = self.git("rev-parse", "HEAD")

    def git(self, *args):
        return subprocess.run(["git", *args], cwd=self.root, capture_output=True,
                              text=True, check=True).stdout.strip()

    def commit(self):
        self.git("add", ".")
        self.git("commit", "-qm", "fixture")

    def test_wording_edit_skips_docker(self):
        file = self.root / artifacts.INSTALL_PAGES[0]
        file.write_text(file.read_text().replace("# Install", "# Revised wording"))
        self.commit()
        self.assertFalse(artifacts.needs_smoke(self.base, self.root))

    def test_executable_edit_runs_docker(self):
        file = self.root / artifacts.INSTALL_PAGES[1]
        file.write_text(file.read_text().replace("up -d", "up -d --wait"))
        self.commit()
        self.assertTrue(artifacts.needs_smoke(self.base, self.root))

    def test_image_change_runs_docker(self):
        (self.root / artifacts.MANIFEST).write_text('{"serverImage":"new"}')
        self.commit()
        self.assertTrue(artifacts.needs_smoke(self.base, self.root))

    def test_manifest_formatting_skips_docker(self):
        (self.root / artifacts.MANIFEST).write_text('{\n  "serverImage": "old"\n}\n')
        self.commit()
        self.assertFalse(artifacts.needs_smoke(self.base, self.root))

    def test_harness_change_runs_docker(self):
        file = self.root / "scripts/docs-validation/proof.py"
        file.parent.mkdir(parents=True)
        file.write_text("# proof changed\n")
        self.commit()
        self.assertTrue(artifacts.needs_smoke(self.base, self.root))

    def test_missing_base_does_not_skip_proof(self):
        with self.assertRaises(subprocess.CalledProcessError):
            artifacts.needs_smoke("missing-base", self.root)


if __name__ == "__main__":
    unittest.main()
