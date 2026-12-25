#!/usr/bin/env python3
"""Run the release memory soak on the shared Native AOT container fixture."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import urllib.request
from pathlib import Path

from aot_container_fixture import (
    ContainerOptions,
    container_was_oom_killed,
    start_container_stack,
    stop_container_stack,
)
from emit_rc2_rigor_proof import main as emit_proof


MEMORY_LIMIT_BYTES = 1024**3
SCORECARD = "aot-soak-scorecard.json"
SOAK_SCRIPT = Path(__file__).with_name("run-aot-soak.py")


def resolve_soak_target(env: dict[str, str] | None = None) -> tuple[str, str]:
    """The soak architecture (SOAK_ARCH) and its platform digest (SOAK_DIGEST, else <ARCH>_DIGEST)."""
    source = os.environ if env is None else env
    architecture = source.get("SOAK_ARCH", "")
    if architecture not in ("amd64", "arm64"):
        raise KeyError("SOAK_ARCH must be amd64 or arm64")
    by_architecture = source.get(f"{architecture.upper()}_DIGEST")
    digest = source.get("SOAK_DIGEST") or by_architecture
    if not digest:
        raise KeyError(f"SOAK_DIGEST or {architecture.upper()}_DIGEST must be set")
    if by_architecture and digest != by_architecture:
        raise KeyError(f"SOAK_DIGEST differs from {architecture.upper()}_DIGEST")
    return architecture, digest


def create_soak_api_keys(base_url: str, admin_key: str, count: int = 2) -> tuple[str, ...]:
    """Mint distinct signed-in read API keys so FairShare lets soak workers use both 1 GiB slots."""
    url = f"{base_url.rstrip('/')}/api/v1/admin/api-keys"
    keys: list[str] = []
    for idx in range(1, count + 1):
        payload = json.dumps({"name": f"aot-soak-caller-{idx}", "permissions": ["read:*"]}).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=payload,
            headers={"Content-Type": "application/json", "X-API-Key": admin_key},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=15) as resp:
            body = json.loads(resp.read().decode("utf-8"))
        key = body["data"]["key"]
        if not isinstance(key, str) or not key:
            raise ValueError(f"missing API key in response for aot-soak-caller-{idx}")
        keys.append(key)
    return tuple(keys)


def _run_soak_process(base_url: str, app_container: str, admin_key: str) -> None:
    # FairShare caps any single caller (even signed-in) to 1/2 active slots and 4/8 waiters
    # at 1 GiB; two distinct read API keys exercise both slots (2/2) and all 8 queue spots.
    soak_keys = create_soak_api_keys(base_url, admin_key, count=2)
    soak_env = {**os.environ, "HONUA_SOAK_API_KEYS": ",".join(soak_keys)}
    subprocess.run([
        sys.executable, str(SOAK_SCRIPT),
        "--base-url", base_url,
        "--container-name", app_container,
        "--duration", os.environ["SOAK_DURATION"],
        "--concurrency", "8",
        "--max-rss-drift-pct", "20.0",
        "--max-error-rate", "0.0",
        "--scorecard", SCORECARD,
    ], check=True, env=soak_env)


def main() -> int:
    architecture, platform_digest = resolve_soak_target()
    image = f"ghcr.io/honua-io/honua-server@{platform_digest}"
    admin_key = f"SoakAdmin-{os.environ['GITHUB_RUN_ID']}-Aa1!"
    options = ContainerOptions(
        boot_timeout=90,
        environment=(
            "RateLimiting__General__Enabled=false",
            "Limits__Connections__AnonymousPressureAdmissionEnabled=false",
            f"HONUA_ADMIN_PASSWORD={admin_key}",
        ),
        memory_limit_bytes=MEMORY_LIMIT_BYTES,
    )
    session = start_container_stack(image, os.environ["POSTGIS_IMAGE"], options)
    try:
        _run_soak_process(session.base_url, session.app_container, admin_key)
        oom_count = int(container_was_oom_killed(session.app_container))
        return emit_proof([
            "aot-soak",
            "--server-sha", os.environ["SERVER_SHA"],
            "--image-digest", os.environ["SERVER_DIGEST"],
            "--lock-digest", os.environ["LOCK_DIGEST"],
            "--soak-scorecard", SCORECARD,
            "--architecture", architecture,
            "--platform-digest", platform_digest,
            "--memory-limit-bytes", str(MEMORY_LIMIT_BYTES),
            "--swap-disabled",
            "--oom-kill-count", str(oom_count),
            "--out", "proofs/aot-memory-soak-proof.json",
        ])
    finally:
        stop_container_stack(session)


if __name__ == "__main__":
    raise SystemExit(main())
