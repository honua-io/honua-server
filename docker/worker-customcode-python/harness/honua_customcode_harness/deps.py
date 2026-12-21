"""Restore user-declared extra dependencies.

The image already pre-installs the SDK + geospatial stack, so the common case
needs no restore. When a tool ships a ``deps_manifest`` (a requirements file
relative to the repo root), we ``pip install -r`` it into a virtual environment
the worker owns. The environment sees the pre-installed packages, so pip adds only
what they do not satisfy and never writes to the system interpreter.
"""

from __future__ import annotations

import os
import site
import subprocess
import sys
import sysconfig
import venv
from pathlib import Path

from .sandbox import strip_credential_env


DEPS_DIRECTORY_NAME = "python-deps"


class DepsRestoreError(RuntimeError):
    """Raised when restoring user-declared dependencies fails."""


def restore_requirements(
    source_root: Path,
    deps_manifest: str | None,
    *,
    runner=subprocess.run,
) -> Path | None:
    """``pip install -r <deps_manifest>`` if one is declared.

    ``deps_manifest`` is resolved relative to ``source_root`` and must stay
    inside it (no ``..`` escapes). The packages go into a virtual environment next
    to ``source_root``, outside the user's checkout. Returns its site-packages
    directory for :func:`activate_dependencies`, or ``None`` when no manifest was
    declared.
    """
    if not deps_manifest:
        return None

    manifest = _resolve_manifest(source_root, deps_manifest)
    deps_root = _create_environment(source_root.resolve().with_name(DEPS_DIRECTORY_NAME))
    _install_requirements(manifest, deps_root, runner)
    return Path(sysconfig.get_path("purelib", "venv", vars={"base": str(deps_root)}))


def _resolve_manifest(source_root: Path, deps_manifest: str) -> Path:
    manifest = (source_root / deps_manifest).resolve()
    root = source_root.resolve()
    if root != manifest and root not in manifest.parents:
        raise DepsRestoreError(
            f"deps_manifest {deps_manifest!r} escapes the source root."
        )
    if not manifest.is_file():
        raise DepsRestoreError(f"deps_manifest not found: {manifest}")
    return manifest


def _create_environment(deps_root: Path) -> Path:
    try:
        venv.create(deps_root, system_site_packages=True, clear=True, symlinks=True)
    except (OSError, subprocess.SubprocessError) as exc:
        raise DepsRestoreError(
            f"could not create the dependency environment {deps_root}: {exc}"
        ) from exc
    return deps_root


def _install_requirements(manifest: Path, deps_root: Path, runner) -> None:
    cmd = [
        sys.executable,
        "-m",
        "pip",
        "--python",
        str(deps_root / "bin" / "python"),
        "install",
        "--no-input",
        "--no-cache-dir",
        "--disable-pip-version-check",
        "-r",
        str(manifest),
    ]
    # The install runs code from the user's packages before the harness scrubs its own
    # environment, so pip gets a copy without the job credentials.
    restore_env = dict(os.environ)
    strip_credential_env(restore_env)
    proc = runner(cmd, capture_output=True, text=True, check=False, env=restore_env)
    if proc.returncode != 0:
        raise DepsRestoreError(
            f"pip install -r {manifest} failed ({proc.returncode}): "
            f"{proc.stderr.strip()[-2000:]}"
        )


def activate_dependencies(site_packages: Path) -> None:
    """Make restored packages importable ahead of the pre-installed ones.

    ``.pth`` files in ``site_packages`` can run user-supplied code, so call this only
    after the credential environment is stripped. The standard library keeps priority.
    """
    preinstalled = set(site.getsitepackages())
    existing = list(sys.path)
    site.addsitedir(str(site_packages))
    restored = [entry for entry in sys.path if entry not in existing]
    position = next(
        (index for index, entry in enumerate(existing) if entry in preinstalled),
        len(existing),
    )
    sys.path[:] = existing[:position] + restored + existing[position:]
