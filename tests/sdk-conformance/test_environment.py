# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the environment script that need no container."""

from __future__ import annotations

from pathlib import Path
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from environment import StartError, candidate_reference, locked_images  # noqa: E402

DIGEST = "sha256:" + "a" * 64


class EnvironmentTests(unittest.TestCase):
    def test_a_candidate_is_a_digest(self):
        self.assertEqual(candidate_reference(DIGEST), f"ghcr.io/honua-io/honua-server@{DIGEST}")
        self.assertEqual(candidate_reference(f"registry.test:5000/server@{DIGEST}"), f"registry.test:5000/server@{DIGEST}")
        for candidate in ("ghcr.io/honua-io/honua-server:latest", DIGEST[:-1], DIGEST + "\n", f"--privileged@{DIGEST}"):
            with self.subTest(candidate=candidate), self.assertRaises(StartError):
                candidate_reference(candidate)

    def test_the_lock_names_both_images_and_the_origin_of_the_server_image(self):
        self.assertEqual(set(locked_images()), {"serverImage", "serverBuildDate", "serverSourceCommit", "databaseImage"})


if __name__ == "__main__":
    unittest.main()
