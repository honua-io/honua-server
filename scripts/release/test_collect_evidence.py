#!/usr/bin/env python3
"""Negative and routing tests for scripts/release/collect-evidence.sh."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("collect-evidence.sh")


def _write_json(path: Path, payload: object) -> Path:
    path.write_text(json.dumps(payload), encoding="utf-8")
    return path


def _write_ndjson(path: Path, records: list[object]) -> Path:
    path.write_text("\n".join(json.dumps(r) for r in records) + "\n", encoding="utf-8")
    return path


def _registry() -> dict[str, object]:
    return {
        "integration": [
            {"id": "server-core", "name": "Server Core", "owningRepo": "honua-server",
             "requirement": "Core passes", "workflow": "core.yml", "tier": "release"},
            {"id": "server-pending", "name": "Server Pending", "owningRepo": "honua-server",
             "requirement": "Pending suite", "refactorPending": True},
            {"id": "server-missing", "name": "Server Missing", "owningRepo": "honua-server",
             "requirement": "Required suite"},
            {"id": "console-admin", "name": "Console Admin", "owningRepo": "honua-console",
             "requirement": "Admin passes"},
        ],
        "sdk": [
            {"id": "sdk-py", "name": "Python SDK", "owningRepo": "honua-sdk-python",
             "requirement": "SDK passes"},
        ],
        "repositoryLanes": [
            {"id": "manual-lane", "name": "Manual Lane", "owningRepo": "honua-server",
             "requirement": "Manual review", "mode": "manual"},
        ],
    }


def _run(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run([str(SCRIPT), *args], capture_output=True, text=True, check=False)


class CollectEvidenceTests(unittest.TestCase):
    def test_invalid_or_missing_arguments_exit_2(self):
        with tempfile.TemporaryDirectory() as tmp:
            reg = _write_json(Path(tmp) / "reg.json", _registry())
            out = Path(tmp) / "out.json"
            cases = (
                (),
                ("--output", str(out)),
                ("--registry", str(Path(tmp) / "missing.json"), "--output", str(out)),
                ("--registry", str(reg)),
                ("--registry", str(reg), "--output", str(out), "--bogus", "1"),
            )
            for args in cases:
                with self.subTest(args=args):
                    res = _run(*args)
                    self.assertEqual(res.returncode, 2, res.stderr)

    def test_malformed_ndjson_duplicate_sdk_and_preview_profile_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            reg = _write_json(base / "reg.json", _registry())
            out = base / "out.json"

            bad_int = base / "bad-int.ndjson"
            bad_int.write_text("{not-json\n", encoding="utf-8")
            self.assertNotEqual(_run("--registry", str(reg), "--integration", str(bad_int), "--output", str(out)).returncode, 0)

            bad_sdk = base / "bad-sdk.ndjson"
            bad_sdk.write_text("{not-json\n", encoding="utf-8")
            self.assertNotEqual(_run("--registry", str(reg), "--sdk", str(bad_sdk), "--output", str(out)).returncode, 0)

            dup_sdk = _write_ndjson(base / "dup-sdk.ndjson", [
                {"id": "sdk-py", "conclusion": "success"},
                {"id": "sdk-py", "conclusion": "success"},
            ])
            dup_res = _run("--registry", str(reg), "--sdk", str(dup_sdk), "--output", str(out))
            self.assertNotEqual(dup_res.returncode, 0)
            self.assertIn("Duplicate suite receipt id", dup_res.stderr)

            preview_sdk = _write_ndjson(base / "preview-sdk.ndjson", [
                {"id": "sdk-py", "conclusion": "success", "profile": "preview-http-baseseed"},
            ])
            preview_res = _run("--registry", str(reg), "--sdk", str(preview_sdk), "--output", str(out))
            self.assertNotEqual(preview_res.returncode, 0)
            self.assertIn("preview-profile SDK receipt", preview_res.stderr)

    def test_routes_gates_lanes_and_blockers_accurately(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            reg = _write_json(base / "reg.json", _registry())
            int_ndjson = _write_ndjson(base / "int.ndjson", [
                {"id": "server-core", "conclusion": "success", "runUrl": "https://example.invalid/1", "headSha": "abc"},
                {"id": "console-admin", "conclusion": "failure"},
            ])
            sdk_ndjson = _write_ndjson(base / "sdk.ndjson", [
                {"id": "sdk-py", "conclusion": "success", "profile": "release"},
            ])
            out = base / "out.json"
            res = _run("--registry", str(reg), "--integration", str(int_ndjson),
                       "--sdk", str(sdk_ndjson), "--output", str(out))
            self.assertEqual(res.returncode, 0, res.stderr)
            evidence = json.loads(out.read_text(encoding="utf-8"))

            gates = {g["id"]: g for g in evidence["releaseGates"]}
            lanes = {item["id"]: item for item in evidence["repositoryLanes"]}
            criteria = {c["id"]: c for c in evidence["releaseLaneCriteria"]}

            self.assertEqual(set(gates), {"server-core", "server-pending", "server-missing"})
            self.assertEqual(gates["server-core"]["blockers"], [])
            self.assertEqual(gates["server-pending"]["conclusion"], "skipped")
            self.assertIn("refactor pending", gates["server-pending"]["blockers"][0]["reason"])
            self.assertEqual(gates["server-missing"]["conclusion"], "missing")
            self.assertIn("no run evidence", gates["server-missing"]["blockers"][0]["reason"])

            self.assertEqual(set(lanes), {"console-admin", "sdk-py", "manual-lane"})
            self.assertEqual(lanes["console-admin"]["conclusion"], "failure")
            self.assertIn("run concluded failure", lanes["console-admin"]["blockers"][0]["reason"])
            self.assertEqual(lanes["sdk-py"]["blockers"], [])
            self.assertEqual(lanes["manual-lane"]["conclusion"], "skipped")
            self.assertIn("manual lane evidence", lanes["manual-lane"]["blockers"][0]["reason"])

            self.assertEqual(criteria["release-candidate-image-compatibility"]["conclusion"], "missing")

    def test_compatibility_criterion_is_success_only_when_all_server_gates_pass(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            reg_data = {"integration": _registry()["integration"][:1], "sdk": [], "repositoryLanes": []}
            reg = _write_json(base / "reg.json", reg_data)
            int_ndjson = _write_ndjson(base / "int.ndjson", [{"id": "server-core", "conclusion": "success"}])
            out = base / "out.json"
            res = _run("--registry", str(reg), "--integration", str(int_ndjson), "--output", str(out))
            self.assertEqual(res.returncode, 0, res.stderr)
            criteria = {c["id"]: c for c in json.loads(out.read_text(encoding="utf-8"))["releaseLaneCriteria"]}
            self.assertEqual(criteria["release-candidate-image-compatibility"]["conclusion"], "success")

    def _generate_live_matrix(self, target: Path) -> Path:
        repo_root = Path(__file__).resolve().parents[2]
        gen = subprocess.run(
            [sys.executable, str(repo_root / "scripts/ci/generate-capability-matrix.py"), "--output", str(target)],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(gen.returncode, 0, gen.stderr)
        return target

    def test_capability_matrix_gate_passes_live_and_rejects_missing_or_unknown_ga_cells(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            live_matrix = self._generate_live_matrix(base / "capability-matrix.v1.json")
            reg = _write_json(base / "reg.json", {"integration": _registry()["integration"][:1], "sdk": [], "repositoryLanes": []})
            int_ndjson = _write_ndjson(base / "int.ndjson", [{"id": "server-core", "conclusion": "success"}])
            out = base / "out.json"
            ok = _run("--registry", str(reg), "--integration", str(int_ndjson), "--capability-matrix", str(live_matrix), "--output", str(out))
            self.assertEqual(ok.returncode, 0, ok.stderr)
            criteria = {c["id"]: c for c in json.loads(out.read_text(encoding="utf-8"))["releaseLaneCriteria"]}
            self.assertEqual(criteria["capability-ga-evidence"]["conclusion"], "success")

            broken_data = json.loads(live_matrix.read_text(encoding="utf-8"))
            wms = next(row for row in broken_data["capabilities"] if row["key"] == "serve.wms")
            wms["interop"][0]["freshness"] = {"state": "unknown", "ageDays": None, "runDate": None}
            broken_matrix = _write_json(base / "broken-matrix.json", broken_data)
            rejected = _run("--registry", str(reg), "--integration", str(int_ndjson), "--capability-matrix", str(broken_matrix), "--output", str(base / "rejected.json"))
            self.assertNotEqual(rejected.returncode, 0)
            self.assertIn("required interop cell", rejected.stderr)

            missing = _run("--registry", str(reg), "--capability-matrix", str(base / "nonexistent.json"), "--output", str(base / "missing.json"))
            self.assertNotEqual(missing.returncode, 0)


if __name__ == "__main__":
    unittest.main()
