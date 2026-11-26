"""Offline tests for RC2 AOT candidate image identity checks."""

import json
import unittest
from unittest.mock import patch

import verify_aot_candidate as candidate


class VerifyAotCandidateTests(unittest.TestCase):
    def test_pulls_only_the_expected_child_of_the_candidate_index(self) -> None:
        server_sha = "a" * 40
        index_digest = "sha256:" + "b" * 64
        child_digest = "sha256:" + "c" * 64
        index_ref = f"{candidate.IMAGE_REPOSITORY}@{index_digest}"
        child_ref = f"{candidate.IMAGE_REPOSITORY}@{child_digest}"
        index = {
            "manifests": [
                {"digest": child_digest, "platform": {"os": "linux", "architecture": "arm64"}},
                {"digest": "sha256:" + "d" * 64, "platform": {"os": "unknown", "architecture": "unknown"}},
            ],
        }
        with patch.object(candidate, "run_docker", side_effect=[json.dumps(index), "", server_sha]) as docker:
            actual_ref = candidate.verify_candidate(server_sha, index_digest, ("arm64", child_digest))
        self.assertEqual(actual_ref, child_ref)
        self.assertEqual(
            [invocation.args[:2] for invocation in docker.call_args_list],
            [("buildx", "imagetools"), ("pull", "--platform"), ("image", "inspect")],
        )
        self.assertEqual(
            [invocation.args[-1] for invocation in docker.call_args_list],
            [index_ref, child_ref, child_ref],
        )
