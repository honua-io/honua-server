#!/usr/bin/env python3
"""Unit tests for scripts/release/validate-release-bundle-ref-policy.py."""

import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).with_name("validate-release-bundle-ref-policy.py")
_SPEC = importlib.util.spec_from_file_location("validate_release_bundle_ref_policy", SCRIPT)
policy = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(policy)

REQUIRED_FRAGMENTS = (
    'if [[ "${GITHUB_REF}" == "refs/heads/trunk" ]]',
    "tag_prefix=rc",
    "tag_prefix=test-off-trunk",
    "Candidate promotion is permitted only from refs/heads/trunk",
    "needs.release-context.outputs.candidate == 'true' && needs.rc-image.result == 'success'",
    "needs.release-context.outputs.candidate == 'true' && github.event.inputs.promote == 'true'",
    'tag="${{ needs.release-context.outputs.tag_prefix }}-${{ github.event.inputs.release_id }}-${short}"',
)


class ReleaseBundleRefPolicyTests(unittest.TestCase):
    def test_committed_workflow_passes_policy(self):
        policy.main()

    def test_require_exits_when_fragment_missing(self):
        policy.require("alpha beta", "beta", "beta must be present")
        with self.assertRaises(SystemExit) as ctx:
            policy.require("alpha beta", "gamma", "gamma must be present")
        self.assertIn("gamma must be present", str(ctx.exception))

    def test_dropping_each_required_guard_fails_closed(self):
        original = policy.WORKFLOW.read_text(encoding="utf-8")
        with tempfile.TemporaryDirectory() as tmp:
            candidate = Path(tmp) / "release-bundle.yml"
            for fragment in REQUIRED_FRAGMENTS:
                self.assertIn(fragment, original)
                candidate.write_text(original.replace(fragment, "", 1), encoding="utf-8")
                with self.subTest(missing=fragment), patch.object(policy, "WORKFLOW", candidate):
                    with self.assertRaises(SystemExit) as ctx:
                        policy.main()
                    self.assertIn("[ERROR]", str(ctx.exception))


if __name__ == "__main__":
    unittest.main()
