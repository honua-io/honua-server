#!/usr/bin/env python3
"""Verify a live NativeAOT Honua Server container across protocols and error paths."""

from __future__ import annotations

import argparse
import http.client
import json
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, replace
from datetime import UTC, datetime
from pathlib import Path

from aot_container_fixture import (
    REPO_ROOT,
    ContainerOptions,
    DockerSession,
    read_container_logs,
    start_container_stack,
    stop_container_stack,
)
from aot_ga_capability_probes import PARITY_ADMIN_KEY, PARITY_SCIM_TOKEN
from aot_parity_probes import (
    BINARY_VALIDATORS,
    CONDITIONAL_BODY_CHECKS,
    SCHEMA_VERSION,
    HttpReply,
    ParityConfig,
    ProbeResult,
    ProbeSpec,
    build_probes,
    scan_reflection_errors,
    scan_unhandled_exceptions,
    validate_reply,
)


HTTP_OK = 200
HTTP_NOT_MODIFIED = 304
MAX_REPORTED_EXCEPTION_LINES = 20
PARITY_SEED_SQL = REPO_ROOT / "scripts" / "ci" / "seed-aot-parity.sql"
PARITY_ENVIRONMENT = (
    "Oidc__Enabled=true",
    "Oidc__AzureAd__Enabled=true",
    "Oidc__AzureAd__TenantId=00000000-0000-0000-0000-000000000001",
    "Oidc__AzureAd__ClientId=00000000-0000-0000-0000-000000000002",
    "Oidc__TokenValidation__ValidIssuers__0=https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0",
    "Oidc__TokenValidation__ValidAudiences__0=00000000-0000-0000-0000-000000000002",
    f"HONUA_ADMIN_PASSWORD={PARITY_ADMIN_KEY}",
    "Licensing__DevGrantEdition=Enterprise",
    "Authentication__PortalToken__RequireHttps=false",
    "Geocoding__Enabled=true",
    "Geocoding__LocatorName=World",
    "Geocoding__DefaultProvider=local",
    "Geocoding__Providers__Local__Enabled=true",
    "Routing__Provider=mock",
    "Saml__Enabled=true",
    "Saml__EntityId=https://aot-parity.honua.test/saml",
    "Saml__IdpEntityId=https://idp.honua.test",
    "Saml__AssertionConsumerServiceUrl=https://aot-parity.honua.test/saml/acs",
    f"Scim__BearerToken={PARITY_SCIM_TOKEN}",
    "Scim__OidcIssuer=https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0",
)


@dataclass(frozen=True)
class ParityRunResult:
    """Aggregated probe outcomes and logged faults; unhandled_exceptions is None when no log was read."""

    base_url: str
    results: list[ProbeResult]
    reflection_errors: list[str]
    unhandled_exceptions: list[str] | None


def send_probe(base_url: str, spec: ProbeSpec, cfg: ParityConfig) -> HttpReply:
    """Execute one HTTP probe and capture status, headers, body, and latency."""
    url = base_url.rstrip("/") + spec.path
    headers = dict(spec.headers)
    if cfg.api_key and spec.name != "error_401_unauthorized":
        headers.setdefault("X-API-Key", cfg.api_key)
    req = urllib.request.Request(url, data=spec.body, headers=headers, method=spec.method)
    start = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=cfg.timeout) as resp:
            hdrs = {k.lower(): v for k, v in resp.headers.items()}
            return HttpReply(resp.status, hdrs, resp.read(), _elapsed_ms(start))
    except urllib.error.HTTPError as exc:
        hdrs = {k.lower(): v for k, v in exc.headers.items()} if exc.headers else {}
        return HttpReply(exc.code, hdrs, exc.read(), _elapsed_ms(start))
    except (http.client.HTTPException, OSError) as exc:
        return HttpReply(0, {}, b"", _elapsed_ms(start), error=str(exc))


def _elapsed_ms(start: float) -> float:
    return round((time.perf_counter() - start) * 1000.0, 2)


def collect_logs(cfg: ParityConfig, session_logs: str | None) -> str | None:
    """Join the logs of every named source, or return None when there is no source or one is empty."""
    sources = [] if session_logs is None else [session_logs]
    if cfg.container_name:
        sources.append(read_container_logs(cfg.container_name))
    if cfg.log_file:
        exists = cfg.log_file.exists()
        sources.append(cfg.log_file.read_text(encoding="utf-8", errors="replace") if exists else "")
    if not sources or not all(source.strip() for source in sources):
        return None
    return "\n".join(sources)


def run_parity_suite(cfg: ParityConfig) -> dict[str, object]:
    """Run all parity probes and return the structured scorecard payload."""
    session: DockerSession | None = None
    session_logs: str | None = None
    base_url = cfg.base_url
    try:
        if cfg.image and not base_url:
            session = start_container_stack(
                cfg.image,
                cfg.postgis_image,
                ContainerOptions(cfg.boot_timeout, PARITY_ENVIRONMENT, extra_seed_sql=(PARITY_SEED_SQL,)),
            )
            base_url = session.base_url
            admin_key = cfg.api_key or PARITY_ADMIN_KEY
            cfg = replace(cfg, mcp_api_key=admin_key, ga_api_key=admin_key)
        if not base_url:
            raise ValueError("Either --base-url or --image must be provided")
        results, body_errors = _execute_probes(base_url, cfg)
    finally:
        if session is not None:
            session_logs = stop_container_stack(session)
    logs = collect_logs(cfg, session_logs)
    log_errors = scan_reflection_errors(logs or "")
    unhandled = None if logs is None else scan_unhandled_exceptions(logs)
    run = ParityRunResult(base_url, results, list(dict.fromkeys(body_errors + log_errors)), unhandled)
    return build_scorecard(cfg, run)


def _run_conditional_probe(
    base_url: str, spec: ProbeSpec, cfg: ParityConfig
) -> tuple[HttpReply, bool, str]:
    first = send_probe(base_url, spec, cfg)
    if first.error or first.status != HTTP_OK:
        detail = first.error or f"initial GET expected HTTP {HTTP_OK}, got {first.status}"
        return first, False, detail
    served, detail = CONDITIONAL_BODY_CHECKS[spec.validator](first.headers.get("content-type", ""), first.body)
    if not served:
        return first, False, f"initial GET: {detail}"
    etag = first.headers.get("etag", "").strip()
    if not etag:
        return first, False, "initial GET response missing ETag header"
    if spec.validator == "conditional_weak_etag_304" and not etag.startswith('W/"'):
        return first, False, f"expected weak ETag starting with W/\", got {etag!r}"
    cond_spec = ProbeSpec(
        spec.name, spec.category, spec.method, spec.path,
        spec.expected_status, spec.validator, headers={**spec.headers, "If-None-Match": etag},
    )
    second = send_probe(base_url, cond_spec, cfg)
    if second.error:
        return second, False, f"conditional GET transport error: {second.error}"
    if second.status != HTTP_NOT_MODIFIED:
        return second, False, f"conditional GET expected HTTP {HTTP_NOT_MODIFIED}, got {second.status}"
    return second, True, f"ok (etag={etag})"


def _execute_probes(base_url: str, cfg: ParityConfig) -> tuple[list[ProbeResult], list[str]]:
    results: list[ProbeResult] = []
    body_errors: list[str] = []
    for spec in build_probes(cfg):
        if spec.validator in CONDITIONAL_BODY_CHECKS:
            reply, passed, detail = _run_conditional_probe(base_url, spec, cfg)
        else:
            reply = send_probe(base_url, spec, cfg)
            passed, detail = validate_reply(spec, reply)
        if spec.validator not in BINARY_VALIDATORS:
            body_errors.extend(scan_reflection_errors(reply.body.decode("utf-8", errors="replace")))
        results.append(
            ProbeResult(
                spec.name, spec.category, spec.method, spec.path,
                reply.status, spec.expected_status, reply.latency_ms, passed, detail,
            )
        )
    return results, body_errors


def build_scorecard(cfg: ParityConfig, run: ParityRunResult) -> dict[str, object]:
    """Build the honua.eval.aot-runtime-parity.v1 scorecard dictionary."""
    total = len(run.results)
    passed_count = sum(1 for item in run.results if item.passed)
    failed_count = total - passed_count
    all_probes_passed = total > 0 and failed_count == 0
    zero_reflection = len(run.reflection_errors) == 0
    zero_unhandled = run.unhandled_exceptions == []
    return {
        "schema": SCHEMA_VERSION,
        "timestamp_utc": datetime.now(UTC).isoformat(),
        "target": {"base_url": run.base_url, "image": cfg.image, "container_name": cfg.container_name},
        "summary": {
            "total_probes": total,
            "passed_probes": passed_count,
            "failed_probes": failed_count,
            "pass_rate_pct": round((passed_count / total) * 100.0, 2) if total else 0.0,
            "reflection_error_count": len(run.reflection_errors),
            "unhandled_exceptions": None if run.unhandled_exceptions is None else len(run.unhandled_exceptions),
            "passed": all_probes_passed and zero_reflection and zero_unhandled,
        },
        "gates": {
            "all_probes_passed": all_probes_passed,
            "zero_reflection_errors": zero_reflection,
            "zero_unhandled_exceptions": zero_unhandled,
        },
        "probes": [item.__dict__ for item in run.results],
        "reflection_errors": run.reflection_errors,
        "unhandled_exception_lines": (run.unhandled_exceptions or [])[:MAX_REPORTED_EXCEPTION_LINES],
    }


def parse_args(argv: list[str] | None = None) -> ParityConfig:
    """Parse CLI arguments into a ParityConfig."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", help="Base URL of a running NativeAOT server")
    parser.add_argument("--image", help="Docker image tag/digest to boot with PostGIS")
    parser.add_argument("--container-name", help="Running container name for log scanning")
    parser.add_argument("--log-file", type=Path, help="Optional stderr log file to scan")
    parser.add_argument("--service-id", default="cng")
    parser.add_argument("--map-service-id", default="cng-map")
    parser.add_argument("--layer-id", default="1000")
    parser.add_argument("--wms-layer-name", default="cng-map:cng-features")
    parser.add_argument("--timeout", type=float, default=15.0)
    parser.add_argument("--boot-timeout", type=float, default=120.0)
    parser.add_argument("--postgis-image", default="postgis/postgis:16-3.4")
    parser.add_argument("--api-key", default=None)
    parser.add_argument("--scorecard", type=Path, default=None)
    ns = parser.parse_args(argv)
    if not ns.base_url and not ns.image:
        parser.error("one of --base-url or --image is required")
    if ns.base_url and not ns.container_name and not ns.log_file:
        parser.error("--base-url needs --container-name or --log-file to count unhandled exceptions")
    return ParityConfig(**vars(ns))


def main(argv: list[str] | None = None) -> int:
    """CLI entry point returning 0 on full parity pass and 1 otherwise."""
    cfg = parse_args(argv)
    scorecard = run_parity_suite(cfg)
    payload = json.dumps(scorecard, indent=2)
    if cfg.scorecard:
        cfg.scorecard.parent.mkdir(parents=True, exist_ok=True)
        cfg.scorecard.write_text(payload + "\n", encoding="utf-8")
    print(payload)
    summary = scorecard["summary"]
    assert isinstance(summary, dict)
    return 0 if summary["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
