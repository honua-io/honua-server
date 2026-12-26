"""Restore user-declared extra dependencies.

The image already pre-installs the SDK + geospatial stack, so the common case
needs no restore. When a tool ships a ``deps_manifest`` (a requirements file
relative to the repo root), we ``pip install -r`` it into a virtual environment
the worker owns. The environment sees the pre-installed packages, so pip adds only
what they do not satisfy and never writes to the system interpreter.
"""

from __future__ import annotations

import os
import re
import shlex
import site
import subprocess
import sys
import sysconfig
import venv
from pathlib import Path

from .sandbox import strip_credential_env


DEPS_DIRECTORY_NAME = "python-deps"
_PIP_OVERRIDE_ENV_VARS: frozenset[str] = frozenset(
    {
        "PIP_INDEX_URL",
        "PIP_EXTRA_INDEX_URL",
        "PIP_FIND_LINKS",
        "PIP_TRUSTED_HOST",
        "PIP_CONFIG_FILE",
        "PIP_PROXY",
        "PIP_CERT",
        "PIP_CLIENT_CERT",
        "PIP_PRE",
        "PIP_NO_BINARY",
    }
)
_BLOCKED_URL_OR_VCS = re.compile(
    r"(?:^|@|\s)(?:git|hg|svn|bzr)\+|(?:https?|ftp|ssh|file)://",
    re.IGNORECASE,
)
_HASH_OPTION = re.compile(r"^--hash=[A-Za-z0-9_]+:[0-9A-Fa-f]+$")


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
    _validate_manifest(manifest, source_root.resolve())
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


def _validate_manifest(manifest: Path, root: Path) -> None:
    try:
        text = manifest.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        raise DepsRestoreError(f"could not read deps_manifest {manifest}: {exc}") from exc

    logical_lines: list[str] = []
    pending = ""
    for raw_line in text.splitlines():
        stripped = raw_line.rstrip()
        if stripped.endswith("\\"):
            pending += stripped[:-1] + " "
            continue
        logical_lines.append(pending + stripped)
        pending = ""
    if pending:
        logical_lines.append(pending)

    for line in logical_lines:
        _validate_requirement_line(line, manifest.parent, root)


def _validate_requirement_line(raw_line: str, manifest_dir: Path, root: Path) -> None:
    cleaned = _strip_comment(raw_line).strip()
    if not cleaned:
        return
    try:
        tokens = shlex.split(cleaned, comments=False)
    except ValueError as exc:
        raise DepsRestoreError(f"invalid requirement line {cleaned!r}: {exc}") from exc
    if not tokens:
        return
    if tokens[0].startswith("-"):
        raise DepsRestoreError(f"disallowed pip directive in deps_manifest: {tokens[0]!r}")

    for index, token in enumerate(tokens):
        if index > 0 and token.startswith("-"):
            if not _HASH_OPTION.match(token):
                raise DepsRestoreError(f"disallowed pip option in deps_manifest: {token!r}")
            continue
        if _BLOCKED_URL_OR_VCS.search(token):
            raise DepsRestoreError(f"disallowed URL or VCS requirement in deps_manifest: {token!r}")
        if "@" in token and re.search(r"@\s*(?:[./~]|[A-Za-z]:)", token):
            raise DepsRestoreError(f"disallowed direct path reference in deps_manifest: {token!r}")
        if token.startswith(("/", "~")) or "/" in token or "\\" in token or token.lower().endswith(".whl"):
            _validate_local_wheel_token(token, manifest_dir, root)


def _validate_local_wheel_token(token: str, manifest_dir: Path, root: Path) -> None:
    candidate_path = Path(token)
    if candidate_path.is_absolute() or token.startswith("~") or ".." in candidate_path.parts:
        raise DepsRestoreError(f"disallowed local path in deps_manifest: {token!r}")
    if not token.lower().endswith(".whl"):
        raise DepsRestoreError(f"disallowed local path in deps_manifest: {token!r}")
    resolved = (manifest_dir / candidate_path).resolve()
    if root not in resolved.parents or not resolved.is_file():
        raise DepsRestoreError(f"local wheel {token!r} must be an existing file inside the source root.")


def _strip_comment(line: str) -> str:
    if line.lstrip().startswith("#"):
        return ""
    match = re.search(r"\s#", line)
    return line[: match.start()] if match else line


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
        "--only-binary=:all:",
        "-r",
        str(manifest),
    ]
    # Scrub job credentials and pip index/config overrides before running pip.
    restore_env = dict(os.environ)
    strip_credential_env(restore_env)
    for name in _PIP_OVERRIDE_ENV_VARS:
        restore_env.pop(name, None)
    proc = runner(cmd, capture_output=True, text=True, check=False, env=restore_env, cwd=str(manifest.parent))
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
