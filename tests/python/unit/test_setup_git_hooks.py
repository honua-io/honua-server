"""Regression tests for git worktrees and core.hooksPath in setup-git-hooks.sh."""
from __future__ import annotations

import os
import shutil
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SETUP_SCRIPT = ROOT / "scripts/hooks/setup-git-hooks.sh"
PRE_PUSH_SOURCE = ROOT / "scripts/hooks/pre-push"


def _stage_repo(target: Path) -> None:
    (target / "Honua.sln").write_text("", encoding="utf-8")
    hooks = target / "scripts/hooks"
    hooks.mkdir(parents=True)
    shutil.copy2(SETUP_SCRIPT, hooks / "setup-git-hooks.sh")
    shutil.copy2(PRE_PUSH_SOURCE, hooks / "pre-push")
    ci = target / "scripts/ci"
    ci.mkdir(parents=True)
    pre_pr = ci / "pre-pr-check.sh"
    pre_pr.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")


def _git(cwd: Path, *args: str) -> str:
    return subprocess.run(
        ["git", *args],
        cwd=cwd,
        check=True,
        capture_output=True,
        text=True,
    ).stdout.strip()


class SetupGitHooksTests(unittest.TestCase):
    def test_installs_hook_inside_linked_worktree(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            main_repo = Path(tmp) / "main"
            worktree = Path(tmp) / "linked"
            main_repo.mkdir()
            _git(main_repo, "init", "-b", "main")
            _git(main_repo, "config", "user.name", "Fixture")
            _git(main_repo, "config", "user.email", "fixture@example.test")
            _git(main_repo, "config", "commit.gpgsign", "false")
            _stage_repo(main_repo)
            _git(main_repo, "add", ".")
            _git(main_repo, "commit", "-m", "initial")
            _git(main_repo, "worktree", "add", "-b", "feature", str(worktree))
            self.assertTrue((worktree / ".git").is_file())

            proc = subprocess.run(
                ["bash", "scripts/hooks/setup-git-hooks.sh"],
                cwd=worktree,
                input="y\n",
                capture_output=True,
                text=True,
                timeout=10,
            )
            self.assertEqual(0, proc.returncode, proc.stdout + proc.stderr)
            hook = main_repo / ".git/hooks/pre-push"
            self.assertTrue(hook.is_file())
            self.assertTrue(bool(hook.stat().st_mode & stat.S_IXUSR))
            self.assertEqual(PRE_PUSH_SOURCE.read_bytes(), hook.read_bytes())

    def test_installs_hook_into_custom_core_hooks_path(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            custom_hooks = Path(tmp) / "custom-hooks"
            repo.mkdir()
            _git(repo, "init", "-b", "main")
            _git(repo, "config", "core.hooksPath", str(custom_hooks))
            _stage_repo(repo)

            proc = subprocess.run(
                ["bash", "scripts/hooks/setup-git-hooks.sh"],
                cwd=repo,
                input="y\n",
                capture_output=True,
                text=True,
                timeout=10,
            )
            self.assertEqual(0, proc.returncode, proc.stdout + proc.stderr)
            hook = custom_hooks / "pre-push"
            self.assertTrue(hook.is_file())
            self.assertTrue(bool(hook.stat().st_mode & stat.S_IXUSR))
            self.assertFalse((repo / ".git/hooks/pre-push").exists())

    def test_rejects_non_git_directory(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp) / "plain"
            directory.mkdir()
            _stage_repo(directory)
            env = {**os.environ, "GIT_CEILING_DIRECTORIES": str(tmp)}
            proc = subprocess.run(
                ["bash", "scripts/hooks/setup-git-hooks.sh"],
                cwd=directory,
                env=env,
                input="y\n",
                capture_output=True,
                text=True,
                timeout=10,
            )
            self.assertNotEqual(0, proc.returncode)
            self.assertIn("Not in a git repository", proc.stdout + proc.stderr)


if __name__ == "__main__":
    unittest.main()
