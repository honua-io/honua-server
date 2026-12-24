#!/usr/bin/env python3
"""Offline tests for prune-dev-images.py and dev-image.yml's wiring."""

from __future__ import annotations

import datetime as dt
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import yaml

SCRIPT = Path(__file__).with_name("prune-dev-images.py")
SPEC = importlib.util.spec_from_file_location("prune_dev_images", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

ROOT = Path(__file__).resolve().parents[2]
NOW = dt.datetime(2026, 12, 10, tzinfo=dt.timezone.utc)
FAKE_GH_RUN_LIST = """#!/usr/bin/env python3
import json, os, subprocess, sys
from urllib.parse import parse_qs, urlsplit
_, url, _, expression = sys.argv[1:]
query = {name: values[0] for name, values in parse_qs(urlsplit(url).query).items()}
size, page = int(query["per_page"]), int(query.get("page", 1))
runs = json.load(open(os.environ["RUNS"]))[(page - 1) * size:page * size]
sys.exit(subprocess.run(["jq", "-r", expression], input=json.dumps({"workflow_runs": runs}), text=True).returncode)
"""


def version(version_id: int, days_old: float, *tag_names: str) -> dict:
    stamp = (NOW - dt.timedelta(days=days_old)).isoformat().replace("+00:00", "Z")
    return {"id": version_id, "updated_at": stamp, "metadata": {"container": {"tags": list(tag_names)}}}


class PruneTests(unittest.TestCase):
    def test_dev_images_older_than_seven_days_are_pruned_with_their_architecture_images(self):
        versions = [version(1, 8, "dev-aaaaaaa"), version(2, 8, "dev-aaaaaaa-amd64"),
                    version(3, 8, "dev-aaaaaaa-arm64"), version(4, 1, "dev-bbbbbbb")]
        self.assertEqual([v["id"] for v in MODULE.prunable(versions, NOW)], [1, 2, 3])

    def test_recent_dev_images_are_kept(self):
        self.assertEqual(MODULE.prunable([version(1, 6.9, "dev-aaaaaaa"), version(2, 0, "dev-bbbbbbb")], NOW), [])

    def test_the_newest_dev_image_is_kept_however_old(self):
        versions = [version(1, 30, "dev-aaaaaaa"), version(2, 20, "dev-bbbbbbb"), version(3, 20, "dev-bbbbbbb-arm64")]
        self.assertEqual([v["id"] for v in MODULE.prunable(versions, NOW)], [1])

    def test_an_architecture_image_without_an_index_does_not_displace_the_newest_index(self):
        versions = [version(1, 20, "dev-aaaaaaa"), version(2, 10, "dev-bbbbbbb-amd64")]
        self.assertEqual([v["id"] for v in MODULE.prunable(versions, NOW)], [2])

    def test_nightly_shared_and_untagged_versions_are_never_pruned(self):
        versions = [version(1, 90, "nightly-aot-aaaaaaa"), version(2, 90),
                    version(3, 90, "dev-aaaaaaa", "nightly-aot-aaaaaaa"), version(4, 90, "dev-aaaaaaa", "dev-bbbbbbb"),
                    version(5, 90, "dev"), version(6, 90, "dev-aaaaaaa-s390x"), version(7, 1, "dev-ccccccc")]
        self.assertEqual(MODULE.prunable(versions, NOW), [])

    def test_every_image_the_conformance_suite_has_pinned_is_kept_with_its_architecture_images(self):
        versions = [{**version(1, 30, "dev-aaaaaaa"), "name": "sha256:pinned"}, version(2, 30, "dev-aaaaaaa-amd64"),
                    {**version(3, 30, "dev-bbbbbbb"), "name": "sha256:other"}, version(4, 1, "dev-ccccccc")]
        self.assertEqual([v["id"] for v in MODULE.prunable(versions, NOW, pinned={"sha256:pinned"})], [3])

    def run_main(self, *options, returncode=0):
        """The exit status of one run over an expired, a pinned and a new image, and the versions it deleted."""
        listing = [version(1, 9, "dev-aaaaaaa"), {**version(2, 9, "dev-ccccccc"), "name": "sha256:pinned"}, version(3, 1, "dev-bbbbbbb")]
        deleted = []

        def delete(path):
            deleted.append(int(path.rsplit("/", 1)[1]))
            return subprocess.CompletedProcess([], returncode, "", "HTTP 403")

        with mock.patch.object(MODULE.gh_api, "get_json", side_effect=[listing]), \
                mock.patch.object(MODULE, "pinned_digests", return_value={"sha256:pinned"}), \
                mock.patch.object(MODULE.dt, "datetime", wraps=dt.datetime) as clock, \
                mock.patch("sys.stderr"), mock.patch("sys.stdout"):
            clock.now.return_value = NOW
            return MODULE.main(["--org", "o", "--package", "p", *options], delete=delete), deleted

    def test_only_expired_images_that_nothing_pins_are_deleted(self):
        self.assertEqual(self.run_main(), (0, [1]))

    def test_a_dry_run_deletes_nothing(self):
        self.assertEqual(self.run_main("--dry-run"), (0, []))

    def test_failed_deletions_fail_the_run(self):
        self.assertEqual(self.run_main(returncode=1), (1, [1]))


class PinnedDigestTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name) / "origin"
        self.root.mkdir()
        self.git("init", "--quiet")

    def git(self, *arguments):
        identity = ("-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false")
        subprocess.run(["git", "-C", str(self.root), *identity, *arguments], check=True, capture_output=True)

    def pin(self, digest):
        lock = self.root / MODULE.SUITE_LOCK
        lock.parent.mkdir(parents=True, exist_ok=True)
        lock.write_text(f'{{\n  "serverImage": "registry/server@{digest}",\n  "databaseImage": "db@sha256:{"d" * 64}"\n}}\n')
        self.git("add", ".")
        self.git("commit", "--quiet", "--message", "pin")

    def test_earlier_pins_count_and_the_database_does_not(self):
        digests = [f"sha256:{letter * 64}" for letter in "ab"]
        for digest in digests:
            self.pin(digest)
        self.assertEqual(MODULE.pinned_digests(self.root), set(digests))

    def pin_on_two_branches(self, digests):
        """Pins the first digest, the second on another branch and the third on the branch that is left checked out."""
        base, landed, kept = digests
        self.pin(base)
        self.git("branch", "work")
        self.git("checkout", "--quiet", "-b", "landed")
        self.pin(landed)
        self.git("checkout", "--quiet", "work")
        self.pin(kept)

    def test_a_pin_that_a_merge_dropped_counts(self):
        digests = [f"sha256:{letter * 64}" for letter in "abc"]
        self.pin_on_two_branches(digests)
        self.git("merge", "--quiet", "--strategy", "ours", "--message", "keep", "landed")
        self.assertEqual(MODULE.pinned_digests(self.root), set(digests))

    def test_a_pin_that_only_a_merge_commit_wrote_counts(self):
        *digests, resolved = [f"sha256:{letter * 64}" for letter in "abce"]
        self.pin_on_two_branches(digests)
        self.git("merge", "--quiet", "--strategy", "ours", "--no-commit", "landed")
        self.pin(resolved)
        self.assertEqual(MODULE.pinned_digests(self.root), {*digests, resolved})

    def test_unknown_pins_stop_the_run(self):
        with self.assertRaises(MODULE.PruneError):
            MODULE.pinned_digests(self.root)
        self.pin(f"sha256:{'a' * 64}")
        self.pin(f"sha256:{'b' * 64}")
        shallow = self.root.with_name("shallow")
        subprocess.run(["git", "clone", "--quiet", "--depth", "1", self.root.as_uri(), str(shallow)], check=True, capture_output=True)
        with self.assertRaises(MODULE.PruneError):
            MODULE.pinned_digests(shallow)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.workflow = yaml.load((ROOT / ".github/workflows/dev-image.yml").read_text(), Loader=yaml.BaseLoader)
        self.jobs = self.workflow["jobs"]

    def test_builds_after_each_green_trunk_affected_run_and_prunes_daily(self):
        self.assertEqual(self.workflow["on"]["workflow_run"], {"workflows": ["CI"], "types": ["completed"]})
        self.assertIn("schedule", self.workflow["on"])
        condition = self.jobs["resolve"]["if"]
        for clause in ("github.event.workflow_run.conclusion == 'success'",
                       "github.event.workflow_run.head_branch == 'trunk'",
                       "github.event.workflow_run.head_repository.full_name == github.repository",
                       "startsWith(github.event.workflow_run.display_title, 'CI affected ')",
                       "!startsWith(github.event.workflow_run.display_title, 'CI affected deferred ')"):
            self.assertIn(clause, condition)

    def test_a_newer_green_merge_supersedes_a_running_or_pending_build(self):
        # A skipped run must not cancel a qualifying build: completions get a group of their own, and
        # polls share one group that never cancels, so a poll cannot replace a running build.
        self.assertEqual(self.workflow["concurrency"]["cancel-in-progress"], "false")
        self.assertIn("github.run_id", self.workflow["concurrency"]["group"])
        self.assertEqual(self.jobs["build"]["concurrency"],
                         {"group": "dev-image-build-${{ matrix.arch }}", "cancel-in-progress": "true"})

    def test_publishers_are_authorized_and_gated_by_the_publish_environment(self):
        self.assertEqual(self.jobs["authorize-publish"]["uses"], "./.github/workflows/publish-authorization.yml")
        for name in ("build", "manifest"):
            self.assertIn("authorize-publish", self.jobs[name]["needs"])
            self.assertEqual(self.jobs[name]["environment"], "publish-images")

    def test_builds_the_aot_image_for_both_architectures_without_release_signing(self):
        build = self.jobs["build"]
        self.assertEqual({entry["arch"] for entry in build["strategy"]["matrix"]["include"]}, {"amd64", "arm64"})
        image = next(step for step in build["steps"] if str(step.get("uses", "")).startswith("docker/build-push-action@"))
        self.assertEqual(image["with"]["file"], "docker/Dockerfile.aot")
        self.assertEqual((image["with"]["provenance"], image["with"]["sbom"]), ("false", "false"))
        workflow = (ROOT / ".github/workflows/dev-image.yml").read_text()
        self.assertNotIn("attest-build-provenance", workflow)
        self.assertNotIn("nightly-candidate", workflow)
        self.assertNotIn("docker.io", workflow)

    def test_trunk_affected_runs_are_polled_because_token_dispatches_raise_no_workflow_run(self):
        crons = [entry["cron"] for entry in self.workflow["on"]["schedule"]]
        self.assertIn("*/15 * * * *", crons)
        self.assertIn("workflow_dispatch", self.workflow["on"])
        resolve = self.jobs["resolve"]
        self.assertIn("github.event.schedule != '41 5 * * *'", resolve["if"])
        self.assertEqual(resolve["outputs"]["sha"], "${{ steps.sha.outputs.sha }}")
        find = next(step for step in resolve["steps"] if step.get("id") == "sha")
        self.assertIn('startswith("CI affected ")', find["run"])
        self.assertIn('startswith("CI affected deferred ") | not', find["run"])
        self.assertIn("status=success", find["run"])

    def _resolve_polled_sha(self, runs):
        find = next(step for step in self.jobs["resolve"]["steps"] if step.get("id") == "sha")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "runs.json").write_text(json.dumps(runs))
            gh = root / "gh"
            gh.write_text(FAKE_GH_RUN_LIST)
            gh.chmod(0o755)
            env = {"PATH": f"{root}:{os.environ['PATH']}", "GITHUB_REPOSITORY": "honua-io/honua-server",
                   "RUNS": str(root / "runs.json"), "GITHUB_OUTPUT": str(root / "output"),
                   "EVENT_SHA": "", "DISPATCHED_SHA": ""}
            result = subprocess.run(["bash", "-e", "-c", find["run"]], env=env, capture_output=True, text=True)
            return result, (root / "output").read_text() if (root / "output").exists() else ""

    def test_the_poll_finds_a_green_affected_run_behind_pages_of_other_runs(self):
        def green(title, sha):
            return {"display_title": title, "head_sha": sha * 40, "head_repository": {"full_name": "honua-io/honua-server"}}

        others = [green("CI affected deferred a..b", "d")] * 230 + [green("CI full ", "f")]
        for ahead in ([], others):
            with self.subTest(ahead=len(ahead)):
                result, output = self._resolve_polled_sha([*ahead, green("CI affected a..b", "a"), green("CI affected a..b", "b")])
                self.assertEqual((result.returncode, output), (0, f"sha={'a' * 40}\n"), result.stdout + result.stderr)
        result, output = self._resolve_polled_sha(others)
        self.assertEqual((result.returncode, output), (1, ""))
        self.assertIn("no green affected trunk run to build", result.stdout)

    def test_green_affected_trunk_runs_hand_their_sha_over_by_dispatch(self):
        dispatch_input = self.workflow["on"]["workflow_dispatch"]["inputs"]["sha"]
        self.assertEqual(dispatch_input["required"], "false")
        find = next(step for step in self.jobs["resolve"]["steps"] if step.get("id") == "sha")
        self.assertEqual(find["env"]["DISPATCHED_SHA"], "${{ inputs.sha }}")
        self.assertIn("compare/trunk...${DISPATCHED_SHA}", find["run"])
        ci = yaml.load((ROOT / ".github/workflows/ci.yml").read_text(), Loader=yaml.BaseLoader)
        handoff = ci["jobs"]["dev-image-handoff"]
        self.assertEqual(handoff["needs"], "ci-gate")
        self.assertTrue(handoff["if"].startswith("always()"), "skipped CI Gate needs must not skip the hand-off")
        for clause in ("needs.ci-gate.result == 'success'", "github.ref == 'refs/heads/trunk'",
                       "inputs.selective_base != ''", "!inputs.full_ci", "!inputs.inherit_verdict_from"):
            self.assertIn(clause, handoff["if"])
        self.assertEqual(handoff["permissions"], {"actions": "write"})
        self.assertIn('gh workflow run dev-image.yml', handoff["steps"][0]["run"])
        self.assertIn('-f sha="${GITHUB_SHA}"', handoff["steps"][0]["run"])

    def test_a_published_dev_image_notifies_the_updater_named_only_by_a_secret(self):
        notify = self.jobs["notify"]
        self.assertEqual(notify["needs"], ["resolve", "manifest"])
        for clause in ("needs.resolve.outputs.published == 'false'", "vars.DEV_IMAGE_DISPATCH_EVENT != ''"):
            self.assertIn(clause, notify["if"])
        self.assertEqual(notify["permissions"], {})
        # A secret is masked in every log line; a variable would print in a step's env header.
        self.assertEqual(notify["env"], {"TARGET": "${{ secrets.DEV_IMAGE_DISPATCH_REPOSITORY }}"})
        self.assertNotIn("vars.DEV_IMAGE_DISPATCH_REPOSITORY", (ROOT / ".github/workflows/dev-image.yml").read_text())
        guard, token, send = notify["steps"]
        self.assertIn("TARGET", guard["run"])
        self.assertIn("exit 1", guard["run"])
        self.assertNotIn("if", guard)
        self.assertTrue(token["uses"].startswith("actions/create-github-app-token@"))
        self.assertEqual(token["with"]["repositories"], "${{ env.TARGET }}")
        self.assertEqual(token["with"]["permission-contents"], "write")
        self.assertEqual(send["env"]["GH_TOKEN"], "${{ steps.token.outputs.token }}")
        self.assertNotIn("TARGET", send["env"])
        self.assertIn("/dispatches", send["run"])
        for step in (token, send):
            self.assertNotIn("if", step)

        # Executing the guard script with an empty or unset TARGET must fail closed without printing a secret.
        for env in ({}, {"TARGET": ""}):
            missing = subprocess.run(["bash", "-euo", "pipefail", "-c", guard["run"]],
                                     env=env, capture_output=True, text=True)
            self.assertNotEqual(missing.returncode, 0)
            self.assertIn("DEV_IMAGE_DISPATCH_REPOSITORY", missing.stdout + missing.stderr)
        present = subprocess.run(["bash", "-euo", "pipefail", "-c", guard["run"]],
                                 env={"TARGET": "example-target"}, capture_output=True, text=True)
        self.assertEqual(present.returncode, 0)
        self.assertNotIn("example-target", present.stdout + present.stderr)

    def test_prune_keeps_seven_days(self):
        self.assertEqual(MODULE.RETENTION, dt.timedelta(days=7))
        prune = self.jobs["prune"]
        self.assertEqual(prune["if"], "github.event_name == 'schedule' && github.event.schedule == '41 5 * * *'")
        self.assertEqual(prune["permissions"], {"contents": "read", "packages": "write"})

    def test_the_prune_checkout_holds_every_file_its_self_test_reads(self):
        options = self.jobs["prune"]["steps"][0]["with"]
        self.assertEqual(options["fetch-depth"], "0")
        checkout = options["sparse-checkout"].split()
        for path in ("scripts/ci/prune-dev-images.py", "scripts/ci/gh_api.py",
                     ".github/workflows/dev-image.yml", ".github/workflows/ci.yml", MODULE.SUITE_LOCK):
            self.assertIn(path, checkout)


if __name__ == "__main__":
    unittest.main(verbosity=2)
