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
import site
import subprocess
import sys
import sysconfig
import venv
from dataclasses import dataclass
from pathlib import Path

try:
    from packaging.requirements import InvalidRequirement as _InvalidRequirement
    from packaging.requirements import Requirement as _Requirement
except ImportError:
    from pip._vendor.packaging.requirements import InvalidRequirement as _InvalidRequirement
    from pip._vendor.packaging.requirements import Requirement as _Requirement

from .sandbox import strip_credential_env


DEPS_DIRECTORY_NAME = "python-deps"
SANITIZED_MANIFEST_NAME = "honua-validated-requirements.txt"
DEFAULT_PIP_TIMEOUT_SECONDS = 300.0
PIP_TIMEOUT_ENV = "HONUA_PIP_TIMEOUT_SECONDS"
_DISALLOWED_CONTROL_CHARS = re.compile(r"[\x00-\x08\x0b-\x1f\x7f\x85\u2028\u2029]")
_DISALLOWED_WHEEL_PATH_CHARS = re.compile(r"[\\@:;#'\"]|\$\{")
_HASH_OPTION = re.compile(
    r"^--hash=(?:sha256:[0-9A-Fa-f]{64}|sha384:[0-9A-Fa-f]{96}|sha512:[0-9A-Fa-f]{128})$"
)
_OPTION_SPLIT = re.compile(r"\s-")
_DISALLOWED_ARCHIVE_SUFFIXES = (
    ".tar.gz",
    ".tgz",
    ".tar.bz2",
    ".tbz",
    ".tbz2",
    ".tar.xz",
    ".txz",
    ".tar.zst",
    ".tar",
    ".zip",
    ".egg",
    ".whl",
    ".gz",
    ".bz2",
    ".xz",
    ".zst",
)


class DepsRestoreError(RuntimeError):
    """Raised when restoring user-declared dependencies fails."""


@dataclass(frozen=True)
class _PipInstallRequest:
    sanitized_manifest: Path
    working_dir: Path
    source_manifest: Path
    deps_root: Path
    timeout: float = DEFAULT_PIP_TIMEOUT_SECONDS


def _pip_timeout() -> float:
    raw = os.environ.get(PIP_TIMEOUT_ENV)
    if not raw:
        return DEFAULT_PIP_TIMEOUT_SECONDS
    try:
        value = float(raw)
    except ValueError as exc:
        raise DepsRestoreError(f"invalid {PIP_TIMEOUT_ENV}: {raw!r}") from exc
    if value <= 0:
        raise DepsRestoreError(f"{PIP_TIMEOUT_ENV} must be positive, got {value}.")
    return value


def restore_requirements(
    source_root: Path,
    deps_manifest: str | None,
    *,
    runner=subprocess.run,
) -> Path | None:
    """``pip install -r <sanitized>`` if a ``deps_manifest`` is declared.

    ``deps_manifest`` is resolved relative to ``source_root`` and must stay
    inside it (no ``..`` escapes). Only validated normalized PEP 508 entries or
    allowlisted local ``.whl`` files inside ``source_root`` are written to a
    harness-owned requirements file inside the virtual environment directory
    before invoking ``pip``. Returns its site-packages directory for
    :func:`activate_dependencies`, or ``None`` when no manifest was declared.
    """
    if not deps_manifest:
        return None

    manifest = _resolve_manifest(source_root, deps_manifest)
    validated_lines = _validate_manifest(manifest, source_root.resolve())
    deps_root = _create_environment(source_root.resolve().with_name(DEPS_DIRECTORY_NAME))
    sanitized_manifest = _write_sanitized_manifest(deps_root, validated_lines)
    _install_requirements(
        _PipInstallRequest(sanitized_manifest, manifest.parent, manifest, deps_root, _pip_timeout()),
        runner,
    )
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


def _validate_manifest(manifest: Path, root: Path) -> list[str]:
    try:
        text = manifest.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        raise DepsRestoreError(f"could not read deps_manifest {manifest}: {exc}") from exc

    normalized_text = text.replace("\r\n", "\n")
    if _DISALLOWED_CONTROL_CHARS.search(normalized_text):
        raise DepsRestoreError("disallowed control character in deps_manifest.")

    validated: list[str] = []
    for raw_line in normalized_text.split("\n"):
        if "\\" in raw_line:
            raise DepsRestoreError("disallowed line continuation or backslash in deps_manifest.")
        if "${" in raw_line:
            raise DepsRestoreError("disallowed environment variable expansion in deps_manifest.")
        normalized_line = _validate_requirement_line(raw_line, manifest.parent, root)
        if normalized_line is not None:
            validated.append(normalized_line)
    return validated


def _validate_requirement_line(raw_line: str, manifest_dir: Path, root: Path) -> str | None:
    cleaned = _strip_comment(raw_line).strip()
    if not cleaned:
        return None
    if cleaned.startswith("-"):
        directive = cleaned.split(maxsplit=1)[0]
        raise DepsRestoreError(f"disallowed pip directive in deps_manifest: {directive!r}")

    option_match = _OPTION_SPLIT.search(cleaned)
    if option_match is not None:
        req_part = cleaned[: option_match.start()].strip()
        option_tokens = cleaned[option_match.start() :].split()
    else:
        req_part = cleaned
        option_tokens = []

    if not req_part:
        raise DepsRestoreError(f"disallowed pip directive in deps_manifest: {cleaned!r}")

    normalized_hashes: list[str] = []
    for token in option_tokens:
        if not _HASH_OPTION.match(token):
            raise DepsRestoreError(f"disallowed pip option in deps_manifest: {token!r}")
        normalized_hashes.append(token.lower())

    if "/" in req_part or req_part.lower().endswith(".whl"):
        normalized_req = _validate_local_wheel_token(req_part, manifest_dir, root)
    else:
        normalized_req = _validate_pep508_requirement(req_part)

    return " ".join([normalized_req, *normalized_hashes])


def _validate_pep508_requirement(req_part: str) -> str:
    try:
        requirement = _Requirement(req_part)
    except _InvalidRequirement as exc:
        raise DepsRestoreError(f"disallowed requirement in deps_manifest: {req_part!r}") from exc
    if requirement.url is not None:
        raise DepsRestoreError(f"disallowed URL or VCS requirement in deps_manifest: {req_part!r}")
    if requirement.name.lower().endswith(_DISALLOWED_ARCHIVE_SUFFIXES) or req_part.lower().endswith(
        _DISALLOWED_ARCHIVE_SUFFIXES
    ):
        raise DepsRestoreError(f"disallowed archive requirement in deps_manifest: {req_part!r}")
    normalized = str(requirement)
    if "\\" in normalized or "${" in normalized or _DISALLOWED_CONTROL_CHARS.search(normalized):
        raise DepsRestoreError(f"disallowed requirement in deps_manifest: {req_part!r}")
    return normalized


def _validate_local_wheel_token(token: str, manifest_dir: Path, root: Path) -> str:
    if _DISALLOWED_WHEEL_PATH_CHARS.search(token) or any(ch.isspace() for ch in token):
        raise DepsRestoreError(f"disallowed local path in deps_manifest: {token!r}")
    candidate_path = Path(token)
    if candidate_path.is_absolute() or token.startswith("~") or ".." in candidate_path.parts:
        raise DepsRestoreError(f"disallowed local path in deps_manifest: {token!r}")
    if not token.lower().endswith(".whl"):
        raise DepsRestoreError(f"disallowed local path in deps_manifest: {token!r}")
    resolved = (manifest_dir / candidate_path).resolve()
    if root not in resolved.parents or not resolved.is_file():
        raise DepsRestoreError(f"local wheel {token!r} must be an existing file inside the source root.")
    resolved_str = str(resolved)
    if _DISALLOWED_WHEEL_PATH_CHARS.search(resolved_str) or _DISALLOWED_CONTROL_CHARS.search(resolved_str) or any(
        ch.isspace() for ch in resolved_str
    ):
        if manifest_dir not in resolved.parents:
            raise DepsRestoreError(f"local wheel {token!r} resolves to an unsupported path.")
        return resolved.relative_to(manifest_dir).as_posix()
    return resolved_str


def _strip_comment(line: str) -> str:
    match = re.search(r"(?:^|\s+)#", line)
    return line[: match.start()] if match else line


def _write_sanitized_manifest(deps_root: Path, lines: list[str]) -> Path:
    sanitized = deps_root / SANITIZED_MANIFEST_NAME
    content = ("\n".join(lines) + "\n") if lines else ""
    flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(sanitized, flags, 0o600)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(content)
    except BaseException:
        sanitized.unlink(missing_ok=True)
        raise
    return sanitized


def _install_requirements(request: _PipInstallRequest, runner) -> None:
    cmd = [
        sys.executable,
        "-m",
        "pip",
        "--python",
        str(request.deps_root / "bin" / "python"),
        "install",
        "--isolated",
        "--no-input",
        "--no-cache-dir",
        "--disable-pip-version-check",
        "--only-binary=:all:",
        "-r",
        str(request.sanitized_manifest),
    ]
    # Scrub job credentials and every PIP_* override before running pip.
    restore_env = {k: v for k, v in os.environ.items() if not k.upper().startswith("PIP_")}
    strip_credential_env(restore_env)
    try:
        proc = runner(
            cmd,
            capture_output=True,
            text=True,
            check=False,
            env=restore_env,
            cwd=str(request.working_dir),
            timeout=request.timeout,
        )
    except subprocess.TimeoutExpired as exc:
        raise DepsRestoreError(
            f"pip install -r {request.source_manifest} timed out after {exc.timeout}s"
        ) from exc
    if proc.returncode != 0:
        raise DepsRestoreError(
            f"pip install -r {request.source_manifest} failed ({proc.returncode}): "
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
