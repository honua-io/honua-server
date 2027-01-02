from __future__ import annotations

import subprocess

import pytest

from honua_customcode_harness.sourcefetch import (
    SourceFetchError,
    clone_pinned,
)

GOOD_SHA = "b" * 40


class FakeGit:
    """Records git invocations and returns canned rev-parse output."""

    def __init__(self, head_sha: str, *, fail_on=None):
        self.head_sha = head_sha
        self.calls: list[list[str]] = []
        self.timeouts: list[float | None] = []
        self._fail_on = fail_on or set()

    def __call__(self, cmd, **kwargs):
        args = cmd[1:]  # drop leading "git"
        self.calls.append(args)
        self.timeouts.append(kwargs.get("timeout"))
        verb = args[0]
        if verb in self._fail_on:
            return subprocess.CompletedProcess(cmd, 1, stdout="", stderr=f"{verb} boom")
        stdout = self.head_sha if verb == "rev-parse" else ""
        return subprocess.CompletedProcess(cmd, 0, stdout=stdout, stderr="")


def test_clone_pinned_verifies_head_matches(tmp_path) -> None:
    git = FakeGit(head_sha=GOOD_SHA)
    dest = clone_pinned("https://x/repo.git", GOOD_SHA, tmp_path / "src", runner=git)
    assert dest.exists()
    verbs = [c[0] for c in git.calls]
    assert "init" in verbs
    assert "fetch" in verbs
    assert "checkout" in verbs
    assert "rev-parse" in verbs


def test_clone_pinned_rejects_non_sha(tmp_path) -> None:
    git = FakeGit(head_sha=GOOD_SHA)
    with pytest.raises(SourceFetchError, match="non-SHA"):
        clone_pinned("https://x/repo.git", "main", tmp_path / "src", runner=git)
    # git must never be invoked for a bad ref.
    assert git.calls == []


def test_clone_pinned_fails_when_head_mismatches(tmp_path) -> None:
    # Remote resolved the SHA to a different commit -> hard fail.
    git = FakeGit(head_sha="c" * 40)
    with pytest.raises(SourceFetchError, match="verification failed"):
        clone_pinned("https://x/repo.git", GOOD_SHA, tmp_path / "src", runner=git)


def test_clone_pinned_falls_back_when_fetch_by_sha_unsupported(tmp_path) -> None:
    # First fetch (by sha) fails; fallback path still gets to checkout/verify.
    class FlakyGit(FakeGit):
        def __init__(self, head_sha):
            super().__init__(head_sha)
            self._sha_fetch_failed = False

        def __call__(self, cmd, **kw):
            args = cmd[1:]
            if args[0] == "fetch" and not self._sha_fetch_failed:
                self._sha_fetch_failed = True
                self.calls.append(args)
                return subprocess.CompletedProcess(cmd, 128, stdout="", stderr="no allowReachableSHA1")
            return super().__call__(cmd, **kw)

    git = FlakyGit(head_sha=GOOD_SHA)
    dest = clone_pinned("https://x/repo.git", GOOD_SHA, tmp_path / "src", runner=git)
    assert dest.exists()
    # Should have retried fetch after the sha-fetch failure.
    fetch_calls = [c for c in git.calls if c[0] == "fetch"]
    assert len(fetch_calls) >= 2


def test_clone_pinned_passes_timeout_to_git(tmp_path, monkeypatch) -> None:
    monkeypatch.setenv("HONUA_GIT_TIMEOUT_SECONDS", "42.0")
    git = FakeGit(head_sha=GOOD_SHA)
    clone_pinned("https://x/repo.git", GOOD_SHA, tmp_path / "src", runner=git)
    assert git.timeouts
    assert all(timeout == 42.0 for timeout in git.timeouts)


def test_clone_pinned_translates_timeout_expired_without_fallback(tmp_path, monkeypatch) -> None:
    monkeypatch.setenv("HONUA_GIT_TIMEOUT_SECONDS", "1.5")
    fetch_calls: list[list[str]] = []

    def timeout_runner(cmd, **kwargs):
        args = cmd[1:]
        if args[0] == "fetch":
            fetch_calls.append(args)
            raise subprocess.TimeoutExpired(cmd, kwargs.get("timeout"))
        return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

    with pytest.raises(SourceFetchError, match="timed out"):
        clone_pinned("https://x/repo.git", GOOD_SHA, tmp_path / "src", runner=timeout_runner)
    assert len(fetch_calls) == 1
