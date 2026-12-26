#!/usr/bin/env python3
"""Unit tests for scripts/ci/emit_rc2_rigor_proof.py."""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import emit_rc2_rigor_proof as emitter  # noqa: E402

SHA = "d" * 40
INDEX_DIGEST = "sha256:" + "a" * 64
LOCK_DIGEST = "sha256:" + "b" * 64
AMD64_DIGEST = "sha256:" + "1" * 64
ARM64_DIGEST = "sha256:" + "2" * 64
OBSERVED = "2026-11-26T01:45:00Z"


def _passing_parity_scorecard(platform_digest: str) -> dict:
    return {
        "target": {"image": f"ghcr.io/honua-io/honua-server@{platform_digest}"},
        "summary": {"passed": True, "reflection_error_count": 0, "unhandled_exceptions": 0},
        "probes": [{"name": name, "passed": True} for name in emitter.EXPECTED_AOT_PROBES],
    }


def _passing_soak_scorecard() -> dict:
    return {
        "summary": {
            "passed": True,
            "elapsed_s": 601.2,
            "total_requests": 15_000,
            "error_count": 0,
            "http_5xx_count": 0,
            "latency_ms": {"p50": 11.2, "p95": 38.4, "p99": 79.1},
            "rss": {"warmup_mean_mb": 160.0, "tail_mean_mb": 172.0, "peak_mb": 195.0},
            "per_route": {
                route: {"requests": 3000, "errors": 0, "p95_ms": 25.0}
                for route in emitter.SOAK_ROUTE_TO_WORKLOAD
            },
        }
    }


def _soak_run(architecture: str = "arm64", platform_digest: str = ARM64_DIGEST) -> emitter.SoakRun:
    return emitter.SoakRun(architecture, platform_digest, 1_073_741_824, swap_disabled=True, oom_kill_count=0)


class EmitRc2RigorProofTests(unittest.TestCase):
    def setUp(self) -> None:
        self.identity = emitter.CandidateIdentity(SHA, INDEX_DIGEST, LOCK_DIGEST, OBSERVED)

    def test_aot_multiarch_proof_emits_valid_schema(self) -> None:
        proof = emitter.build_aot_multiarch_proof(
            self.identity,
            (_passing_parity_scorecard(AMD64_DIGEST), AMD64_DIGEST),
            (_passing_parity_scorecard(ARM64_DIGEST), ARM64_DIGEST),
        )
        self.assertEqual(proof["serverSha"], SHA)
        self.assertEqual(proof["imageDigest"], INDEX_DIGEST)
        self.assertEqual(proof["architectures"]["amd64"]["platformDigest"], AMD64_DIGEST)
        self.assertEqual(proof["architectures"]["arm64"]["platformDigest"], ARM64_DIGEST)
        for flag in emitter.AOT_PROBE_FLAG_MAP:
            self.assertTrue(proof["architectures"]["amd64"][flag])

    def test_aot_multiarch_rejects_missing_probe_or_identical_digests(self) -> None:
        broken = _passing_parity_scorecard(AMD64_DIGEST)
        broken["probes"] = [p for p in broken["probes"] if p["name"] != "stac_search"]
        for scorecard in (broken, _passing_parity_scorecard(ARM64_DIGEST)):
            with self.assertRaises(ValueError):
                emitter.build_aot_multiarch_proof(
                    self.identity, (scorecard, AMD64_DIGEST), (_passing_parity_scorecard(ARM64_DIGEST), ARM64_DIGEST)
                )
        with self.assertRaises(ValueError):
            emitter.build_aot_multiarch_proof(
                self.identity,
                (_passing_parity_scorecard(AMD64_DIGEST), AMD64_DIGEST),
                (_passing_parity_scorecard(AMD64_DIGEST), AMD64_DIGEST),
            )

    def test_aot_multiarch_rejects_a_failed_uncounted_or_faulted_scorecard(self) -> None:
        for change in (
            {"unhandled_exceptions": 1},
            {"unhandled_exceptions": None},
            {"reflection_error_count": 1},
            {"reflection_error_count": None},
            {"passed": False},
        ):
            with self.subTest(change=change), self.assertRaises(ValueError):
                broken = _passing_parity_scorecard(AMD64_DIGEST)
                broken["summary"].update(change)
                emitter.build_aot_multiarch_proof(
                    self.identity, (broken, AMD64_DIGEST), (_passing_parity_scorecard(ARM64_DIGEST), ARM64_DIGEST)
                )
        uncounted = _passing_parity_scorecard(AMD64_DIGEST)
        del uncounted["summary"]["unhandled_exceptions"]
        with self.assertRaisesRegex(ValueError, "unhandled_exceptions"):
            emitter.build_aot_multiarch_proof(
                self.identity, (uncounted, AMD64_DIGEST), (_passing_parity_scorecard(ARM64_DIGEST), ARM64_DIGEST)
            )

    def test_aot_soak_proof_rejects_a_workload_that_answered_errors(self) -> None:
        faulted = _passing_soak_scorecard()
        faulted["summary"]["per_route"]["featureserver_pbf"]["errors"] = 1
        with self.assertRaisesRegex(ValueError, "featureserver-pbf|required workloads"):
            emitter.build_aot_soak_proof(self.identity, faulted, _soak_run())

    def test_aot_soak_proof_emits_valid_schema_and_fails_on_missing_workload(self) -> None:
        proof = emitter.build_aot_soak_proof(self.identity, _passing_soak_scorecard(), _soak_run())
        self.assertEqual(proof["totalRequests"], 15_000)
        self.assertTrue(proof["swapDisabled"])
        self.assertEqual(len(proof["workloadsCovered"]), 5)

        incomplete = _passing_soak_scorecard()
        del incomplete["summary"]["per_route"]["mapserver_export"]
        with self.assertRaises(ValueError):
            emitter.build_aot_soak_proof(self.identity, incomplete, _soak_run())

    def test_aot_soak_proof_names_the_soaked_platform_as_the_regression_proof_does(self) -> None:
        regression = emitter.build_aot_multiarch_proof(
            self.identity,
            (_passing_parity_scorecard(AMD64_DIGEST), AMD64_DIGEST),
            (_passing_parity_scorecard(ARM64_DIGEST), ARM64_DIGEST),
        )
        for architecture, digest in (("arm64", ARM64_DIGEST), ("amd64", AMD64_DIGEST)):
            with self.subTest(architecture=architecture):
                soak = emitter.build_aot_soak_proof(
                    self.identity, _passing_soak_scorecard(), _soak_run(architecture, digest))
                self.assertEqual(soak["architecture"], architecture)
                self.assertEqual(soak["platformDigest"], digest)
                self.assertEqual(soak["platformDigest"], regression["architectures"][architecture]["platformDigest"])

    def test_aot_soak_proof_rejects_an_unknown_architecture_or_the_index_as_platform(self) -> None:
        for run in (_soak_run("riscv64", ARM64_DIGEST), _soak_run("arm64", INDEX_DIGEST),
                    _soak_run("arm64", "sha256:short")):
            with self.subTest(run=run), self.assertRaises(ValueError):
                emitter.build_aot_soak_proof(self.identity, _passing_soak_scorecard(), run)

    def test_cli_roundtrip_writes_json_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            soak_in = root / "soak.json"
            out = root / "aot-memory-soak-proof.json"
            soak_in.write_text(json.dumps(_passing_soak_scorecard()), encoding="utf-8")
            rc = emitter.main([
                "aot-soak",
                "--server-sha", SHA,
                "--image-digest", INDEX_DIGEST,
                "--lock-digest", LOCK_DIGEST,
                "--observed-at", OBSERVED,
                "--soak-scorecard", str(soak_in),
                "--architecture", "arm64",
                "--platform-digest", ARM64_DIGEST,
                "--memory-limit-bytes", "1073741824",
                "--swap-disabled",
                "--out", str(out),
            ])
            self.assertEqual(rc, 0)
            written = json.loads(out.read_text(encoding="utf-8"))
            self.assertEqual(written["imageDigest"], INDEX_DIGEST)
            self.assertEqual((written["architecture"], written["platformDigest"]), ("arm64", ARM64_DIGEST))

    def test_postgis_upgrade_and_gis_clients_proxy_proofs(self) -> None:
        upgrade = emitter.build_postgis_upgrade_proof(self.identity, {
            "priorRcImageDigest": "sha256:" + "9" * 64,
            "preUpgradeFeatureCount": 6,
            "postUpgradeFeatureCount": 7,
            "migrationLockFailures": 0,
            "recoveredReadyHttpStatus": 200,
            "degradedStartupSurvived": True,
            "degradedInitialNotReady": True,
            "editableAfterUpgrade": True,
        })
        self.assertEqual(upgrade["postUpgradeFeatureCount"], 7)

        proxy = emitter.build_gis_clients_proxy_proof(self.identity, {
            "clients": {name: {"status": "PASS", "evidence": f"{name} ok"} for name in emitter.REQUIRED_CLIENTS},
            "corsOnErrorCodes": [400, 401, 402, 403, 429],
            **{flag: True for flag in emitter.CLIENT_PROXY_FLAGS},
        })
        self.assertEqual(proxy["corsOnErrorCodes"], [400, 401, 402, 403, 429])

    def test_gis_proxy_proof_excludes_unqualified_optional_client(self) -> None:
        clients = {
            name: {"status": "PASS", "evidence": f"{name} ok"}
            for name in emitter.REQUIRED_CLIENTS
        }
        clients["optional-client"] = {"status": "FAIL", "evidence": "could not load layer"}
        proof = emitter.build_gis_clients_proxy_proof(self.identity, {
            "clients": clients,
            "corsOnErrorCodes": sorted(emitter.REQUIRED_CORS_ERROR_CODES),
            **{flag: True for flag in emitter.CLIENT_PROXY_FLAGS},
        })
        self.assertEqual(set(proof["clients"]), emitter.REQUIRED_CLIENTS)

    def test_gis_proxy_proof_rejects_null_required_evidence(self) -> None:
        observation = {
            "clients": {
                name: {"status": "PASS", "evidence": None}
                for name in emitter.REQUIRED_CLIENTS
            },
            "corsOnErrorCodes": sorted(emitter.REQUIRED_CORS_ERROR_CODES),
            **{flag: True for flag in emitter.CLIENT_PROXY_FLAGS},
        }
        with self.assertRaisesRegex(ValueError, "did not record PASS with evidence"):
            emitter.build_gis_clients_proxy_proof(self.identity, observation)

    def test_tenant_isolation_proof_and_fail_closed(self) -> None:
        base_obs = {
            "singleTenantConsoleZero403": True,
            "platformAdminSucceeded": True,
            "singleTenantWorkflowsPassed": 7,
            "tenantAdminAllowedHostRoutes": 0,
            "crossTenantLeaks": 0,
            "multiTenantPlatformAdminRequiredRoutes": sorted(emitter.REQUIRED_HOST_ADMIN_ROUTES),
            "hiddenFieldProtocolsBlocked": sorted(emitter.REQUIRED_HIDDEN_PROTOCOLS),
        }
        tenant = emitter.build_tenant_isolation_proof(self.identity, base_obs)
        self.assertEqual(tenant["crossTenantLeaks"], 0)

        with self.assertRaises(ValueError):
            emitter.build_tenant_isolation_proof(self.identity, {**base_obs, "tenantAdminAllowedHostRoutes": 1})

    def test_verify_candidate_image_identity_requires_native_aot_label(self) -> None:
        index_raw = json.dumps({
            "manifests": [{"digest": AMD64_DIGEST, "platform": {"os": "linux", "architecture": "amd64"}}],
        }).encode("utf-8")
        aot_labels = json.dumps({"org.opencontainers.image.revision": SHA, "honua.runtime.compilation": "native-aot"})
        jit_labels = json.dumps({"org.opencontainers.image.revision": SHA, "honua.runtime.compilation": "jit"})
        with mock.patch("subprocess.check_output", side_effect=[index_raw, aot_labels]):
            emitter.verify_candidate_image_identity(SHA, INDEX_DIGEST, ("amd64", AMD64_DIGEST))
        with mock.patch("subprocess.check_output", side_effect=[index_raw, jit_labels]):
            with self.assertRaisesRegex(ValueError, "native-aot"):
                emitter.verify_candidate_image_identity(SHA, INDEX_DIGEST, ("amd64", AMD64_DIGEST))

    def test_soak_target_pairs_the_architecture_with_its_platform_digest(self) -> None:
        soak_path = Path(__file__).with_name("run-rc2-aot-soak.py")
        spec = importlib.util.spec_from_file_location("run_rc2_aot_soak", soak_path)
        assert spec and spec.loader
        soak_module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(soak_module)
        both = {"AMD64_DIGEST": AMD64_DIGEST, "ARM64_DIGEST": ARM64_DIGEST}
        self.assertEqual(
            soak_module.resolve_soak_target({**both, "SOAK_ARCH": "arm64", "SOAK_DIGEST": ARM64_DIGEST}),
            ("arm64", ARM64_DIGEST),
        )
        self.assertEqual(soak_module.resolve_soak_target({**both, "SOAK_ARCH": "amd64"}), ("amd64", AMD64_DIGEST))
        for env in ({}, {**both, "SOAK_ARCH": "arm64", "SOAK_DIGEST": AMD64_DIGEST}, {"SOAK_ARCH": "arm64"},
                    {"SOAK_DIGEST": ARM64_DIGEST}):
            with self.subTest(env=env), self.assertRaises(KeyError):
                soak_module.resolve_soak_target(env)

    def test_rc2_soak_mints_two_keys_and_passes_via_env_not_argv(self) -> None:
        soak_path = Path(__file__).with_name("run-rc2-aot-soak.py")
        spec = importlib.util.spec_from_file_location("run_rc2_aot_soak", soak_path)
        assert spec and spec.loader
        soak_module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(soak_module)
        fake_session = mock.Mock(base_url="http://127.0.0.1:8080", app_container="honua-aot-app")
        minted = ("minted-key-1", "minted-key-2")
        env = {
            "SOAK_ARCH": "amd64",
            "AMD64_DIGEST": AMD64_DIGEST,
            "GITHUB_RUN_ID": "42",
            "POSTGIS_IMAGE": "postgis/postgis:16-3.4",
            "SOAK_DURATION": "60",
            "SERVER_SHA": SHA,
            "SERVER_DIGEST": INDEX_DIGEST,
            "LOCK_DIGEST": LOCK_DIGEST,
        }
        with (
            mock.patch.dict("os.environ", env, clear=True),
            mock.patch.object(soak_module, "start_container_stack", return_value=fake_session) as start,
            mock.patch.object(soak_module, "create_soak_api_keys", return_value=minted) as create_keys,
            mock.patch.object(soak_module, "stop_container_stack"),
            mock.patch.object(soak_module, "container_was_oom_killed", return_value=False),
            mock.patch.object(soak_module, "emit_proof", return_value=0),
            mock.patch("subprocess.run") as run_proc,
        ):
            self.assertEqual(soak_module.main(), 0)
        expected_admin = "SoakAdmin-42-Aa1!"
        self.assertIn(f"HONUA_ADMIN_PASSWORD={expected_admin}", start.call_args.args[2].environment)
        create_keys.assert_called_once_with("http://127.0.0.1:8080", expected_admin, count=2)
        run_args, run_kwargs = run_proc.call_args.args[0], run_proc.call_args.kwargs
        joined_args = " ".join(run_args)
        for secret in (expected_admin, *minted):
            self.assertNotIn(secret, joined_args)
        self.assertEqual(run_kwargs["env"]["HONUA_SOAK_API_KEYS"], ",".join(minted))

    def test_create_soak_api_keys_posts_read_wildcard_with_admin_header(self) -> None:
        soak_path = Path(__file__).with_name("run-rc2-aot-soak.py")
        spec = importlib.util.spec_from_file_location("run_rc2_aot_soak", soak_path)
        assert spec and spec.loader
        soak_module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(soak_module)
        captured: list[tuple[str, str | None, dict[str, object]]] = []

        def fake_urlopen(req, timeout=15):
            captured.append((req.full_url, req.headers.get("X-api-key"), json.loads(req.data.decode("utf-8"))))
            resp = mock.MagicMock()
            resp.__enter__.return_value.read.return_value = json.dumps(
                {"data": {"key": f"key-{len(captured)}"}}
            ).encode("utf-8")
            return resp

        with mock.patch("urllib.request.urlopen", side_effect=fake_urlopen):
            keys = soak_module.create_soak_api_keys("http://127.0.0.1:8080/", "admin-secret", count=2)
        self.assertEqual(keys, ("key-1", "key-2"))
        self.assertEqual(len(captured), 2)
        for idx, (url, header, body) in enumerate(captured, start=1):
            self.assertEqual(url, "http://127.0.0.1:8080/api/v1/admin/api-keys")
            self.assertEqual(header, "admin-secret")
            self.assertEqual(body, {"name": f"aot-soak-caller-{idx}", "permissions": ["read:*"]})

if __name__ == "__main__":
    unittest.main()
