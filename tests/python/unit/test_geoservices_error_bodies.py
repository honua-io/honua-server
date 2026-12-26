# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Tests ensuring load, soak, and smoke tools reject HTTP 200 GeoServices error bodies."""

from __future__ import annotations

import asyncio
import importlib.util
import json
import os
import subprocess
import sys
from pathlib import Path

import httpx
import yaml

ROOT = Path(__file__).parents[3]


def _load_drive_soak():
    path = ROOT / "scripts" / "soak" / "drive_soak.py"
    spec = importlib.util.spec_from_file_location("drive_soak_11976", path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def test_drive_soak_payload_probe_reads_error_code_from_http_200_body() -> None:
    drive_soak = _load_drive_soak()

    class _Args:
        base_url = "https://soak.honua.test"
        admin_key = "k"
        unexercised = []

    lock = {"supportedEnvelope": {"maximumFeaturePayloadBytes": 2048}}

    def run_probe(body: dict) -> dict:
        driver = drive_soak.SoakDriver(_Args(), lock)
        transport = httpx.MockTransport(lambda _request: httpx.Response(200, json=body))

        async def execute() -> None:
            async with httpx.AsyncClient(transport=transport) as client:
                await driver._verify_payload_limit(client, 2048)

        asyncio.run(execute())
        return driver.envelope_verification["maximumFeaturePayloadBytes"]

    rejected = run_probe({"error": {"code": 413, "message": "too large"}})
    assert rejected["verified"] is False
    assert rejected["errorCode"] == 413

    accepted = run_probe({"error": {"code": 400, "message": "bad geometry"}})
    assert accepted["verified"] is True
    assert accepted["errorCode"] == 400


def test_capacity_soak_republish_step_checks_count_and_error() -> None:
    workflow = yaml.load(
        (ROOT / ".github" / "workflows" / "capacity-soak-candidate.yml").read_text(encoding="utf-8"),
        Loader=yaml.BaseLoader,
    )
    republish_run = None
    for job in workflow["jobs"].values():
        for step in job.get("steps", []):
            if "returnCountOnly=true" in str(step.get("run", "")):
                republish_run = step["run"]
    assert republish_run is not None
    # Isolate just the curl + case assertion block.
    check_block = republish_run[republish_run.index('count="$('):]

    def run_with_body(body: str) -> subprocess.CompletedProcess[str]:
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            curl = Path(tmp) / "curl"
            curl.write_text(f"#!/bin/sh\nprintf '%s' '{body}'\n", encoding="utf-8")
            curl.chmod(0o755)
            env = {**os.environ, "PATH": f"{tmp}:{os.environ['PATH']}", "BASE_URL": "http://example.invalid"}
            return subprocess.run(["bash", "-euo", "pipefail", "-c", check_block], env=env, capture_output=True, text=True)

    assert run_with_body('{"count":100}').returncode == 0
    assert run_with_body('{"error":{"code":500}}').returncode != 0
    assert run_with_body('{"services":[]}').returncode != 0


def _extract_shell_func(path: Path, name: str) -> str:
    text = path.read_text(encoding="utf-8")
    start = text.index(f"{name}() {{")
    depth = 0
    for idx in range(start, len(text)):
        if text[idx] == "{":
            depth += 1
        elif text[idx] == "}":
            depth -= 1
            if depth == 0:
                return text[start:idx + 1]
    raise AssertionError(f"Could not find end of function {name} in {path}")


def _run_shell_func_with_curl(func_src: str, call: str, curl_case: tuple[str, dict[str, str] | None]) -> int:
    body, extra_env = curl_case
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        curl = Path(tmp) / "curl"
        curl.write_text(
            "#!/bin/sh\n"
            'out=""\n'
            'fmt=""\n'
            'while [ "$#" -gt 0 ]; do\n'
            '  case "$1" in\n'
            '    -o) out=$2; shift 2 ;;\n'
            '    -w) fmt=$2; shift 2 ;;\n'
            '    *) shift ;;\n'
            '  esac\n'
            'done\n'
            f'if [ -n "$out" ]; then printf \'%s\' {json.dumps(body)} > "$out"; '
            f'else printf \'%s\' {json.dumps(body)}; fi\n'
            'if [ "$fmt" = "%{http_code}" ]; then printf "200"; fi\n',
            encoding="utf-8",
        )
        curl.chmod(0o755)
        script = f"""
set -euo pipefail
TIMEOUT=5
ROUTING_ARGS=()
log_error() {{ echo "$*" >&2; }}
{func_src}
{call}
"""
        env = {**os.environ, "PATH": f"{tmp}:{os.environ['PATH']}", **(extra_env or {})}
        return subprocess.run(["bash", "-c", script], env=env, capture_output=True, text=True).returncode


def test_post_deploy_verification_rejects_http_200_error() -> None:
    fn = _extract_shell_func(ROOT / "scripts" / "cloud" / "post-deployment-verification.sh", "geoservices_check")
    assert _run_shell_func_with_curl(fn, 'geoservices_check "http://x/rest/services" 200 "test"', ('{"services":[]}', None)) == 0
    assert _run_shell_func_with_curl(fn, 'geoservices_check "http://x/rest/services" 200 "test"', ('{"error":{"code":500}}', None)) != 0


def test_scale_test_rejects_http_200_error() -> None:
    fn = _extract_shell_func(ROOT / "scripts" / "scale" / "scale-test.sh", "check_geoservices_ok")
    assert _run_shell_func_with_curl(fn, 'check_geoservices_ok "http://x/rest/services/1/FeatureServer"', ('{"layers":[]}', None)) == 0
    assert _run_shell_func_with_curl(fn, 'check_geoservices_ok "http://x/rest/services/1/FeatureServer"', ('{"error":{"code":500}}', None)) != 0


def test_mobile_offline_demo_rejects_http_200_error() -> None:
    fn = _extract_shell_func(ROOT / "scripts" / "demos" / "run-mobile-offline-demo.sh", "smoke_fixture")
    env = {"SERVICE_URL": "http://x/s", "LAYER_URL": "http://x/l", "QUERY_URL": "http://x/q"}
    assert _run_shell_func_with_curl(fn, "smoke_fixture", ('{"features":[1]}', env)) == 0
    assert _run_shell_func_with_curl(fn, "smoke_fixture", ('{"error":{"code":500},"features":[1]}', env)) != 0
