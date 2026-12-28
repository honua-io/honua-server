"""Production process-launch hardening and lock-free signal helpers."""

from __future__ import annotations

import os
import signal
import subprocess
import sys
import threading
from collections.abc import Callable, Iterator, Mapping
from contextlib import contextmanager
from pathlib import Path
from typing import Any

from .context import (
    Artifact,
    CancellationToken,
    validate_artifact_name,
    validate_artifact_path,
)
from .events import EVENTS_FILE_NAME, EVENTS_PATH_ENV

ALLOWED_AWS_VARS: frozenset[str] = frozenset({
    "AWS_REGION",
    "AWS_DEFAULT_REGION",
    "AWS_EC2_METADATA_DISABLED",
    "AWS_BATCH_JOB_ID",
    "AWS_BATCH_JOB_ATTEMPT",
    "AWS_BATCH_CE_NAME",
    "AWS_BATCH_JQ_NAME",
    "AWS_BATCH_JOB_MAIN_NODE_INDEX",
    "AWS_EXECUTION_ENV",
})

SAFE_CHILD_ENV_VARS: frozenset[str] = frozenset({
    "PATH",
    "LANG",
    "LC_ALL",
    "TZ",
    "GDAL_DATA",
    "PROJ_LIB",
    "LD_LIBRARY_PATH",
    "PYTHONUNBUFFERED",
    "PYTHONDONTWRITEBYTECODE",
    "PYTHONPATH",
    "CURL_CA_BUNDLE",
    "SSL_CERT_FILE",
    "GDAL_NUM_THREADS",
    "GDAL_DISABLE_READDIR_ON_OPEN",
    "GDAL_HTTP_MAX_REDIRECTS",
    "GDAL_PAM_ENABLED",
    "CPL_VSIL_CURL_ALLOWED_EXTENSIONS",
    "CUDA_VISIBLE_DEVICES",
    "NVIDIA_VISIBLE_DEVICES",
    "NVIDIA_DRIVER_CAPABILITIES",
})

DEFAULT_WORKDIR = Path("/work/out")


def is_running_as_root() -> bool:
    """Return True when the current POSIX process effective UID is root (0)."""
    geteuid = getattr(os, "geteuid", None)
    return bool(callable(geteuid) and geteuid() == 0)


def find_forbidden_env(env: Mapping[str, str]) -> list[str]:
    """Return sorted forbidden infrastructure credential variable names."""
    allowed_aws = set(ALLOWED_AWS_VARS)
    if env.get("AWS_NO_SIGN_REQUEST", "").upper() in {"YES", "TRUE", "1"}:
        allowed_aws.add("AWS_NO_SIGN_REQUEST")
    return sorted(
        name for name in env
        if (name.startswith("AWS_") and name not in allowed_aws)
        or name.startswith(("AZURE_", "GOOGLE_", "VAULT_"))
        or name == "CLOUDSDK_CONFIG"
    )


def default_isolated_events_path(workdir: Path) -> Path:
    """Choose a harness-owned journal path outside the user-writable workdir."""
    parent = workdir.parent
    if parent == workdir:
        return Path("/tmp/.honua-harness") / EVENTS_FILE_NAME
    return parent / ".honua-harness" / EVENTS_FILE_NAME


def build_child_env(env: Mapping[str, str]) -> dict[str, str]:
    """Construct the strict allowlisted environment for the worker process."""
    child_env = {
        name: value for name, value in env.items()
        if name in SAFE_CHILD_ENV_VARS or name.startswith(("CUSTOMCODE_", "HONUA_"))
    }
    if env.get("AWS_NO_SIGN_REQUEST", "").upper() in {"YES", "TRUE", "1"}:
        child_env["AWS_NO_SIGN_REQUEST"] = "YES"
    child_env["AWS_EC2_METADATA_DISABLED"] = "true"
    if not child_env.get(EVENTS_PATH_ENV):
        workdir = Path(child_env.get("HONUA_CUSTOMCODE_WORKDIR") or str(DEFAULT_WORKDIR))
        child_env[EVENTS_PATH_ENV] = str(default_isolated_events_path(workdir))
    return child_env


def validate_staged_artifacts(artifacts: tuple[Artifact, ...], workdir: Path) -> None:
    """Re-verify artifact names, paths, symlinks, and sizes immediately before upload."""
    for artifact in artifacts:
        validate_artifact_name(artifact.name)
        _, actual_size = validate_artifact_path(artifact.path, workdir)
        if actual_size != artifact.size_bytes:
            raise ValueError(f"Artifact {artifact.name!r} changed size after registration.")


@contextmanager
def cancellation_signals(
    token: CancellationToken,
    received_signals: list[int],
) -> Iterator[None]:
    """Install a lock-free, I/O-free SIGTERM/SIGINT handler and restore on exit."""
    if threading.current_thread() is not threading.main_thread():
        yield
        return

    def _handler(signum: int, _frame: Any) -> None:
        received_signals.append(signum)
        token.cancel()

    previous: dict[int, Any] = {}
    for signum in (signal.SIGTERM, signal.SIGINT):
        previous[signum] = signal.getsignal(signum)
        signal.signal(signum, _handler)
    try:
        yield
    finally:
        for signum, handler in previous.items():
            signal.signal(signum, handler)


def _run_sanitized_subprocess(child_env: dict[str, str]) -> int:
    for key in list(os.environ):
        if key not in child_env:
            os.environ.pop(key, None)
    pending: list[subprocess.Popen[Any]] = []

    def _forward(signum: int, _frame: Any) -> None:
        if pending and pending[0].poll() is None:
            pending[0].send_signal(signum)

    signal.signal(signal.SIGTERM, _forward)
    signal.signal(signal.SIGINT, _forward)
    child = subprocess.Popen(
        [sys.executable, "-m", "honua_customcode_harness", "--credential-free-child"],
        env=child_env,
    )
    pending.append(child)
    rc = child.wait()
    return 128 + (-rc) if rc < 0 else rc


def launch_production(
    args: list[str],
    run_child: Callable[[], int],
    exit_harness_error: int,
) -> int:
    """Validate container invariants, scrub PID 1 env via execve, and run child."""
    if is_running_as_root():
        print("Custom-code launch refused: running as root is forbidden.", file=sys.stderr)
        return exit_harness_error
    if find_forbidden_env(os.environ):
        print(
            "Custom-code launch refused: infrastructure credential environment is forbidden.",
            file=sys.stderr,
        )
        return exit_harness_error
    if args == ["--credential-free-child"]:
        return run_child()
    if args:
        print("Unknown custom-code launch arguments.", file=sys.stderr)
        return exit_harness_error
    child_env = build_child_env(os.environ)
    if os.name == "posix":
        os.execve(
            sys.executable,
            [sys.executable, "-m", "honua_customcode_harness", "--credential-free-child"],
            child_env,
        )
    return _run_sanitized_subprocess(child_env)
