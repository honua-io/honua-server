#!/usr/bin/env python3
"""Regression checks for workflow input validation and release provenance."""

from __future__ import annotations

import json
import os
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"


def load_workflow(name: str) -> dict:
    return yaml.safe_load((WORKFLOWS / name).read_text(encoding="utf-8"))


def find_step(workflow_name: str, job_name: str, step_name: str) -> dict:
    steps = load_workflow(workflow_name)["jobs"][job_name]["steps"]
    for step in steps:
        if step.get("name") == step_name:
            return step
    raise AssertionError(f"Step {step_name!r} not found in {workflow_name}:{job_name}")


def find_step_by_id(workflow_name: str, job_name: str, step_id: str) -> dict:
    steps = load_workflow(workflow_name)["jobs"][job_name]["steps"]
    for step in steps:
        if step.get("id") == step_id:
            return step
    raise AssertionError(f"Step id {step_id!r} not found in {workflow_name}:{job_name}")


def write_executable(path: Path, content: str) -> None:
    path.write_text(content, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR)


def parse_github_output(text: str) -> dict[str, str]:
    values: dict[str, str] = {}
    lines = text.splitlines()
    idx = 0
    while idx < len(lines):
        line = lines[idx]
        if "<<" in line and ("=" not in line or line.index("<<") < line.index("=")):
            key, delim = line.split("<<", 1)
            idx += 1
            body: list[str] = []
            while idx < len(lines) and lines[idx] != delim:
                body.append(lines[idx])
                idx += 1
            values[key] = "\n".join(body)
        elif "=" in line:
            key, val = line.split("=", 1)
            values[key] = val
        idx += 1
    return values


class WorkflowInputHardeningTests(unittest.TestCase):
    def test_flaky_detection_rejects_multiline_and_unknown_shards(self) -> None:
        step = find_step_by_id("flaky-detection.yml", "plan", "plan")
        script = step["run"]
        self.assertNotIn("${{", script)

        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            output = tmp_path / "output"
            summary = tmp_path / "summary"
            base_env = {
                **os.environ,
                "IN_ITERATIONS": "2",
                "IN_SHARD_COUNT": "6",
                "IN_SHARDS": "WFS 1",
                "IN_PROJECT": "",
                "IN_FILTER": "",
                "IN_ADHOC_TIMEOUT": "45",
                "GITHUB_OUTPUT": str(output),
                "GITHUB_STEP_SUMMARY": str(summary),
            }

            bad_cases = [
                {"IN_SHARDS": "WFS 1\niterations=99"},
                {"IN_SHARDS": "WFS 1\rmatrix={}"},
                {"IN_SHARDS": "WFS 1,NotARealShard"},
                {"IN_PROJECT": "tests/a.csproj\niterations=9"},
                {"IN_FILTER": "Tier=Fast\nmatrix={}"},
            ]
            for override in bad_cases:
                output.unlink(missing_ok=True)
                res = subprocess.run(
                    ["bash", "-c", script],
                    cwd=ROOT,
                    env={**base_env, **override},
                    capture_output=True,
                    text=True,
                )
                self.assertNotEqual(res.returncode, 0, msg=f"Should reject {override}")
                self.assertFalse(output.exists(), msg=f"Should not write output for {override}")

            res = subprocess.run(
                ["bash", "-c", script],
                cwd=ROOT,
                env=base_env,
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            parsed = parse_github_output(output.read_text(encoding="utf-8"))
            self.assertEqual(parsed["window"], "explicit: WFS 1")
            self.assertEqual(parsed["iterations"], "2")
            self.assertEqual(json.loads(parsed["matrix"])["include"][0]["shard_name"], "WFS 1")
            raw_lines = output.read_text(encoding="utf-8").splitlines()
            self.assertTrue(raw_lines[0].startswith("matrix<<EOF_"))
            self.assertTrue(any(line.startswith("window<<EOF_") for line in raw_lines))

    def test_store_image_size_moves_release_stage_to_env_and_validates(self) -> None:
        step = find_step("store-image-size.yml", "measure", "Record image size and verify store and format files")
        self.assertNotIn("inputs.release_stage", step["run"])
        self.assertEqual(step["env"]["RELEASE_STAGE"], "${{ inputs.release_stage || 'rc' }}")
        script = step["run"]
        # Validate only the leading guard before docker pull runs.
        guard = script.split("docker pull", 1)[0]

        for valid in ("rc", "ga"):
            res = subprocess.run(
                ["bash", "-euo", "pipefail", "-c", guard],
                env={**os.environ, "RELEASE_STAGE": valid},
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)

        for invalid in ("", "beta", "rc; true", "ga$(id)"):
            res = subprocess.run(
                ["bash", "-euo", "pipefail", "-c", guard],
                env={**os.environ, "RELEASE_STAGE": invalid},
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0, msg=f"Should reject {invalid!r}")

    def test_rc_channel_tag_verifies_manifest_and_image_attestations(self) -> None:
        wf = load_workflow("rc-channel-tag.yml")
        move = wf["jobs"]["move"]
        self.assertEqual(move["permissions"].get("attestations"), "read")
        step = find_step_by_id("rc-channel-tag.yml", "move", "image")
        script = step["run"]

        digest = "sha256:" + ("a" * 64)
        source_sha = "b" * 40
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            bin_dir = tmp_path / "bin"
            bin_dir.mkdir()
            lock_dir = tmp_path / "lock"
            lock_dir.mkdir()
            calls_log = tmp_path / "calls.log"
            output = tmp_path / "output"

            write_executable(
                bin_dir / "gh",
                f"""#!/usr/bin/env bash
set -euo pipefail
echo "gh $*" >> "{calls_log}"
if [ "$1" = "api" ]; then
  printf '%s\\n' '{{"prerelease":true,"author":{{"login":"github-actions[bot]"}},"body":"digest {digest}"}}'
elif [ "$1" = "release" ] && [ "$2" = "download" ]; then
  printf 'components:\\n  honua-server:\\n    sha: {source_sha}\\n    digest: {digest}\\n' > "{lock_dir}/platform-manifest.yaml"
elif [ "$1" = "attestation" ] && [ "$2" = "verify" ]; then
  if [ "${{FAIL_ATTEST_TARGET:-}}" = "manifest" ] && [[ "$3" == *platform-manifest.yaml ]]; then
    exit 1
  fi
  if [ "${{FAIL_ATTEST_TARGET:-}}" = "image" ] && [[ "$3" == oci://* ]]; then
    exit 1
  fi
  exit 0
else
  exit 99
fi
""",
            )
            write_executable(
                bin_dir / "yq",
                f"""#!/usr/bin/env bash
if [[ "$*" == *".sha"* ]]; then
  printf '%s\\n' "${{FAKE_SOURCE_SHA:-{source_sha}}}"
else
  printf '%s\\n' "{digest}"
fi
""",
            )

            base_env = {
                **os.environ,
                "PATH": f"{bin_dir}:{os.environ['PATH']}",
                "LABEL": "2026.1-rc.3",
                "SOURCE": "rc-release",
                "IMAGE": "ghcr.io/honua-io/honua-server",
                "LOCK_REPOSITORY": "honua-io/honua-release",
                "GITHUB_REPOSITORY": "honua-io/honua-server",
                "GITHUB_OUTPUT": str(output),
            }

            for fail_target in ("manifest", "image"):
                output.unlink(missing_ok=True)
                res = subprocess.run(
                    ["bash", "-c", script],
                    cwd=tmp_path,
                    env={**base_env, "FAIL_ATTEST_TARGET": fail_target},
                    capture_output=True,
                    text=True,
                )
                self.assertNotEqual(res.returncode, 0, msg=f"Should fail when {fail_target} attestation fails")
                self.assertFalse(output.exists())

            output.unlink(missing_ok=True)
            res = subprocess.run(
                ["bash", "-c", script],
                cwd=tmp_path,
                env={**base_env, "FAKE_SOURCE_SHA": "not-a-sha"},
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0, msg="Should fail when manifest server sha is malformed")
            self.assertFalse(output.exists())

            calls_log.unlink(missing_ok=True)
            res = subprocess.run(
                ["bash", "-c", script],
                cwd=tmp_path,
                env=base_env,
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertEqual(output.read_text(encoding="utf-8").strip(), f"digest={digest}")
            calls = calls_log.read_text(encoding="utf-8")
            self.assertIn(
                "attestation verify lock/platform-manifest.yaml --repo honua-io/honua-release "
                "--signer-workflow honua-io/honua-release/.github/workflows/release-train.yml "
                "--source-ref refs/heads/trunk --predicate-type https://slsa.dev/provenance/v1",
                calls,
            )
            expected_regex = (
                "^https://github\\.com/honua-io/honua-server/\\.github/workflows/"
                f"nightly-container-build\\.yml@refs/(heads/trunk|tags/nightly-candidate-{source_sha[:7]})$"
            )
            self.assertIn(
                f"attestation verify oci://ghcr.io/honua-io/honua-server@{digest} --repo honua-io/honua-server "
                f"--cert-identity-regex {expected_regex} "
                f"--source-digest {source_sha} "
                "--predicate-type https://slsa.dev/provenance/v1",
                calls,
            )
            import re
            self.assertRegex(
                "https://github.com/honua-io/honua-server/.github/workflows/nightly-container-build.yml@refs/heads/trunk",
                expected_regex,
            )
            self.assertRegex(
                f"https://github.com/honua-io/honua-server/.github/workflows/nightly-container-build.yml@refs/tags/nightly-candidate-{source_sha[:7]}",
                expected_regex,
            )
            self.assertNotRegex(
                "https://github.com/honua-io/honua-server/.github/workflows/nightly-container-build.yml@refs/tags/nightly-candidate-0000000",
                expected_regex,
            )
            self.assertNotRegex(
                "https://github.com/honua-io/honua-server/.github/workflows/other.yml@refs/heads/trunk",
                expected_regex,
            )

    def test_cite_common_replaces_raw_command_with_allowlisted_modes(self) -> None:
        common = load_workflow("cite-conformance-common.yml")
        on_block = common.get("on") or common.get(True)
        inputs = on_block["workflow_call"]["inputs"]
        self.assertNotIn("validation-command", inputs)
        self.assertIn("validation-mode", inputs)

        step = find_step("cite-conformance-common.yml", "cite", "Run suite validation command")
        self.assertNotIn("${{", step["run"])
        self.assertEqual(step["env"]["VALIDATION_MODE"], "${{ inputs.validation-mode }}")

        for wf_path in sorted(WORKFLOWS.glob("*.yml")):
            self.assertNotIn(
                "validation-command",
                wf_path.read_text(encoding="utf-8"),
                msg=f"Unexpected validation-command reference in {wf_path.name}",
            )

        res = subprocess.run(
            ["bash", "-c", step["run"]],
            env={
                **os.environ,
                "VALIDATION_MODE": "unexpected-mode",
                "RESULTS_DIR": "results",
                "EXPECTED_IMAGE": "",
                "EXPECTED_SOURCE": "",
            },
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Unsupported validation-mode", res.stderr)

    def test_capacity_soak_validates_lock_ref_before_gh_api(self) -> None:
        step = find_step_by_id("capacity-soak-candidate.yml", "soak", "lock")
        guard = step["run"].split('release_sha="$(', 1)[0]

        for valid in ("trunk", "0123456789abcdef0123456789abcdef01234567"):
            res = subprocess.run(
                ["bash", "-c", guard],
                env={**os.environ, "LOCK_REF": valid},
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr)

        for invalid in ("", "main", "../tags/v1", "trunk?per_page=1", "trunk#frag", "A" * 40):
            res = subprocess.run(
                ["bash", "-c", guard],
                env={**os.environ, "LOCK_REF": invalid},
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0, msg=f"Should reject lock_ref={invalid!r}")

    def test_sdk_server_compatibility_moves_inputs_to_env_and_validates(self) -> None:
        step = find_step_by_id("sdk-server-compatibility.yml", "load-matrix", "matrix")
        self.assertNotIn("${{", step["run"])
        self.assertEqual(
            step["env"]["SERVER_CURRENT_REF"],
            "${{ github.event_name == 'workflow_dispatch' && inputs.server_current_ref || '' }}",
        )
        self.assertEqual(
            step["env"]["CURRENT_ONLY"],
            "${{ github.event_name == 'workflow_dispatch' && inputs.current_only || false }}",
        )
        guard = step["run"].split("matrix=\"$(", 1)[0]

        valid_refs = ("", "HEAD", "trunk", "release/v2026.1", "0123456789abcdef0123456789abcdef01234567")
        for ref in valid_refs:
            res = subprocess.run(
                ["bash", "-c", guard],
                env={
                    **os.environ,
                    "SDK_COMPATIBILITY_MANIFEST": "manifest.json",
                    "SERVER_CURRENT_REF": ref,
                    "CURRENT_ONLY": "true",
                },
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, f"Should accept {ref!r}: {res.stderr}")

        invalid_refs = ("-flag", "a..b", "a//b", "refs/heads/x.lock", "refs/heads/", "HEAD@{1}", "trunk;id", "trunk$(id)")
        for ref in invalid_refs:
            res = subprocess.run(
                ["bash", "-c", guard],
                env={
                    **os.environ,
                    "SDK_COMPATIBILITY_MANIFEST": "manifest.json",
                    "SERVER_CURRENT_REF": ref,
                    "CURRENT_ONLY": "false",
                },
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0, msg=f"Should reject ref={ref!r}")

        res = subprocess.run(
            ["bash", "-c", guard],
            env={
                **os.environ,
                "SDK_COMPATIBILITY_MANIFEST": "manifest.json",
                "SERVER_CURRENT_REF": "trunk",
                "CURRENT_ONLY": "yes",
            },
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(res.returncode, 0)

    def test_load_soak_nightly_moves_inputs_to_env_and_validates(self) -> None:
        step = find_step("load-soak-nightly.yml", "load-soak", "Run load/soak tests")
        self.assertNotIn("${{", step["run"])
        self.assertEqual(step["env"]["PROFILE"], "${{ github.event.inputs.profile || 'nightly' }}")
        self.assertEqual(step["env"]["DURATION"], "${{ github.event.inputs.duration || '' }}")
        guard = step["run"].split("export HONUA_PROCESS_PID", 1)[0]

        for profile in ("quick", "nightly", "soak"):
            for duration in ("", "30m", "1800", "10s", "2h", "1d", "00:30:00", "05:00"):
                res = subprocess.run(
                    ["bash", "-c", guard],
                    env={**os.environ, "PROFILE": profile, "DURATION": duration},
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(res.returncode, 0, f"Should accept {profile}/{duration}: {res.stderr}")

        for profile, duration in (
            ("invalid", ""),
            ("nightly", "0"),
            ("nightly", "0s"),
            ("nightly", "00:00"),
            ("nightly", "00:00:00"),
            ("nightly", "99:99"),
            ("nightly", "01:65"),
            ("nightly", "30m; id"),
            ("nightly", "$(id)"),
            ("nightly", "-1m"),
            ("nightly", "1:2:3:4"),
        ):
            res = subprocess.run(
                ["bash", "-c", guard],
                env={**os.environ, "PROFILE": profile, "DURATION": duration},
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(res.returncode, 0, msg=f"Should reject {profile!r}/{duration!r}")


if __name__ == "__main__":
    unittest.main()
