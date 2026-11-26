#!/usr/bin/env python3
"""Focused regression tests for the rigor producers' candidate and fixture."""

import json
import re
import unittest
from pathlib import Path
from unittest.mock import patch


class CandidateIdentityTests(unittest.TestCase):
    def test_verify_candidate_matching_linux_architectures_pass(self):
        import verify_aot_candidate as candidate

        for architecture in ("amd64", "arm64"):
            with self.subTest(architecture=architecture):
                identity = candidate.CandidateIdentity(architecture, "sha256:index", "sha256:child", "a" * 40)
                manifest = {"manifests": [{"digest": identity.platform_digest,
                            "platform": {"os": "linux", "architecture": architecture}}]}
                with patch.object(candidate.subprocess, "check_output", side_effect=[
                    json.dumps(manifest), (identity.server_sha + "\n").encode()
                ]) as inspect, patch.object(candidate.subprocess, "run") as pull:
                    image = candidate.verify_candidate(identity)
                self.assertEqual(image, candidate.REPOSITORY + "@sha256:child")
                self.assertIn(candidate.REPOSITORY + "@sha256:index", inspect.call_args_list[0].args[0])
                self.assertEqual(inspect.call_args_list[1].args[0][-1], image)
                pull.assert_called_once_with(["docker", "pull", image], check=True, stdout=candidate.sys.stderr)

    def test_verify_candidate_wrong_platform_or_digest_rejected_before_pull(self):
        import verify_aot_candidate as candidate

        identity = candidate.CandidateIdentity("amd64", "sha256:index", "sha256:child", "a" * 40)
        for descriptor in (
            {"digest": "sha256:other", "platform": {"os": "linux", "architecture": "amd64"}},
            {"digest": identity.platform_digest, "platform": {"os": "linux", "architecture": "arm64"}},
            {"digest": identity.platform_digest, "platform": {"os": "windows", "architecture": "amd64"}},
            {"digest": identity.platform_digest},
        ):
            with self.subTest(descriptor=descriptor):
                with patch.object(candidate.subprocess, "check_output", return_value=json.dumps(
                    {"manifests": [descriptor]}
                )), patch.object(candidate.subprocess, "run") as pull:
                    with self.assertRaisesRegex(ValueError, "does not contain"):
                        candidate.verify_candidate(identity)
                pull.assert_not_called()

    def test_verify_candidate_wrong_or_missing_revision_rejected(self):
        import verify_aot_candidate as candidate

        identity = candidate.CandidateIdentity("arm64", "sha256:index", "sha256:child", "a" * 40)
        manifest = {"manifests": [{"digest": identity.platform_digest,
                    "platform": {"os": "linux", "architecture": "arm64"}}]}
        for revision in (b"b" * 40, b"", (" " + identity.server_sha + "\n").encode(),
                         (identity.server_sha + "\t\n").encode(), (identity.server_sha + "\r\n").encode()):
            with self.subTest(revision=revision):
                with patch.object(candidate.subprocess, "check_output", side_effect=[
                    json.dumps(manifest), revision
                ]), patch.object(candidate.subprocess, "run"):
                    with self.assertRaisesRegex(ValueError, "revision"):
                        candidate.verify_candidate(identity)


class RigorSeedTests(unittest.TestCase):
    def test_seed_tile_protocol_matches_runtime_identifier(self):
        root = Path(__file__).resolve().parents[2]
        protocols = (root / "src/Honua.Core/Abstractions/Features/Metadata/Domain/V2/ServiceProtocols.cs").read_text()
        tiles = re.search(r'const string OgcApiTiles = "([^"]+)"', protocols).group(1)
        seed = Path(__file__).with_name("seed-aot-rigor.sql").read_text()
        for field in ("protocols", "enabledProtocols"):
            values = re.search(rf"'{field}', jsonb_build_array\(([^)]+)\)", seed).group(1)
            self.assertIn(tiles, re.findall(r"'([^']+)'", values))


if __name__ == "__main__":
    unittest.main()
