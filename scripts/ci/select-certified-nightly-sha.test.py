#!/usr/bin/env python3
"""Offline tests for select-certified-nightly-sha.py.

No network: every GitHub read is answered from an in-memory recording shaped like the REST
payloads the resolver reads (commits, actions/runs?head_sha=, commits/<sha>/check-runs). The
live-repository cases read the real .github/workflows/ci.yml, so a lane renamed or dropped
there fails here as well as in the nightly self-test step.
"""

from __future__ import annotations

import importlib.util
import io
import sys
import unittest
import zipfile
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

SCRIPT = Path(__file__).with_name("select-certified-nightly-sha.py")
SPEC = importlib.util.spec_from_file_location("select_certified_nightly_sha", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

from routed_certification import RECEIPT_ARTIFACT, RECEIPT_FILE, Receipt

REPO_ROOT = Path(__file__).resolve().parents[2]
CI = ".github/workflows/ci.yml"
REPOSITORY = "honua-io/honua-server"
# honua-release certification/full-matrix-checks.yaml requires exactly these check-run names.
# Server CI additionally verifies independent full formatting. The shared release
# lane contract is unchanged; CI Gate still covers this required server lane.
RESOLVER_LANES = ["Build & Format Check", ".NET Foundation Tests", "Python Integration Tests",
                  "Test Suite Summary", "CI Gate"]
INHERITED_LANES = frozenset({"Build & Format Check", "Python Integration Tests"})
ARTIFACT_ID_OFFSET = 500000


def sha(seed: str) -> str:
    return (seed * 40)[:40]


class Recording:
    """A fake `gh api` answering the selector's reads from per-sha fixtures."""

    def __init__(self, trunk: list[str], merged: dict[str, list[str]] | None = None) -> None:
        """`trunk` is the first-parent chain, newest first; `merged` maps a merge commit to its branch commits."""
        self.trunk = trunk
        self.listing: list[dict] = []
        for index, commit in enumerate(trunk):
            mainline = [{"sha": parent} for parent in trunk[index + 1:index + 2]]
            branch = (merged or {}).get(commit, [])
            self.listing.append({"sha": commit, "parents": mainline + [{"sha": tip} for tip in branch[:1]]})
            for position, branch_commit in enumerate(branch):
                parent = branch[position + 1:position + 2] or trunk[index + 1:index + 2]
                self.listing.append({"sha": branch_commit, "parents": [{"sha": parent_sha} for parent_sha in parent]})
        self.runs: dict[str, list[dict]] = {s: [] for s in trunk}
        self.checks: dict[str, list[dict]] = {s: [] for s in trunk}
        self.calls: list[str] = []
        self.receipts: dict[int, Receipt] = {}
        self.ranges: dict[tuple[str, str], list[str]] = {}
        self._ids = iter(range(1000, 100000))

    def run(self, commit: str, *, event="workflow_dispatch", status="completed", conclusion="success",
            updated="2026-10-04T05:00:00Z", path=CI, lanes=None, skipped=(), failed=()) -> int:
        run_id = next(self._ids)
        self.runs[commit].append({"id": run_id, "path": path, "event": event, "status": status,
                                  "conclusion": conclusion if status == "completed" else None,
                                  "head_sha": commit, "updated_at": updated,
                                  "html_url": f"https://github.com/{REPOSITORY}/actions/runs/{run_id}"})
        for lane in RESOLVER_LANES if lanes is None else lanes:
            result = "skipped" if lane in skipped else "failure" if lane in failed else "success"
            self.check(commit, run_id, lane, result)
        return run_id

    def retitle(self, commit: str, run_id: int, title: str) -> None:
        next(row for row in self.runs[commit] if row["id"] == run_id)["display_title"] = title

    def routed(self, commit: str, inherited_sha: str, inherited_run: int, **run) -> int:
        """A routed run with its receipt; `paths` sets the range and `skipped` the inherited lanes."""
        paths = run.pop("paths", ("tests/python/test_example.py", "scripts/ci/example.py"))
        skipped = run.setdefault("skipped", INHERITED_LANES)
        run_id = self.run(commit, **run)
        self.retitle(commit, run_id, f"CI routed {inherited_sha[:12]}..{commit[:12]}")
        self.ranges[(inherited_sha, commit)] = list(paths)
        self.receipts[run_id] = Receipt(run_id, commit, inherited_run, inherited_sha, sorted(paths), sorted(skipped))
        return run_id

    def download(self, path: str) -> bytes:
        self.calls.append(path)
        run_id = int(path.split("/")[-2]) - ARTIFACT_ID_OFFSET
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as bundle:
            bundle.writestr(RECEIPT_FILE, self.receipts[run_id].to_json())
        return archive.getvalue()

    def check(self, commit: str, run_id: int, name: str, conclusion: str, status="completed") -> None:
        self.checks[commit].append({
            "id": next(self._ids), "name": name, "status": status, "conclusion": conclusion,
            "started_at": "2026-10-04T05:00:00Z",
            "details_url": f"https://github.com/{REPOSITORY}/actions/runs/{run_id}/job/{next(self._ids)}"})

    def __call__(self, path: str) -> object:
        self.calls.append(path)
        base, _, query = path.partition("?")
        params = dict(part.split("=", 1) for part in query.split("&") if part)
        page = int(params.get("page", "1"))
        if base == f"repos/{REPOSITORY}/commits":
            return self.listing[(page - 1) * 100:page * 100]
        if base.startswith(f"repos/{REPOSITORY}/actions/workflows/") and base.endswith("/runs"):
            name = base.split("/")[5]
            rows = [r for r in self.runs.get(params["head_sha"], []) if r["path"].rsplit("/", 1)[-1] == name]
            return {"total_count": len(rows), "workflow_runs": rows[(page - 1) * 100:page * 100]}
        if base.startswith(f"repos/{REPOSITORY}/commits/") and base.endswith("/check-runs"):
            rows = self.checks.get(base.split("/")[4], [])
            return {"total_count": len(rows), "check_runs": rows[(page - 1) * 100:page * 100]}
        if base.startswith(f"repos/{REPOSITORY}/compare/"):
            commit, _, head = base.rsplit("/", 1)[1].partition("...")
            if (commit, head) in self.ranges:
                return {"status": "ahead", "files": [{"filename": name} for name in self.ranges[(commit, head)]]}
            return {"status": "ahead" if commit in self.trunk else "diverged"}
        if base.startswith(f"repos/{REPOSITORY}/actions/runs/") and base.endswith("/artifacts"):
            run_id = int(base.split("/")[5])
            assert params["name"] == RECEIPT_ARTIFACT
            rows = ([{"id": run_id + ARTIFACT_ID_OFFSET, "name": RECEIPT_ARTIFACT, "expired": False}]
                    if run_id in self.receipts else [])
            return {"total_count": len(rows), "artifacts": rows}
        raise AssertionError(f"unexpected read {path}")


def choose(recording: Recording, **kwargs):
    log: list[str] = []
    github = MODULE.GitHub(REPOSITORY, fetch=recording, download=recording.download)
    chosen, run = MODULE.select(github, branch="trunk", limit=kwargs.pop("limit", 100), workflow=CI,
                                lanes=RESOLVER_LANES, log=log.append, **kwargs)
    return chosen, run, log


class LaneListTests(unittest.TestCase):
    def test_live_ci_yml_declares_exactly_the_resolver_lanes(self) -> None:
        workflow = (REPO_ROOT / CI).read_text(encoding="utf-8")
        self.assertEqual(MODULE.certification_lanes(workflow), RESOLVER_LANES)

    def test_unknown_job_id_refuses(self) -> None:
        workflow = "env:\n  CERTIFICATION_LANE_JOBS: 'build gone'\njobs:\n  build:\n    name: Build & Format Check\n"
        with self.assertRaisesRegex(MODULE.SelectionError, "'gone'"):
            MODULE.certification_lanes(workflow)

    def test_expression_name_refuses(self) -> None:
        workflow = ("env:\n  CERTIFICATION_LANE_JOBS: 'shards'\njobs:\n  shards:\n"
                    "    name: Server Tests (${{ matrix.shard_name }})\n")
        with self.assertRaisesRegex(MODULE.SelectionError, "expression name"):
            MODULE.certification_lanes(workflow)

    def test_missing_declaration_refuses(self) -> None:
        with self.assertRaisesRegex(MODULE.SelectionError, "CERTIFICATION_LANE_JOBS"):
            MODULE.certification_lanes("env:\n  OTHER: x\njobs:\n  build:\n    name: Build\n")


class RoutedRunTests(unittest.TestCase):
    def setUp(self) -> None:
        self.head, self.base = sha("a"), sha("b")
        self.recording = Recording([self.head, self.base])
        self.full_run = self.recording.run(self.base, event="schedule")

    def test_routed_run_with_a_receipt_certifies_and_inherits_its_skipped_lanes(self) -> None:
        routed = self.recording.routed(self.head, self.base, self.full_run)
        chosen, run, _ = choose(self.recording, sha=self.head)
        self.assertEqual((chosen, run["id"]), (self.head, routed))

    def test_routed_run_without_a_receipt_never_certifies(self) -> None:
        self.recording.receipts.pop(self.recording.routed(self.head, self.base, self.full_run))
        with self.assertRaisesRegex(MODULE.SelectionError, f"no {RECEIPT_ARTIFACT} artifact"):
            choose(self.recording, sha=self.head)
        self.assertEqual(choose(self.recording)[0], self.base, "the walk falls back to the full run's sha")

    def test_routed_run_without_a_receipt_does_not_certify_even_with_every_lane_green(self) -> None:
        self.recording.receipts.pop(self.recording.routed(self.head, self.base, self.full_run, skipped=frozenset()))
        with self.assertRaisesRegex(MODULE.SelectionError, "routed run .* does not certify"):
            choose(self.recording, sha=self.head)

    def test_a_skipped_lane_the_receipt_does_not_inherit_is_not_successful(self) -> None:
        routed = self.recording.routed(self.head, self.base, self.full_run)
        receipt = self.recording.receipts[routed]
        self.recording.receipts[routed] = Receipt(routed, self.head, self.full_run, self.base,
                                                  receipt.changed_paths, ["Build & Format Check"])
        with self.assertRaisesRegex(MODULE.SelectionError, "Python Integration Tests=skipped"):
            choose(self.recording, sha=self.head)

    def test_a_failed_lane_is_never_inherited(self) -> None:
        routed = self.recording.routed(self.head, self.base, self.full_run, skipped=frozenset(),
                                       failed={"Python Integration Tests"})
        self.recording.receipts[routed] = Receipt(routed, self.head, self.full_run, self.base,
                                                  ["tests/python/a.py"], sorted(RESOLVER_LANES))
        with self.assertRaisesRegex(MODULE.SelectionError, "Python Integration Tests=failure"):
            choose(self.recording, sha=self.head)

    def test_a_runtime_path_in_the_range_refuses_the_inheritance(self) -> None:
        self.recording.routed(self.head, self.base, self.full_run,
                              paths=("tests/python/a.py", "src/Honua.Server/Program.cs"))
        with self.assertRaisesRegex(MODULE.SelectionError, "not a routable range"):
            choose(self.recording, sha=self.head)

    def test_an_uncertified_inherited_sha_refuses_the_inheritance(self) -> None:
        self.recording.runs[self.base].clear()
        red = self.recording.run(self.base, event="schedule", conclusion="failure")
        self.recording.routed(self.head, self.base, red)
        with self.assertRaisesRegex(MODULE.SelectionError, "inherited bbbbbbb is not certified"):
            choose(self.recording, sha=self.head)

    def test_the_receipt_must_name_the_deciding_run_of_the_inherited_sha(self) -> None:
        newer = self.recording.run(self.base, updated="2026-10-04T06:00:00Z")
        self.assertNotEqual(newer, self.full_run)
        self.recording.routed(self.head, self.base, self.full_run)
        with self.assertRaisesRegex(MODULE.SelectionError, f"inherited run {self.full_run} is not the deciding run"):
            choose(self.recording, sha=self.head)

    def test_a_receipt_for_another_run_is_refused(self) -> None:
        routed = self.recording.routed(self.head, self.base, self.full_run)
        receipt = self.recording.receipts[routed]
        self.recording.receipts[routed] = Receipt(routed + 1, self.head, self.full_run, self.base,
                                                  receipt.changed_paths, receipt.inherited_jobs)
        with self.assertRaisesRegex(MODULE.SelectionError, "its receipt names run"):
            choose(self.recording, sha=self.head)

    def test_a_routed_run_may_inherit_from_a_certified_routed_run(self) -> None:
        newest = sha("c")
        recording = Recording([newest, self.head, self.base])
        full_run = recording.run(self.base, event="schedule")
        middle = recording.routed(self.head, self.base, full_run)
        recording.routed(newest, self.head, middle)
        self.assertEqual(choose(recording)[0], newest)

    def test_candidates_sharing_a_chain_verify_each_receipt_once(self) -> None:
        newest = sha("c")
        recording = Recording([newest, self.head, self.base])
        full_run = recording.run(self.base, event="schedule")
        middle = recording.routed(self.head, self.base, full_run)
        recording.routed(newest, self.head, full_run)
        self.assertEqual(choose(recording)[0], self.head, "the newest names the wrong deciding run")
        middle_receipt = [call for call in recording.calls if call.endswith(f"/{middle + ARTIFACT_ID_OFFSET}/zip")]
        self.assertEqual(len(middle_receipt), 1)


class SelectionTests(unittest.TestCase):
    def test_runs_are_read_per_workflow_so_a_busy_sha_is_not_truncated(self) -> None:
        # 2026-10-31: the repo-wide listing for a sha with 1,163 runs reported total_count 0 past
        # GitHub's 1,000-result cap and the nightly refused. Other workflows' runs must not be paged.
        head = sha("e")
        recording = Recording([head])
        for _ in range(1200):
            recording.run(head, path=".github/workflows/review-gate.yml", lanes=[])
        run_id = recording.run(head)
        chosen, run, _ = choose(recording)
        self.assertEqual((chosen, run["id"]), (head, run_id))
        run_reads = [c for c in recording.calls if "/runs?" in c]
        self.assertTrue(run_reads)
        self.assertTrue(all(c.startswith(f"repos/{REPOSITORY}/actions/workflows/ci.yml/runs?") for c in run_reads),
                        run_reads)

    def test_head_without_a_completed_matrix_is_not_imaged(self) -> None:
        head, certified = sha("a"), sha("b")
        recording = Recording([head, certified])
        recording.run(head, status="in_progress")
        run_id = recording.run(certified)
        chosen, run, log = choose(recording)
        self.assertEqual(chosen, certified)
        self.assertEqual(run["id"], run_id)
        self.assertTrue(any("1 still running" in line for line in log), log)

    def test_newest_certified_sha_wins_and_the_walk_stops_there(self) -> None:
        newest, older = sha("c"), sha("d")
        recording = Recording([newest, older])
        recording.run(newest)
        recording.run(older)
        chosen, _, _ = choose(recording)
        self.assertEqual(chosen, newest)
        self.assertFalse(any(older in call for call in recording.calls), "an older sha must not be read")

    def test_newer_skipped_lane_run_supersedes_an_older_full_matrix(self) -> None:
        # 7aad613 on 2026-10-04: full run 37181115405 green, then an empty-range re-dispatch
        # 37183672893 skipped Build/Foundation/Python and concluded success.
        reverified, certified = sha("e"), sha("f")
        recording = Recording([reverified, certified])
        recording.run(reverified, updated="2026-10-04T06:00:00Z")
        recording.run(reverified, updated="2026-10-04T07:00:00Z",
                      skipped={"Build & Format Check", ".NET Foundation Tests", "Python Integration Tests"})
        recording.run(certified)
        chosen, _, log = choose(recording)
        self.assertEqual(chosen, certified)
        skip = next(line for line in log if line.strip().startswith(reverified[:7]))
        self.assertIn("lanes not successful", skip)
        self.assertIn("Build & Format Check=skipped", skip)

    def test_newer_post_merge_affected_run_never_supersedes_a_full_matrix(self) -> None:
        commit = sha("a")
        recording = Recording([commit])
        recording.run(commit, event="schedule", updated="2026-10-04T06:00:00Z")
        affected = recording.run(commit, updated="2026-10-04T07:00:00Z",
                                 skipped={"Build & Format Check", ".NET Foundation Tests", "Python Integration Tests"})
        recording.retitle(commit, affected, f"CI affected {sha('9')[:12]}..{commit[:12]}")
        chosen, run, _ = choose(recording)
        self.assertEqual(chosen, commit)
        self.assertEqual(run["event"], "schedule")

    def test_post_merge_affected_run_alone_does_not_certify(self) -> None:
        commit = sha("b")
        recording = Recording([commit])
        recording.retitle(commit, recording.run(commit), f"CI affected {sha('9')[:12]}..{commit[:12]}")
        with self.assertRaisesRegex(MODULE.SelectionError, "no completed"):
            choose(recording)

    def test_selective_run_missing_lanes_is_named(self) -> None:
        selective, certified = sha("1"), sha("2")
        recording = Recording([selective, certified])
        recording.run(selective, lanes=["Test Suite Summary", "CI Gate"])
        recording.run(certified)
        _, _, log = choose(recording)
        skip = next(line for line in log if line.strip().startswith(selective[:7]))
        self.assertIn("missing lanes ['Build & Format Check', '.NET Foundation Tests', "
                      "'Python Integration Tests']", skip)

    def test_only_schedule_and_dispatch_runs_of_ci_yml_certify(self) -> None:
        commit = sha("3")
        recording = Recording([commit])
        recording.run(commit, event="merge_group")
        recording.run(commit, path=".github/workflows/pr-gate.yml")
        with self.assertRaisesRegex(MODULE.SelectionError, "no completed"):
            choose(recording)
        recording.run(commit, event="schedule")
        self.assertEqual(choose(recording)[0], commit)

    def test_failed_run_conclusion_does_not_certify_even_with_green_lanes(self) -> None:
        commit = sha("4")
        recording = Recording([commit])
        recording.run(commit, conclusion="failure")
        with self.assertRaisesRegex(MODULE.SelectionError, "run conclusion=failure"):
            choose(recording)

    def test_latest_attempt_of_a_rerun_lane_decides(self) -> None:
        commit = sha("5")
        recording = Recording([commit])
        run_id = recording.run(commit, failed={"Python Integration Tests"})
        recording.check(commit, run_id, "Python Integration Tests", "success")
        self.assertEqual(choose(recording)[0], commit)
        recording.check(commit, run_id, "Python Integration Tests", "failure")
        with self.assertRaisesRegex(MODULE.SelectionError, "Python Integration Tests=failure"):
            choose(recording)

    def test_lanes_from_another_run_on_the_same_sha_do_not_count(self) -> None:
        commit = sha("6")
        recording = Recording([commit])
        old = recording.run(commit, updated="2026-10-04T01:00:00Z")
        recording.run(commit, updated="2026-10-04T02:00:00Z", lanes=["Test Suite Summary", "CI Gate"])
        self.assertTrue(old)
        with self.assertRaisesRegex(MODULE.SelectionError, "missing lanes"):
            choose(recording)

    def test_merged_branch_commits_do_not_spend_the_window(self) -> None:
        # A certified sha a few merges back sits hundreds of listed commits back, because the listing
        # interleaves every merge's branch commits; the window counts trunk's own commits only.
        merges = [f"{index:040x}" for index in range(1, 4)]
        certified = sha("b")
        branches = {merge: [f"{index:02x}{merge[2:]}" for index in range(0xa0, 0xa0 + 60)] for merge in merges}
        recording = Recording([*merges, certified], merged=branches)
        run_id = recording.run(certified)
        chosen, run, log = choose(recording, limit=4)
        self.assertEqual((chosen, run["id"]), (certified, run_id))
        self.assertTrue(any("Skipped 3 newer trunk commit(s)" in line for line in log), log)
        branch_commits = {commit for commits in branches.values() for commit in commits}
        self.assertFalse(any(commit in call for call in recording.calls for commit in branch_commits),
                         "a commit trunk never pointed at has no trunk run to read")

    def test_the_listing_is_not_read_past_the_window(self) -> None:
        merge, older = sha("a"), sha("b")
        branch = [f"{index:040x}" for index in range(1, 251)]
        recording = Recording([merge, older], merged={merge: branch})
        recording.run(merge, skipped={"Python Integration Tests"})
        with self.assertRaises(MODULE.SelectionError):
            choose(recording, limit=1)
        listing_reads = [call for call in recording.calls if call.startswith(f"repos/{REPOSITORY}/commits?")]
        self.assertEqual(len(listing_reads), 1, listing_reads)

    def test_an_ancestor_listed_before_its_child_is_still_walked(self) -> None:
        # The listing is ordered by commit date, so clock skew can list a grandparent first.
        head, parent, grandparent = sha("a"), sha("b"), sha("c")
        recording = Recording([head, parent, grandparent])
        recording.listing = [recording.listing[0], recording.listing[2], recording.listing[1]]
        run_id = recording.run(grandparent)
        chosen, run, log = choose(recording)
        self.assertEqual((chosen, run["id"]), (grandparent, run_id))
        self.assertTrue(any("Skipped 2 newer trunk commit(s)" in line for line in log), log)

    def test_no_qualifying_commit_fails_loudly_naming_lanes(self) -> None:
        commits = [sha(c) for c in "789"]
        recording = Recording(commits)
        for commit in commits:
            recording.run(commit, skipped={"Python Integration Tests"})
        with self.assertRaises(MODULE.SelectionError) as raised:
            choose(recording, limit=2)
        message = str(raised.exception)
        self.assertIn("no trunk commit in the newest 2", message)
        self.assertIn("Python Integration Tests=skipped", message)
        self.assertIn(commits[0][:7], message)
        self.assertNotIn(commits[2][:7], message, "the walk is bounded by --limit")

    def test_requested_sha_must_be_on_trunk_and_certified(self) -> None:
        head, certified, uncertified = sha("a"), sha("b"), sha("c")
        recording = Recording([head, certified, uncertified])
        recording.run(head)
        recording.run(certified)
        recording.run(uncertified, skipped={"CI Gate"})
        self.assertEqual(choose(recording, sha=certified)[0], certified)
        with self.assertRaisesRegex(MODULE.SelectionError, "is not certified"):
            choose(recording, sha=uncertified)
        with self.assertRaisesRegex(MODULE.SelectionError, "not on trunk"):
            choose(recording, sha=sha("f"))
        with self.assertRaisesRegex(MODULE.SelectionError, "40-hex"):
            choose(recording, sha="ff5f567")

    def test_main_writes_outputs_and_names_the_certifying_run(self) -> None:
        commit = sha("d")
        recording = Recording([commit])
        run_id = recording.run(commit)
        original = MODULE.GitHub.__init__

        def recorded(self, repository, fetch=None):
            original(self, repository, fetch=recording)

        import os
        import tempfile
        with tempfile.TemporaryDirectory() as scratch:
            output = Path(scratch) / "output"
            previous = os.environ.get("GITHUB_OUTPUT")
            os.environ["GITHUB_OUTPUT"] = str(output)
            MODULE.GitHub.__init__ = recorded
            cwd = os.getcwd()
            os.chdir(REPO_ROOT)  # --workflow is repo-relative: it is also the runs' `path`
            stdout = io.StringIO()
            try:
                with redirect_stdout(stdout), redirect_stderr(io.StringIO()):
                    code = MODULE.main(["--repository", REPOSITORY, "--workflow", CI])
            finally:
                os.chdir(cwd)
                MODULE.GitHub.__init__ = original
                if previous is None:
                    os.environ.pop("GITHUB_OUTPUT", None)
                else:
                    os.environ["GITHUB_OUTPUT"] = previous
            self.assertEqual(code, 0)
            self.assertIn(f"Selected {commit} (nightly-{commit[:7]}), certified by", stdout.getvalue())
            self.assertIn(str(run_id), stdout.getvalue())
            written = dict(line.split("=", 1) for line in output.read_text().splitlines())
            self.assertEqual(written["sha"], commit)
            self.assertEqual(written["sha7"], commit[:7])
            self.assertEqual(written["run_id"], str(run_id))


if __name__ == "__main__":
    unittest.main(verbosity=2)
