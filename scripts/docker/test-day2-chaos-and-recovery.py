#!/usr/bin/env python3
"""Day-2 chaos, upgrade, and self-healing verification CLI for Honua Server."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import urllib.error
import urllib.request
from dataclasses import asdict, replace
from pathlib import Path

_SCRIPT_DIR = str(Path(__file__).resolve().parent)
if _SCRIPT_DIR not in sys.path:
    sys.path.insert(0, _SCRIPT_DIR)

from day2_chaos_scenarios import (
    SCENARIOS,
    ChaosEnvironment,
    ClockAdapter,
    CommandResult,
    CommandSpec,
    HttpRequest,
    HttpResponse,
    ScenarioConfig,
    ScenarioOutcome,
    compose_run,
    validate_rotation_tokens,
    scenario_backup_wipe_restore_secrets_and_layers,
    scenario_cold_start_postgres_delayed,
    scenario_concurrent_replicas_migration_lock,
    scenario_jwks_key_rotation_rate_limited,
    scenario_live_ddl_cached_plan_invalidation,
    scenario_postgres_restart_mid_traffic,
    scenario_tmpfs_disk_full_bounded_recovery,
    scenario_two_replica_metadata_convergence,
)

SCORECARD_SCHEMA = "honua.eval.day2-chaos.v1"

__all__ = [
    "SCENARIOS",
    "SCORECARD_SCHEMA",
    "ChaosEnvironment",
    "ClockAdapter",
    "CommandResult",
    "CommandSpec",
    "HttpRequest",
    "HttpResponse",
    "ScenarioConfig",
    "ScenarioOutcome",
    "SubprocessCommandAdapter",
    "UrllibHttpAdapter",
    "build_scorecard",
    "main",
    "parse_args",
    "run_suite",
    "scenario_backup_wipe_restore_secrets_and_layers",
    "scenario_cold_start_postgres_delayed",
    "scenario_concurrent_replicas_migration_lock",
    "scenario_jwks_key_rotation_rate_limited",
    "scenario_live_ddl_cached_plan_invalidation",
    "scenario_postgres_restart_mid_traffic",
    "scenario_tmpfs_disk_full_bounded_recovery",
    "scenario_two_replica_metadata_convergence",
]


class SubprocessCommandAdapter:
    def run(self, spec: CommandSpec) -> CommandResult:
        res = subprocess.run(
            list(spec.args), capture_output=True, text=True,
            timeout=spec.timeout_seconds, check=False, input=spec.stdin,
            env={**os.environ, **spec.environment},
        )
        return CommandResult(res.returncode, res.stdout, res.stderr)


class UrllibHttpAdapter:
    def send(self, request: HttpRequest) -> HttpResponse:
        req = urllib.request.Request(
            request.url, data=request.body, headers=request.headers, method=request.method,
        )
        try:
            with urllib.request.urlopen(req, timeout=request.timeout_seconds) as resp:
                return HttpResponse(resp.status, resp.read().decode("utf-8", errors="replace"))
        except urllib.error.HTTPError as err:
            return HttpResponse(err.code, err.read().decode("utf-8", errors="replace"))
        except (urllib.error.URLError, TimeoutError, ConnectionError):
            return HttpResponse(0, "")


def run_suite(env: ChaosEnvironment, scenario_name: str) -> list[ScenarioOutcome]:
    if scenario_name == "all":
        return [handler(env) for handler in SCENARIOS.values()]
    handler = SCENARIOS.get(scenario_name)
    if handler is None:
        raise ValueError(f"Unknown scenario: {scenario_name}")
    return [handler(env)]


def build_scorecard(
    config: ScenarioConfig, outcomes: list[ScenarioOutcome], generated_at_utc: str,
) -> dict[str, object]:
    any_data_loss = any(item.data_loss for item in outcomes)
    passed_count = sum(1 for item in outcomes if item.passed)
    failed_count = len(outcomes) - passed_count
    overall_pass = bool(outcomes) and failed_count == 0 and not any_data_loss
    max_mttr = max((item.mttr_seconds for item in outcomes), default=0.0)
    return {
        "schema": SCORECARD_SCHEMA,
        "generated_at_utc": generated_at_utc,
        "image": config.image,
        "mttr_budget_seconds": config.mttr_budget_seconds,
        "overall_gate": "pass" if overall_pass else "fail",
        "passed_count": passed_count,
        "failed_count": failed_count,
        "any_data_loss": any_data_loss,
        "max_mttr_seconds": round(max_mttr, 3),
        "scenarios": [asdict(item) for item in outcomes],
    }


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scenario", default="all", choices=["all", *SCENARIOS.keys()])
    parser.add_argument("--jwks-tokens", type=Path, help="Private JSON file with rotated_token and five unknown_kid_tokens, signed by the test issuer with configured claims for its next rotation")
    parser.add_argument("--image", default="honua-server:local", help="Honua Server image tag")
    parser.add_argument("--compose-file", default="docker-compose.yml", help="Compose file path")
    parser.add_argument("--base-url", default="http://127.0.0.1:8080", help="Primary server URL")
    parser.add_argument("--replica-url", default="http://127.0.0.1:8082", help="Replica URL")
    parser.add_argument("--mttr-budget-seconds", type=float, default=30.0)
    parser.add_argument("--scorecard", type=Path, help="Optional JSON scorecard output path")
    return parser.parse_args(argv)


def verify_deployment_image(env: ChaosEnvironment) -> None:
    started = compose_run(env, ("up", "-d", "--no-deps", "--force-recreate", "--no-build", "honua"))
    containers = compose_run(env, ("ps", "-q", "honua"))
    requested = env.command.run(CommandSpec(("docker", "image", "inspect", "--format", "{{.Id}}", env.config.image)))
    ids = containers.stdout.split()
    if started.returncode or containers.returncode or requested.returncode or not ids or not requested.stdout.strip():
        raise RuntimeError("Cannot verify the requested deployment image")
    for container in ids:
        actual = env.command.run(CommandSpec(("docker", "inspect", "--format", "{{.Image}}", container)))
        if actual.returncode or actual.stdout.strip() != requested.stdout.strip():
            raise RuntimeError("Running deployment does not match the requested image")


def main(argv: list[str] | None = None, env: ChaosEnvironment | None = None) -> int:
    args = parse_args(argv)
    config = ScenarioConfig(
        image=args.image,
        compose_file=args.compose_file,
        base_url=args.base_url.rstrip("/"),
        replica_url=args.replica_url.rstrip("/"),
        mttr_budget_seconds=args.mttr_budget_seconds,
    )
    if args.jwks_tokens:
        tokens = json.loads(args.jwks_tokens.read_text(encoding="utf-8"))
        config = replace(config, rotated_token=tokens["rotated_token"],
                         unknown_kid_tokens=tuple(tokens["unknown_kid_tokens"]))
    elif env is not None:
        config = replace(config, rotated_token=env.config.rotated_token,
                         unknown_kid_tokens=env.config.unknown_kid_tokens)
    active_env = env or ChaosEnvironment(
        config=config, command=SubprocessCommandAdapter(), http=UrllibHttpAdapter(),
    )
    active_env = replace(active_env, config=config)
    if args.scenario in {"all", "jwks_key_rotation_auto_refreshes_rate_limited"}:
        validate_rotation_tokens(config)
    verify_deployment_image(active_env)
    outcomes = run_suite(active_env, args.scenario)
    scorecard = build_scorecard(config, outcomes, active_env.clock.utc_iso())
    rendered = json.dumps(scorecard, indent=2, sort_keys=True)
    if args.scorecard is not None:
        args.scorecard.parent.mkdir(parents=True, exist_ok=True)
        args.scorecard.write_text(rendered + "\n", encoding="utf-8")
    print(rendered)
    return 0 if scorecard["overall_gate"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
