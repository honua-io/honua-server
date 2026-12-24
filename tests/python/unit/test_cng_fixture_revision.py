from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
CNG_DIR = REPO_ROOT / "scripts" / "conformance" / "cng"
if str(CNG_DIR) not in sys.path:
    sys.path.insert(0, str(CNG_DIR))

import cng_receipts  # noqa: E402

VALIDATOR_SCRIPT = CNG_DIR / "validate-canonical-artifacts.py"
SPEC = importlib.util.spec_from_file_location("validate_canonical_artifacts", VALIDATOR_SCRIPT)
assert SPEC and SPEC.loader
VALIDATOR = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VALIDATOR)


def _build_context_envelope(candidate_sha: str, harness_sha: str) -> tuple[tuple[str, str, str], dict]:
    identity = ("geoparquet", "feature-read", "GDAL")
    assignment = VALIDATOR.GOVERNED_ASSIGNMENTS[identity]
    row = {
        "capability_key": assignment.capability_key,
        "surface": identity[0],
        "operation": identity[1],
        "canonical_client": identity[2],
        "client_version": assignment.version,
        "client_lane": assignment.lane,
        "deployment_target": cng_receipts.DEPLOYMENT_TARGET,
        "fixture_revision": "docker/cng/seed.sql@{source_sha}",
        "contract_revision": assignment.contract_revision,
        "auth_policy_revision": cng_receipts.AUTH_POLICY_REVISION,
        "scenario_facets": list(assignment.facets),
        "maturity": "ga",
        "required_tier": "ga",
    }
    envelope = {
        "schema": "honua.protocol-producer-context/v1",
        "requirements_revision": "rev-1",
        "producer": cng_receipts.PRODUCER,
        "producer_source_sha": harness_sha,
        "candidate": {
            "source_sha": candidate_sha,
            "image_digest": "sha256:" + "3" * 64,
            "cut_at": "2026-12-21T00:00:00Z",
        },
        "requirements": [row],
    }
    return identity, envelope


class CngFixtureRevisionTests(unittest.TestCase):
    def test_workflow_and_harness_bind_fixture_revision_to_source_sha(self):
        workflow = (REPO_ROOT / ".github" / "workflows" / "cng-conformance.yml").read_text(
            encoding="utf-8"
        )
        harness = (CNG_DIR / "run-cng-conformance.sh").read_text(encoding="utf-8")
        self.assertIn('--fixture-revision "docker/cng/seed.sql@$source_sha"', workflow)
        self.assertNotIn('--fixture-revision "docker/cng/seed.sql@$harness_sha"', workflow)
        self.assertIn('CNG_SEED_FILE="${HONUA_CNG_SOURCE_ROOT:-$REPO_ROOT}/docker/cng/seed.sql"', harness)

    def test_candidate_mode_requires_fixture_revision_at_source_sha(self):
        candidate_sha = "1" * 40
        harness_sha = "2" * 40
        digest = "sha256:" + "3" * 64
        cut_at = "2026-12-21T00:00:00Z"
        identity, envelope = _build_context_envelope(candidate_sha, harness_sha)
        with tempfile.TemporaryDirectory() as tmp:
            ctx = Path(tmp) / "ctx.json"
            ctx.write_text(json.dumps(envelope), encoding="utf-8")
            matched = cng_receipts.load_requirements(
                ctx,
                cng_receipts.Candidate(
                    candidate_sha, harness_sha, digest, cut_at, f"docker/cng/seed.sql@{candidate_sha}"
                ),
                VALIDATOR.GOVERNED_ASSIGNMENTS,
            )
            self.assertIn(identity, matched)
            with self.assertRaises(ValueError):
                cng_receipts.load_requirements(
                    ctx,
                    cng_receipts.Candidate(
                        candidate_sha, harness_sha, digest, cut_at, f"docker/cng/seed.sql@{harness_sha}"
                    ),
                    VALIDATOR.GOVERNED_ASSIGNMENTS,
                )


if __name__ == "__main__":
    unittest.main()
