"""Defense-in-depth guards for the sanctioned custom-code Batch worker images.

Custom-code (untrusted, operator-supplied GP tool) execution is AWS-Batch-only
(ADR-0063). These images are the ONE sanctioned execution path, so their safety
guards must be asserted, not assumed. The token/credential scrub is locked in by
``test_sandbox.py``; this module locks in the container-level guard: both
custom-code worker Dockerfiles (python + dotnet) must declare a **non-root**
``USER`` and keep the harness as their ``ENTRYPOINT``, so a future edit that drops
back to root — which would run untrusted user code as root in the container —
trips a red test instead of silently landing.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

# tests/ -> harness/ -> worker-customcode-python/ -> docker/
_DOCKER_ROOT = Path(__file__).resolve().parents[3]

_PYTHON_DOCKERFILE = _DOCKER_ROOT / "worker-customcode-python" / "Dockerfile"
_DOTNET_DOCKERFILE = _DOCKER_ROOT / "worker-customcode-dotnet" / "Dockerfile"
_GPU_DOCKERFILE = _DOCKER_ROOT / "worker-nvidia-geoai" / "Dockerfile"

_ALL_DOCKERFILES = (_PYTHON_DOCKERFILE, _DOTNET_DOCKERFILE, _GPU_DOCKERFILE)


def _last_user_directive(dockerfile: Path) -> str | None:
    """Return the argument of the final ``USER`` instruction, or None if absent."""
    last: str | None = None
    for raw in dockerfile.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if line.upper().startswith("USER "):
            last = line[len("USER ") :].strip()
    return last


@pytest.mark.parametrize("dockerfile", _ALL_DOCKERFILES, ids=lambda p: p.parent.name)
def test_dockerfile_exists(dockerfile: Path) -> None:
    assert dockerfile.is_file(), f"missing sanctioned worker Dockerfile: {dockerfile}"


@pytest.mark.parametrize("dockerfile", _ALL_DOCKERFILES, ids=lambda p: p.parent.name)
def test_dockerfile_declares_non_root_user(dockerfile: Path) -> None:
    user = _last_user_directive(dockerfile)
    assert user is not None, (
        f"{dockerfile.parent.name}/Dockerfile declares no USER directive; the "
        "custom-code worker must run as a non-root user (ADR-0063)."
    )

    # Reject root by name or uid (e.g. "root", "0", "0:0", "root:root").
    uid = user.split(":", 1)[0].strip()
    assert uid not in {"root", "0"}, (
        f"{dockerfile.parent.name}/Dockerfile runs as root ('USER {user}'); untrusted "
        "custom-code must run as a non-root user in the sanctioned Batch container "
        "(ADR-0063)."
    )
    # The images standardize on uid 1001 (matching docker/worker-gdal).
    assert uid == "1001", (
        f"{dockerfile.parent.name}/Dockerfile USER is '{user}', expected the non-root "
        "uid 1001 the custom-code workers standardize on."
    )


_ALLOWED_ENTRYPOINTS = (
    ["honua-customcode-harness"],
    ["dotnet", "/opt/harness/Honua.CustomCode.Harness.dll"],
)


def _iter_dockerfile_instructions(text: str) -> list[str]:
    instructions: list[str] = []
    parts: list[str] = []
    for raw_line in text.splitlines():
        stripped = raw_line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        if stripped.endswith("\\"):
            parts.append(stripped[:-1].rstrip())
            continue
        parts.append(stripped)
        instructions.append(" ".join(part for part in parts if part))
        parts = []
    if parts:
        instructions.append(" ".join(part for part in parts if part))
    return instructions


def _final_stage_entrypoint(text: str) -> str | None:
    entrypoint: str | None = None
    for instruction in _iter_dockerfile_instructions(text):
        parts = instruction.split(None, 1)
        keyword = parts[0].upper()
        arg = parts[1].strip() if len(parts) > 1 else ""
        if keyword == "FROM":
            entrypoint = None
        elif keyword == "ENTRYPOINT":
            entrypoint = arg
    return entrypoint


def _assert_entrypoint_is_harness(text: str, label: str) -> None:
    raw = _final_stage_entrypoint(text)
    assert raw is not None, (
        f"{label} declares no ENTRYPOINT in its final stage; the custom-code "
        "worker must invoke the credential-scrubbing harness."
    )
    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise AssertionError(
            f"{label} ENTRYPOINT must be JSON exec form invoking the harness, got {raw!r}."
        ) from exc
    assert isinstance(parsed, list) and parsed in _ALLOWED_ENTRYPOINTS, (
        f"{label} ENTRYPOINT is {parsed!r}, expected one of {_ALLOWED_ENTRYPOINTS!r}."
    )


@pytest.mark.parametrize("dockerfile", _ALL_DOCKERFILES, ids=lambda p: p.parent.name)
def test_dockerfile_entrypoint_is_the_harness(dockerfile: Path) -> None:
    text = dockerfile.read_text(encoding="utf-8")
    _assert_entrypoint_is_harness(text, f"{dockerfile.parent.name}/Dockerfile")


@pytest.mark.parametrize(
    "bad_dockerfile",
    [
        # No ENTRYPOINT; harness name appears only in comments and COPY.
        (
            "FROM python:3.12 AS runtime\n"
            "# ENTRYPOINT [\"honua-customcode-harness\"]\n"
            "COPY harness /opt/honua-customcode-harness\n"
        ),
        # ENTRYPOINT replaced with a shell while harness name remains elsewhere.
        (
            "FROM python:3.12 AS runtime\n"
            "COPY harness /opt/honua-customcode-harness\n"
            "ENTRYPOINT [\"/bin/sh\"]\n"
        ),
        # Final ENTRYPOINT overrides earlier harness ENTRYPOINT.
        (
            "FROM python:3.12 AS runtime\n"
            "ENTRYPOINT [\"honua-customcode-harness\"]\n"
            "ENTRYPOINT [\"/bin/sh\"]\n"
        ),
        # ENTRYPOINT set only in an earlier build stage.
        (
            "FROM python:3.12 AS build\n"
            "ENTRYPOINT [\"honua-customcode-harness\"]\n"
            "FROM python:3.12 AS runtime\n"
            "COPY --from=build /opt/harness /opt/honua-customcode-harness\n"
        ),
        # Shell-form ENTRYPOINT runs through /bin/sh -c.
        (
            "FROM python:3.12 AS runtime\n"
            "ENTRYPOINT honua-customcode-harness\n"
        ),
    ],
    ids=["deleted", "replaced-shell", "overridden", "earlier-stage", "shell-form"],
)
def test_entrypoint_guard_rejects_non_harness_entrypoints(bad_dockerfile: str) -> None:
    with pytest.raises(AssertionError):
        _assert_entrypoint_is_harness(bad_dockerfile, "synthetic/Dockerfile")


def test_entrypoint_guard_accepts_line_continued_exec_form() -> None:
    dockerfile = (
        "FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build\n"
        "FROM ghcr.io/osgeo/gdal:ubuntu-full-3.13.3 AS runtime\n"
        "ENTRYPOINT [ \\\n"
        "  # invoke the harness\n"
        "  \"dotnet\", \\\n"
        "  \"/opt/harness/Honua.CustomCode.Harness.dll\" \\\n"
        "]\n"
    )
    _assert_entrypoint_is_harness(dockerfile, "continued/Dockerfile")


def test_dotnet_dockerfile_keeps_opt_nuget_read_only() -> None:
    text = _DOTNET_DOCKERFILE.read_text(encoding="utf-8")
    assert "chown -R 1001:1001 /work /opt/nuget" not in text
    assert "chmod -R a-w,a+rX /opt/nuget" in text


def test_gpu_dockerfile_verifies_git_shas_and_isolates_harness_install() -> None:
    text = _GPU_DOCKERFILE.read_text(encoding="utf-8")
    assert "GDAL_HTTP_MAX_REDIRECTS=0" in text
    assert 'test "$(git -C /opt/clay-source rev-parse HEAD)" = "${CLAY_SOURCE_SHA}"' in text
    assert 'test "$(git -C /opt/geonemo-src rev-parse HEAD)" = "${GEONEMO_GIT_SHA}"' in text
    assert 'test "$(git -C /opt/honua-packs rev-parse HEAD)" = "${HONUA_NVIDIA_PACKS_SHA}"' in text
    assert "--no-deps --no-build-isolation /opt/honua-customcode-harness" in text
