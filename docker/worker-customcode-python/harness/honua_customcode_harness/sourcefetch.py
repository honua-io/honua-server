"""Clone + pin user code at an exact git SHA, then verify the checkout.

The harness only ever runs code at a fully-pinned 40-hex SHA. After fetching we
``git rev-parse HEAD`` and assert it equals the requested SHA — so a malicious
or misconfigured remote that resolves a ref to a different commit fails hard
instead of silently running unexpected code.
"""

from __future__ import annotations

import subprocess
from collections.abc import Sequence
from pathlib import Path

from .jobspec import is_valid_git_sha


DEFAULT_GIT_TIMEOUT_SECONDS = 300.0


class SourceFetchError(RuntimeError):
    """Raised when cloning/checkout/verification of user code fails."""


def _run_git(
    args: Sequence[str],
    *,
    cwd: Path | None = None,
    runner=subprocess.run,
    timeout: float = DEFAULT_GIT_TIMEOUT_SECONDS,
) -> str:
    """Run a git command, returning stdout. Raises SourceFetchError on failure.

    ``runner`` is injectable so tests can stub git without a real binary.
    """
    cmd = ["git", *args]
    try:
        proc = runner(
            cmd,
            cwd=str(cwd) if cwd else None,
            capture_output=True,
            text=True,
            check=False,
            timeout=timeout,
        )
    except subprocess.TimeoutExpired as exc:
        raise SourceFetchError(
            f"git {' '.join(args)} timed out after {exc.timeout}s"
        ) from exc
    if proc.returncode != 0:
        raise SourceFetchError(
            f"git {' '.join(args)} failed ({proc.returncode}): {proc.stderr.strip()}"
        )
    return (proc.stdout or "").strip()


def clone_pinned(
    repo_url: str,
    git_ref: str,
    dest: Path,
    *,
    runner=subprocess.run,
    timeout: float = DEFAULT_GIT_TIMEOUT_SECONDS,
) -> Path:
    """Clone ``repo_url`` and check out exactly ``git_ref`` (a 40-hex SHA).

    Strategy: shallow ``init`` + ``fetch --depth 1 <sha>`` + ``checkout <sha>``.
    A direct fetch of the SHA keeps the download minimal and works whether or not
    the host allows fetch-by-sha (we fall back to a shallow clone if it does
    not). Finally assert ``rev-parse HEAD == sha``.
    """
    if not is_valid_git_sha(git_ref):
        # Defense-in-depth: never pass an unvalidated ref to git.
        raise SourceFetchError(
            f"refusing to fetch non-SHA git_ref {git_ref!r} (must be 40-hex)."
        )

    dest.mkdir(parents=True, exist_ok=True)
    _run_git(["init", "--quiet"], cwd=dest, runner=runner, timeout=timeout)
    _run_git(["remote", "add", "origin", repo_url], cwd=dest, runner=runner, timeout=timeout)

    try:
        _run_git(
            ["fetch", "--depth", "1", "origin", git_ref],
            cwd=dest,
            runner=runner,
            timeout=timeout,
        )
    except SourceFetchError as exc:
        if isinstance(exc.__cause__, subprocess.TimeoutExpired):
            raise
        # Some hosts disable uploadpack.allowReachableSHA1InWant; fall back to a
        # shallow clone of the default branch + an unshallow-by-SHA fetch.
        _run_git(["fetch", "--depth", "1", "origin"], cwd=dest, runner=runner, timeout=timeout)
        _run_git(["fetch", "--depth", "50", "origin"], cwd=dest, runner=runner, timeout=timeout)

    _run_git(["checkout", "--quiet", "--detach", git_ref], cwd=dest, runner=runner, timeout=timeout)

    head = _run_git(["rev-parse", "HEAD"], cwd=dest, runner=runner, timeout=timeout)
    if head != git_ref:
        raise SourceFetchError(
            f"checkout verification failed: HEAD is {head!r} but expected {git_ref!r}."
        )
    return dest
