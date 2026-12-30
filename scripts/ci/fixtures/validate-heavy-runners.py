#!/usr/bin/env python3
"""Keep configurable compute routing separate from hosted control jobs and OS pins."""
from dataclasses import dataclass
from itertools import product
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
HEAVY_JOBS = {
    "format", "dotnet-foundation-family-tests", "runtime-proofs",
    "mcp-certification", "postgres-compat",
    "docker-build", "quickstart-console-smoke",
}
HOSTED_JOBS = {
    "supersede-trailing-runs", "changes", "targeted-shards",
    "ci-router-validation", "dotnet-foundation-tests", "js-typecheck", "js-integration-tests",
    "maplibre-compat", "test-all",
    "ci-gate", "dev-image-handoff", "protocol-profiles", "shard-runner-split",
    "release-promise-receipt",
}
REUSABLE_JOBS = {
    "store-image-proofs": "./.github/workflows/store-image-size.yml",
    "geoparquet-interop": "./.github/workflows/geoparquet-interop.yml",
    "geoarrow-interop": "./.github/workflows/geoarrow-interop-fixture.yml",
    "producer-runner": "./.github/workflows/advisory-runner-select.yml",
}
TRUNK_FULL_OUTPUT = "needs.producer-runner.outputs.trunk-full-runner"
# honua-server is public: every job that can name the trunk full-run pool repeats the event and ref guard.
TRUNK_FULL_POOL = ("github.ref == 'refs/heads/trunk' && (github.event_name == 'schedule' || github.event_name == 'workflow_dispatch')"
                   " && github.run_attempt == 1 && " + TRUNK_FULL_OUTPUT + " && fromJSON(" + TRUNK_FULL_OUTPUT + ") || ")
PRODUCER_RUNNER = "${{ " + TRUNK_FULL_POOL + "fromJSON(needs.producer-runner.outputs.runner || '\"ubuntu-latest\"') }}"
PINNED_JOBS = {
    "worker-gdal-tests", "python-integration-tests",
}


# Forks never reach self-hosted compute; PR Gate shards keep <= 8-shard lanes
# 100% on HONUA_HEAVY_RUNNER and split > 8-shard lanes 80/20 onto optional
# HONUA_PR_OVERFLOW_RUNNER (falling through to HONUA_HEAVY_RUNNER).
FORK_GUARD_ONLY = (
    " && (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository)"
    " && (!github.event.workflow_run || github.event.workflow_run.head_repository.full_name == github.repository)"
)
FORK_GUARD = FORK_GUARD_ONLY + " && fromJSON(vars.HONUA_HEAVY_RUNNER)"
TRUSTED_HEAVY_RUNNER = "vars.HONUA_HEAVY_RUNNER" + FORK_GUARD
TRUSTED_LIGHT_RUNNER = "vars.HONUA_LIGHT_RUNNER" + FORK_GUARD_ONLY + " && fromJSON(vars.HONUA_LIGHT_RUNNER)"
HEAVY_SHARD_RUNNER = (
    "matrix.heavy"
    + FORK_GUARD_ONLY
    + " && (matrix.runner_pool == 'overflow' && vars.HONUA_PR_OVERFLOW_RUNNER && fromJSON(vars.HONUA_PR_OVERFLOW_RUNNER)"
    + " || vars.HONUA_HEAVY_RUNNER && fromJSON(vars.HONUA_HEAVY_RUNNER))"
)


# GitHub's contains() and format() for the node expression probes.
JS_HELPERS = """const EXPRESSION_HELPERS = {
  contains: (haystack, needle) => String(haystack ?? '').toLowerCase().includes(String(needle).toLowerCase()),
  format: (template, ...values) => template.replace(/\\{(\\d+)\\}/g, (_, index) => String(values[index])),
};
"""


def bracket_contexts(expression):
    """Rewrites hyphenated context keys into JavaScript property access."""
    for context in ("needs.runner-select", "needs.pr-gate", "needs.producer-runner", "matrix.analyzer-partition",
                    "matrix.analyzer-test-partition", "matrix.test-group", "strategy.job-index"):
        head, key = context.split(".", 1)
        expression = expression.replace(context, f"{head}['{key}']")
    return expression


READY_HEAVY_RUNNER = "${{ needs.runner-select.outputs.heavy_ready == 'true' && " + TRUSTED_HEAVY_RUNNER + " || 'ubuntu-latest' }}"
START_HEAVY_RUNNER = READY_HEAVY_RUNNER.replace("heavy_ready", "start_heavy")
LIGHT_ONLY_RUNNER = "${{ " + TRUSTED_LIGHT_RUNNER + " || 'ubuntu-latest' }}"
# Native AOT is not a matrix: every trusted run takes the heavy pool, forks stay hosted.
FULL_BUILD_RUNNER = "vars.HONUA_HEAVY_RUNNER" + FORK_GUARD + " || vars.HONUA_CI_HEAVY_RUNNER || 'ubuntu-latest' }}"
# Full runs use the operator label or standard hosted runners. Affected runs keep the pool.
FULL_RUN_HOSTED = ("(github.event_name == 'schedule' || github.event_name == 'workflow_dispatch'"
                   " && (inputs.full_ci || !inputs.selective_base)) && (vars.HONUA_CI_HEAVY_RUNNER || 'ubuntu-latest') || ")
SHARD_JOBS = {
    "ci.yml": ("server-tests", "${{ " + TRUNK_FULL_POOL + FULL_RUN_HOSTED + TRUSTED_HEAVY_RUNNER
               + " || vars.HONUA_CI_HEAVY_RUNNER || 'ubuntu-latest' }}"),
    "pr-gate.yml": ("affected-shard", "${{ needs.runner-select.outputs.heavy_ready == 'true' && " + HEAVY_SHARD_RUNNER + " || 'ubuntu-latest' }}"),
}


def ephemeral_port_jobs(workflow):
    """Shard lanes that pass the assigned Postgres port inline, not via the action."""
    names = [SHARD_JOBS[workflow][0]]
    if workflow == "pr-gate.yml":
        names.append("affected-shard-held")
    if workflow == "ci.yml":
        names.append("server-tests-light")
    return names


class ShardRunnerRoutingTests(unittest.TestCase):
    def shard_job(self, workflow):
        name, _ = SHARD_JOBS[workflow]
        return yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text())["jobs"][name]

    def shard_jobs(self, workflow):
        jobs = yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text())["jobs"]
        return [(name, jobs[name]) for name in ephemeral_port_jobs(workflow)]

    def test_shards_use_their_fork_guarded_pool_with_hosted_fallback(self):
        for workflow, (_, runs_on) in SHARD_JOBS.items():
            with self.subTest(workflow=workflow):
                self.assertEqual(self.shard_job(workflow)["runs-on"], runs_on)

    def test_full_runs_use_the_operator_label_and_affected_runs_use_the_heavy_pool(self):
        expression = self.shard_job("ci.yml")["runs-on"]
        self.assertNotIn("strategy.job-index", expression)
        probe = """const {expression, event, fork, heavy, fallback, inputs} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const repository = 'owner/repo', source = fork ? 'fork/repo' : repository;
const payload = event === 'pull_request' ? {pull_request: {head: {repo: {full_name: source}}}} :
    event === 'workflow_run' ? {workflow_run: {head_repository: {full_name: source}}} : {};
const github = {repository, event_name: event, event: payload}, vars = {HONUA_HEAVY_RUNNER: heavy, HONUA_CI_HEAVY_RUNNER: fallback};
process.stdout.write(JSON.stringify(new Function('github', 'vars', 'inputs', 'fromJSON', `const needs = {'producer-runner': {outputs: {}}}; return (${expression});`)(github, vars, inputs, JSON.parse)));
"""
        pool = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        affected = {"full_ci": False, "selective_base": "a" * 40}
        runs = [("schedule", {}, True), ("workflow_dispatch", {"full_ci": False, "selective_base": ""}, True),
                ("workflow_dispatch", {**affected, "full_ci": True}, True), ("workflow_dispatch", affected, False),
                ("push", {}, False), ("pull_request", {}, False), ("workflow_run", {}, False)]
        for (event, inputs, full), fork, configured, fallback in product(
                runs, [False, True], [False, True], ["", "ubuntu-24.04"]):
            trusted = event not in {"pull_request", "workflow_run"} or not fork
            use_pool = not full and configured and trusted
            expected = pool if use_pool else fallback or "ubuntu-latest"
            context = {"expression": bracket_contexts(expression[3:-2].strip()), "event": event, "inputs": inputs,
                       "fork": fork, "heavy": json.dumps(pool) if configured else "",
                       "fallback": fallback}
            with self.subTest(event=event, inputs=inputs, fork=fork, configured=configured, fallback=fallback):
                result = subprocess.run(["node", "-e", probe], input=json.dumps(context),
                                        text=True, capture_output=True, check=True)
                self.assertEqual(json.loads(result.stdout), expected)

    def test_postgres_uses_an_ephemeral_host_port_that_the_tests_receive(self):
        for workflow in SHARD_JOBS:
            for name, job in self.shard_jobs(workflow):
                with self.subTest(workflow=workflow, job=name):
                    self.assertEqual(job["services"]["postgres"]["ports"], [5432])
                    self.assertNotIn("HONUA_TEST_DB_URL", job["env"])
                    urls = [step["env"]["HONUA_TEST_DB_URL"] for step in job["steps"]
                            if "HONUA_TEST_DB_URL" in step.get("env", {})]
                    self.assertEqual(len(urls), 1)
                    self.assertIn("Port={2}", urls[0])
                    self.assertIn("job.services.postgres.ports['5432']", urls[0])


class ServicePortIsolationTests(unittest.TestCase):
    def workflow_postgres_jobs(self, workflow):
        jobs = yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text())["jobs"]
        for name, job in jobs.items():
            if "postgres" in job.get("services", {}):
                yield workflow, name, job

    def postgres_jobs(self):
        for workflow in SHARD_JOBS:
            yield from self.workflow_postgres_jobs(workflow)

    def assert_assigned_port(self, workflow, name, job):
        self.assertEqual(job["services"]["postgres"]["ports"], [5432])
        if workflow in SHARD_JOBS and name in ephemeral_port_jobs(workflow):
            return  # The shard-specific connection contract is checked above.
        steps = job["steps"]
        configure = [step for step in steps
                     if step.get("uses") == "./.github/actions/configure-postgres-connection"]
        self.assertEqual(len(configure), 1)
        self.assertEqual(configure[0]["with"]["port"], "${{ job.services.postgres.ports['5432'] }}")
        checkout = next(step for step in steps if step.get("uses", "").startswith("actions/checkout@"))
        self.assertLess(steps.index(checkout), steps.index(configure[0]))
        for step in steps:
            self.assertNotIn("HONUA_TEST_DB_URL", step.get("env", {}))

    def test_every_postgres_service_uses_an_assigned_host_port(self):
        for workflow, name, job in self.postgres_jobs():
            with self.subTest(workflow=workflow, job=name):
                self.assert_assigned_port(workflow, name, job)

    def test_connection_action_exports_both_consumers(self):
        action = yaml.safe_load((ROOT / ".github/actions/configure-postgres-connection/action.yml").read_text())
        step, = action["runs"]["steps"]
        self.assertEqual(step["env"]["PGPORT"], "${{ inputs.port }}")
        self.assertIn('PGPORT=$PGPORT', step["run"])
        self.assertIn('HONUA_TEST_DB_URL=Host=localhost;Port=$PGPORT;', step["run"])

    def test_integration_server_and_docker_smoke_receive_the_assigned_port(self):
        action = yaml.safe_load((ROOT / ".github/actions/setup-honua-server/action.yml").read_text())
        connections = [step["env"]["ConnectionStrings__DefaultConnection"]
                       for step in action["runs"]["steps"]
                       if "ConnectionStrings__DefaultConnection" in step.get("env", {})]
        self.assertEqual(len(connections), 1)
        self.assertIn("Port=${{ env.PGPORT || '5432' }};", connections[0])
        jobs = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())["jobs"]
        smoke = next(step for step in jobs["docker-build"]["steps"] if step.get("name") == "Run Docker container")
        self.assertIn('Port=${PGPORT};', smoke["run"])


class HeavyRunnerContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())["jobs"]

    def test_compute_jobs_use_operator_label_with_hosted_fallback(self):
        for name in HEAVY_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"],
                                 "${{ vars.HONUA_CI_HEAVY_RUNNER || 'ubuntu-latest' }}")

    def test_full_server_builds_use_the_fork_guarded_heavy_pool_with_hosted_fallback(self):
        for name, pool in (("aot-build", TRUNK_FULL_POOL), ("core-package-compatibility", "")):
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], "${{ " + pool + FULL_BUILD_RUNNER)

    def test_hosted_jobs_stay_on_ubuntu_latest(self):
        for name in HOSTED_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], "ubuntu-latest")

    def test_native_and_browser_jobs_retain_supported_os_pins(self):
        for name in PINNED_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], "ubuntu-24.04")

    def test_reusable_jobs_delegate_runner_selection(self):
        for name, workflow in REUSABLE_JOBS.items():
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["uses"], workflow)
                self.assertNotIn("runs-on", self.jobs[name])

    def test_every_ci_job_has_a_runner_class(self):
        self.assertEqual(set(self.jobs), HEAVY_JOBS | HOSTED_JOBS | PINNED_JOBS | set(REUSABLE_JOBS) | {"build", "aot-build", "core-package-compatibility", SHARD_JOBS["ci.yml"][0], "server-tests-light"})

    def test_honua_light_runner_jobs_declare_no_services_or_containers(self):
        offenders = []
        for workflow in sorted((ROOT / ".github/workflows").glob("*.yml")):
            jobs = (yaml.safe_load(workflow.read_text()) or {}).get("jobs") or {}
            for name, job in jobs.items():
                if not isinstance(job, dict):
                    continue
                if "HONUA_LIGHT_RUNNER" in str(job.get("runs-on", "")) and (job.get("services") or job.get("container")):
                    offenders.append(f"{workflow.name}:{name}")
        self.assertEqual(offenders, [], f"HONUA_LIGHT_RUNNER jobs must not declare services or containers: {offenders}")

    def test_light_pr_gate_jobs_have_headroom_for_smaller_runners(self):
        jobs = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())["jobs"]
        for name in ("affected-shards-select", "ci-router-validation"):
            with self.subTest(job=name):
                self.assertGreaterEqual(jobs[name]["timeout-minutes"], 20)


PR_GATE_SELECTED_JOBS = {"pr-gate", "server-test-producer"}
SELECTED_RUNNER = (
    "${{ (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository)"
    " && needs.runner-select.outputs.runner || 'ubuntu-latest' }}"
)
PR_GATE_CONTROL_JOBS = {"runner-select", "affected-shards-select", "affected-shards", "ci-router-validation", "required"}
PR_GATE_LIGHT_ONLY_JOBS = {"flake-quarantine", "js-typecheck", "serving-smoke-verdict"}
# Jobs on the heavy pool, with the runner-select output that admits each of them.
PR_GATE_HEAVY_JOBS = {
    "fast-tests": "start_heavy",
    "fast-server-tests": "start_heavy",
    "previous-image-compatibility": "heavy_ready",
}
PR_GATE_HOSTED_ONLY_JOBS = {
    "protocol-client-tests", "postgres-compat", "aot-publish-smoke", "protocol-profiles",
}
PR_GATE_LIGHT_JOBS = PR_GATE_CONTROL_JOBS | PR_GATE_LIGHT_ONLY_JOBS | {"format"}
# All analyzer rows use fork-guarded HONUA_HEAVY_RUNNER when the heavy pool has room
# for them, keeping trunk qualify_build override and hosted fallback.
FORMAT_HEAVY_RUNNER = (
    "${{ github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/trunk'"
    " && inputs.qualify_build && fromJSON('{\"group\":\"honua-server-gate\",\"labels\":[\"honua-build\"]}')"
    " || matrix.format != 'true' && needs.runner-select.outputs.start_heavy == 'true' && " + TRUSTED_HEAVY_RUNNER
    + " || 'ubuntu-latest' }}"
)
CONTROL_LIGHT_RUNNER = (
    "${{ github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/trunk'"
    " && inputs.qualify_build && fromJSON('{\"group\":\"honua-server-gate\",\"labels\":[\"honua-build\"]}')"
    " || vars.HONUA_LIGHT_RUNNER"
    " && (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository)"
    " && (!github.event.workflow_run || github.event.workflow_run.head_repository.full_name == github.repository)"
    " && fromJSON(vars.HONUA_LIGHT_RUNNER) || 'ubuntu-latest' }}"
)
READY_ONLY = "github.event_name != 'pull_request' || !github.event.pull_request.draft"
DRAFT_FORMAT_ADMISSION = ("always() && !cancelled() && (needs.runner-select.result == 'success' "
                          "|| github.event.pull_request.draft == true)")
SELECT_SCRIPT = ROOT / "scripts/ci/select-gate-runner.sh"
AWS_STUB = """#!/usr/bin/env bash
echo "$*" >> "$AWS_STUB_LOG"
[[ -z "${AWS_STUB_FAIL:-}" ]] || exit 1
case "$*" in
  *set-desired-capacity*) ;;
  *DesiredCapacity*) echo "$AWS_STUB_DESIRED" ;;
  *InstanceId*) echo "$AWS_STUB_INSTANCE" ;;
  *get-parameter*) echo "$AWS_STUB_HEARTBEAT" ;;
esac
"""


class PrGateRunnerRoutingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())["jobs"]

    def test_only_producers_follow_runner_select(self):
        for name in PR_GATE_SELECTED_JOBS:
            with self.subTest(job=name):
                job = self.jobs[name]
                self.assertEqual(job["runs-on"], SELECTED_RUNNER)
                self.assertEqual(job["needs"], "runner-select")
                self.assertIsNone(job.get("if"))

    EARLY_CHECK_PROBE = JS_HELPERS + """const {expression, light, heavy, fork, selected, ready, draft, partition, isFormat} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const matrix = {'analyzer-partition': partition, 'analyzer-test-partition': 'server', 'test-group': 'architecture', format: isFormat};
const inputs = {qualify_build: false};
const github = {event_name: 'pull_request', ref: 'refs/pull/1/merge', repository: 'owner/repo', event: {pull_request: {draft, head: {repo: {full_name: fork ? 'fork/repo' : 'owner/repo'}}}}};
const needs = {'runner-select': {outputs: {runner: selected, start_heavy: ready}}};
const vars = {HONUA_PR_GATE_RUNNER: 'honua-build', HONUA_HEAVY_RUNNER: heavy, HONUA_LIGHT_RUNNER: light};
process.stdout.write(JSON.stringify(new Function('context', `const {github, inputs, matrix, needs, vars, fromJSON, contains, format} = context; return (${expression});`)({github, inputs, matrix, needs, vars, fromJSON: JSON.parse, ...EXPRESSION_HELPERS})));
"""

    def test_early_checks_require_fresh_heavy_proof_and_never_trust_forks(self):
        light_pool = {"group": "configured-light", "labels": ["configured-light"]}
        heavy_pool = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        for name, selected, ready, light, heavy, fork, draft, partition in product(
            ["runner-select", "format", "fast-tests"], ["honua-build", "ubuntu-latest"],
            ["true", "false", ""], ["", json.dumps(light_pool)], ["", json.dumps(heavy_pool)],
            [False, True], [False, True], ["all", "source", "tests"],
        ):
            is_format = "true" if partition == "all" else "false"
            if name == "runner-select":
                expected = light_pool if light and not fork else "ubuntu-latest"
            elif name == "format" and is_format == "true":
                expected = "ubuntu-latest"
            else:
                expected = heavy_pool if ready == "true" and heavy and not fork else "ubuntu-latest"
            runner = self.jobs[name]["runs-on"]
            expr = runner.removeprefix("${{").removesuffix("}}").strip() if runner.startswith("${{") else json.dumps(runner)
            context = {
                "expression": bracket_contexts(expr), "selected": selected, "ready": ready,
                "light": light, "heavy": heavy, "fork": fork, "draft": draft, "partition": partition, "isFormat": is_format,
            }
            with self.subTest(job=name, ready=ready, light=bool(light), heavy=bool(heavy), fork=fork, partition=partition):
                self.assertEqual(self.evaluate_routing(self.EARLY_CHECK_PROBE, context), expected)
        self.assertEqual(self.jobs["format"]["needs"], "runner-select")
        self.assertEqual(self.jobs["fast-tests"]["needs"], ["runner-select", "flake-quarantine"])
        self.assertEqual(self.jobs["fast-server-tests"]["needs"], ["runner-select", "server-test-producer", "flake-quarantine"])
        self.assertEqual(self.jobs["format"]["if"], DRAFT_FORMAT_ADMISSION)
        self.assertNotIn("if", self.jobs["fast-tests"])

    @staticmethod
    def evaluate_routing(probe, context):
        result = subprocess.run(
            ["node", "-e", probe], input=json.dumps(context),
            text=True, capture_output=True, check=True,
        )
        return json.loads(result.stdout)

    def test_pr_gate_control_and_format_jobs_use_build_host_pools_with_hosted_fallback(self):
        self.assertEqual(self.jobs["format"]["runs-on"], FORMAT_HEAVY_RUNNER)
        for name in PR_GATE_CONTROL_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], CONTROL_LIGHT_RUNNER)
        for name in PR_GATE_LIGHT_ONLY_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], LIGHT_ONLY_RUNNER)

    def test_light_qualification_is_a_default_off_boolean(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        dispatch = workflow[True]["workflow_dispatch"]
        self.assertIsInstance(dispatch, dict)
        self.assertEqual(set(dispatch["inputs"]), {"qualify_build"})
        qualification = dispatch["inputs"]["qualify_build"]
        self.assertEqual(qualification["type"], "boolean")
        self.assertIs(qualification["default"], False)

    def test_format_honors_trunk_qualify_override_and_start_heavy_with_fork_guard(self):
        probe = JS_HELPERS + """const {expression, event, ref, qualify, ready, heavy, fork, partition, isFormat} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const matrix = {'analyzer-partition': partition, 'analyzer-test-partition': 'other', format: isFormat};
const needs = {'runner-select': {outputs: {start_heavy: ready}}};
const inputs = {qualify_build: qualify};
const github = {event_name: event, ref, repository: 'owner/repo', event: {}};
if (event === 'pull_request') github.event.pull_request = {head: {repo: {full_name: fork ? 'fork/repo' : 'owner/repo'}}};
if (event === 'workflow_run') github.event.workflow_run = {head_repository: {full_name: fork ? 'fork/repo' : 'owner/repo'}};
const vars = {HONUA_HEAVY_RUNNER: heavy};
process.stdout.write(JSON.stringify(new Function('context', `const {github, inputs, matrix, needs, vars, fromJSON, contains, format} = context; return (${expression});`)({github, inputs, matrix, needs, vars, fromJSON: JSON.parse, ...EXPRESSION_HELPERS})));
"""
        heavy_pool = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        qualify_pool = {"group": "honua-server-gate", "labels": ["honua-build"]}
        for event, ref, qualify, ready, heavy, fork, partition in product(
            ["workflow_dispatch", "pull_request", "workflow_run"],
            ["refs/heads/trunk", "refs/heads/feature", "refs/tags/trunk"],
            [True, False], ["true", "false"], ["", json.dumps(heavy_pool)], [True, False], ["all", "source", "tests"],
        ):
            is_format = "true" if partition == "all" else "false"
            trusted = event not in {"pull_request", "workflow_run"} or not fork
            if event == "workflow_dispatch" and ref == "refs/heads/trunk" and qualify:
                expected = qualify_pool
            elif is_format != "true" and ready == "true" and heavy and trusted:
                expected = heavy_pool
            else:
                expected = "ubuntu-latest"
            context = {"expression": bracket_contexts(self.jobs["format"]["runs-on"][3:-2].strip()),
                       "event": event, "ref": ref, "qualify": qualify, "ready": ready,
                       "heavy": heavy, "fork": fork, "partition": partition, "isFormat": is_format}
            with self.subTest(event=event, ref=ref, qualify=qualify, ready=ready, heavy=bool(heavy), fork=fork, partition=partition):
                self.assertEqual(self.evaluate_routing(probe, context), expected)

    def test_control_jobs_use_fork_guarded_light_runner_with_hosted_fallback(self):
        probe = JS_HELPERS + """const {expression, event, ref, qualify, light, fork} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const inputs = {qualify_build: qualify};
const github = {event_name: event, ref, repository: 'owner/repo', event: {}};
if (event === 'pull_request') github.event.pull_request = {head: {repo: {full_name: fork ? 'fork/repo' : 'owner/repo'}}};
if (event === 'workflow_run') github.event.workflow_run = {head_repository: {full_name: fork ? 'fork/repo' : 'owner/repo'}};
const vars = {HONUA_LIGHT_RUNNER: light};
process.stdout.write(JSON.stringify(new Function('context', `const {github, inputs, vars, fromJSON} = context; return (${expression});`)({github, inputs, vars, fromJSON: JSON.parse})));
"""
        qualify_pool = {"group": "honua-server-gate", "labels": ["honua-build"]}
        configured_pool = {"group": "configured-light", "labels": ["configured-light"]}
        for name, event, ref, qualify, light, fork in product(
            PR_GATE_CONTROL_JOBS,
            ["workflow_dispatch", "pull_request", "workflow_run"],
            ["refs/heads/trunk", "refs/heads/feature"],
            [True, False], ["", json.dumps(configured_pool)], [True, False],
        ):
            trusted = event not in {"pull_request", "workflow_run"} or not fork
            if event == "workflow_dispatch" and ref == "refs/heads/trunk" and qualify:
                expected = qualify_pool
            elif light and trusted:
                expected = configured_pool
            else:
                expected = "ubuntu-latest"
            context = {
                "expression": self.jobs[name]["runs-on"][3:-2].strip(),
                "event": event, "ref": ref, "qualify": qualify, "light": light, "fork": fork,
            }
            with self.subTest(job=name, event=event, ref=ref, qualify=qualify, light=bool(light), fork=fork):
                self.assertEqual(self.evaluate_routing(probe, context), expected)

    def test_light_jobs_pin_temp_to_the_runner_directory_before_other_work(self):
        for name in PR_GATE_LIGHT_JOBS:
            with self.subTest(job=name):
                step = self.jobs[name]["steps"][0]
                self.assertEqual(step["name"], "Use the job's own temp directory")
                for key in ("TMPDIR", "TEMP", "TMP"):
                    self.assertIn(f'echo "{key}=${{RUNNER_TEMP}}"', step["run"])
                self.assertIn("GITHUB_ENV", step["run"])

    def test_build_host_jobs_pin_temp_to_the_runner_directory_before_other_work(self):
        for name in PR_GATE_SELECTED_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["steps"][0]["name"], "Use the job's own temp directory")

    def test_only_hosted_pinned_jobs_stay_on_ubuntu_latest(self):
        shards = {SHARD_JOBS["pr-gate.yml"][0], "affected-shard-held"}
        classified = PR_GATE_SELECTED_JOBS | PR_GATE_LIGHT_JOBS | set(PR_GATE_HEAVY_JOBS) | shards
        self.assertEqual(set(self.jobs) - classified, PR_GATE_HOSTED_ONLY_JOBS)
        for name in PR_GATE_HOSTED_ONLY_JOBS:
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"], "ubuntu-latest")

    def test_heavy_pr_gate_jobs_use_the_fork_guarded_heavy_pool(self):
        for name, admission in PR_GATE_HEAVY_JOBS.items():
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["runs-on"],
                                 READY_HEAVY_RUNNER if admission == "heavy_ready" else START_HEAVY_RUNNER)
                needs = self.jobs[name]["needs"]
                needs = [needs] if isinstance(needs, str) else needs
                self.assertIn("runner-select", needs)
                step = self.jobs[name]["steps"][0]
                self.assertEqual(step["name"], "Use the job's own temp directory")
        probe = JS_HELPERS + """const {expression, admission, ready, fork, heavy} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const github = {event_name: 'pull_request', ref: 'refs/pull/1/merge', repository: 'owner/repo', event: {pull_request: {head: {repo: {full_name: fork ? 'fork/repo' : 'owner/repo'}}}}};
const needs = {'runner-select': {outputs: {[admission]: ready}}};
const vars = {HONUA_HEAVY_RUNNER: heavy};
process.stdout.write(JSON.stringify(new Function('context', `const {github, needs, vars, fromJSON} = context; return (${expression});`)({github, needs, vars, fromJSON: JSON.parse})));
"""
        pool = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        for name, ready, fork, configured in product(
            sorted(PR_GATE_HEAVY_JOBS), ["true", "false", ""], [False, True], [False, True],
        ):
            context = {"expression": bracket_contexts(self.jobs[name]["runs-on"][3:-2].strip()),
                       "admission": PR_GATE_HEAVY_JOBS[name],
                       "ready": ready, "fork": fork, "heavy": json.dumps(pool) if configured else ""}
            expected = pool if ready == "true" and configured and not fork else "ubuntu-latest"
            with self.subTest(job=name, ready=ready, fork=fork, configured=configured):
                self.assertEqual(self.evaluate_routing(probe, context), expected)

    def test_fast_tests_isolate_temp_and_skip_hosted_only_cleanup(self):
        steps = self.jobs["fast-tests"]["steps"]
        self.assertEqual(steps[0]["name"], "Use the job's own temp directory")
        cleanup = next(step for step in steps if step.get("name") == "Free disk space")
        self.assertTrue(cleanup["if"].endswith(" && runner.environment == 'github-hosted'"))
        self.assertIn("sudo", cleanup["run"])
        for name in ("format", "fast-tests", "fast-server-tests"):
            with self.subTest(job=name):
                env = self.jobs[name]["env"]
                self.assertEqual(env["DOTNET_PROCESSOR_COUNT"], "4")
                self.assertEqual(env["DOTNET_CLI_USE_MSBUILD_SERVER"], "false")
                self.assertEqual(env["MSBUILDDISABLENODEREUSE"], "1")
                self.assertEqual(env["DOTNET_GCHeapHardLimitPercent"], "65")

    def test_heavy_proof_flows_through_existing_dependencies(self):
        self.assertEqual(self.jobs["runner-select"]["outputs"]["heavy_ready"],
                         "${{ steps.select.outputs.heavy_ready || 'false' }}")
        self.assertEqual(self.jobs["runner-select"]["outputs"]["start_heavy"],
                         "${{ steps.select.outputs.start_heavy || 'false' }}")
        select = next(step for step in self.jobs["runner-select"]["steps"] if step.get("id") == "select")
        self.assertEqual(select["env"]["HONUA_HEAVY_RUNNER"], "${{ vars.HONUA_HEAVY_RUNNER }}")
        self.assertEqual(self.jobs["pr-gate"]["outputs"]["heavy_ready"],
                         "${{ needs.runner-select.outputs.heavy_ready }}")
        self.assertEqual(self.jobs["affected-shard"]["needs"],
                         ["affected-shards-select", "server-test-producer", "runner-select", "flake-quarantine"])
        self.assertEqual(self.jobs["affected-shard-held"]["needs"],
                         ["affected-shards-select", "pr-gate", "server-test-producer", "flake-quarantine"])
        self.assertEqual(
            self.jobs["affected-shard-held"]["runs-on"],
            "${{ needs.pr-gate.outputs.heavy_ready == 'true' && " + HEAVY_SHARD_RUNNER + " || 'ubuntu-latest' }}",
        )

    def test_only_proven_same_repo_marked_shards_use_build_host_pools(self):
        probe = """const {expression, ready, fork, marked, poolName, heavy, overflow} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const github = {repository: 'owner/repo', event: {pull_request: {head: {repo: {full_name: fork ? 'fork/repo' : 'owner/repo'}}}}};
const needs = {'pr-gate': {outputs: {heavy_ready: ready}}, 'runner-select': {outputs: {heavy_ready: ready}}};
const vars = {HONUA_HEAVY_RUNNER: heavy, HONUA_PR_OVERFLOW_RUNNER: overflow};
const matrix = marked === null ? {} : {heavy: marked, runner_pool: poolName};
process.stdout.write(JSON.stringify(new Function('context', `const {github, needs, vars, matrix, fromJSON} = context; return (${expression});`)({github, needs, vars, matrix, fromJSON: JSON.parse})));
"""
        heavy_pool = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        overflow_pool = {"group": "honua-trunk-full", "labels": ["honua-trunk-full"]}
        for job in ("affected-shard", "affected-shard-held"):
            expression = self.jobs[job]["runs-on"].removeprefix("${{").removesuffix("}}").strip()
            expression = expression.replace("needs.runner-select", "needs['runner-select']").replace("needs.pr-gate", "needs['pr-gate']")
            for ready, fork, marked, pool_name, heavy_cfg, overflow_cfg in product(
                ["true", "false", ""], [False, True], [True, False, None], ["overflow", "heavy"], [False, True], [False, True]
            ):
                context = {
                    "expression": expression, "ready": ready, "fork": fork,
                    "marked": marked, "poolName": pool_name,
                    "heavy": json.dumps(heavy_pool) if heavy_cfg else "",
                    "overflow": json.dumps(overflow_pool) if overflow_cfg else "",
                }
                if ready == "true" and not fork and marked is True:
                    if pool_name == "overflow" and overflow_cfg:
                        expected = overflow_pool
                    elif heavy_cfg:
                        expected = heavy_pool
                    else:
                        expected = "ubuntu-latest"
                else:
                    expected = "ubuntu-latest"
                with self.subTest(job=job, ready=ready, fork=fork, marked=marked, pool=pool_name, heavy=heavy_cfg, overflow=overflow_cfg):
                    self.assertEqual(self.evaluate_routing(probe, context), expected)

    def test_selection_cannot_fail_and_is_inert_without_the_variable_or_in_enforce_mode(self):
        select = self.jobs["runner-select"]
        self.assertEqual(select["if"], READY_ONLY)
        self.assertEqual(select["outputs"]["runner"], "${{ steps.select.outputs.runner || 'ubuntu-latest' }}")
        self.assertEqual(select["permissions"], {"contents": "read", "id-token": "write"})
        for step in select["steps"]:
            with self.subTest(step=step.get("name") or step.get("uses")):
                if step.get("name") == "Use the job's own temp directory":
                    self.assertNotIn("if", step)
                    self.assertEqual(step["timeout-minutes"], 1)
                    continue
                self.assertTrue(step["if"].startswith("vars.HONUA_PR_GATE_RUNNER != '' && env.REVIEW_FIRST_MODE != 'enforce'"))
                self.assertTrue(step["continue-on-error"])
        self.assertLess(sum(step["timeout-minutes"] for step in select["steps"]), select["timeout-minutes"])


WAKE_CREDENTIALS = {"AWS_ACCESS_KEY_ID": "stub"}
FAILING_AWS = {**WAKE_CREDENTIALS, "AWS_STUB_FAIL": "1"}


@dataclass(frozen=True)
class HostScenario:
    label: str = "honua-build"
    desired: str = "1"
    instance: str = "i-current"
    heartbeat: str = "{}"


def heartbeat(idle, instance="i-current", age=0):
    return f'{{"instance": "{instance}", "at": {int(time.time()) - age}, "idle": {idle}}}'


class GateRunnerSelectionTests(unittest.TestCase):
    def test_sparse_selector_checkouts_include_shared_heartbeat_validator(self):
        for workflow, job in (("pr-gate.yml", "runner-select"), ("advisory-runner-select.yml", "select")):
            jobs = yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text())["jobs"]
            checkout = next(step for step in jobs[job]["steps"] if "sparse-checkout" in step.get("with", {}))
            self.assertIn("scripts/ci/gate-runner-heartbeat.sh", checkout["with"]["sparse-checkout"].splitlines())

    def run_selection_details(self, scenario, environment):
        """Runs the selector against a stubbed aws CLI; returns its output and the aws calls."""
        with tempfile.TemporaryDirectory() as scratch:
            scratch = Path(scratch)
            stub = scratch / "aws"
            stub.write_text(AWS_STUB)
            stub.chmod(0o755)
            output = scratch / "output"
            log = scratch / "aws.log"
            log.touch()
            inherited = {key: value for key, value in os.environ.items()
                         if key not in {"AWS_ACCESS_KEY_ID", "GITHUB_STEP_SUMMARY", "HONUA_HEAVY_RUNNER"}}
            env = {
                **inherited,
                "PATH": f"{scratch}{os.pathsep}{os.environ['PATH']}",
                "GITHUB_OUTPUT": str(output),
                "GATE_RUNNER_WAIT_SECONDS": "0",
                "HONUA_PR_GATE_RUNNER": scenario.label,
                "AWS_STUB_LOG": str(log),
                "AWS_STUB_DESIRED": scenario.desired,
                "AWS_STUB_INSTANCE": scenario.instance,
                "AWS_STUB_HEARTBEAT": scenario.heartbeat,
                **environment,
            }
            subprocess.run(["bash", str(SELECT_SCRIPT)], env=env, check=True, capture_output=True, timeout=30)
            fields = dict(line.split("=", 1) for line in output.read_text().splitlines())
            return fields, log.read_text()

    def run_selection(self, scenario, environment):
        fields, calls = self.run_selection_details(scenario, environment)
        return f"runner={fields['runner']}", calls

    def selected_runner(self, scenario, environment=WAKE_CREDENTIALS):
        return self.run_selection(scenario, environment)[0]

    def test_heavy_proof_is_independent_and_fails_closed(self):
        fresh = json.loads(heartbeat(idle=0))
        pool = {"version": 1, "idle": 2}
        cases = [
            ({"idle": 0, "heavy": pool}, "honua-build", "true"),
            ({"idle": 0, "heavy": {"version": 1, "idle": 0}}, "honua-build", "true"),
            ({"idle": 0, "heavy": {"version": 1, "idle": 1}}, "honua-build", "true"),
            ({"idle": 0, "heavy": {"version": 1, "idle": 8}}, "honua-build", "true"),
            ({"idle": 0, "heavy": {"version": 1, "idle": 20}}, "honua-build", "true"),
            ({"idle": 2, "heavy": {"version": 1, "idle": 0}}, "honua-build", "true"),
            ({"idle": 2}, "honua-build", "false"),
            ({"idle": 2, "heavy": None}, "honua-build", "false"),
            ({"idle": 2, "heavy": []}, "honua-build", "false"),
            ({"idle": 2, "heavy": {"version": 2, "idle": 2}}, "honua-build", "false"),
            ({"idle": 2, "heavy": {"version": 1, "idle": "2"}}, "honua-build", "false"),
            ({"idle": 2, "heavy": {"version": 1, "idle": 1.5}}, "honua-build", "false"),
            ({"idle": 2, "heavy": {"version": 1, "idle": -1}}, "honua-build", "false"),
            ({"idle": 2, "heavy": {"version": 1, "idle": 65}}, "honua-build", "false"),
            ({"instance": "i-old", "heavy": pool}, "ubuntu-latest", "false"),
            ({"at": int(time.time()) - 600, "heavy": pool}, "ubuntu-latest", "false"),
            ({"at": int(time.time()) + 600, "heavy": pool}, "ubuntu-latest", "false"),
            ({"at": "invalid", "heavy": pool}, "ubuntu-latest", "false"),
        ]
        for overrides, runner, ready in cases:
            with self.subTest(overrides=overrides):
                scenario = HostScenario(heartbeat=json.dumps({**fresh, **overrides}))
                fields, _ = self.run_selection_details(scenario, WAKE_CREDENTIALS)
                self.assertEqual(fields, {"runner": runner, "heavy_ready": ready, "start_heavy": "false"})
        for invalid in ["{", "null", "[]", "{}"]:
            with self.subTest(invalid=invalid):
                fields, _ = self.run_selection_details(HostScenario(heartbeat=invalid), WAKE_CREDENTIALS)
                self.assertEqual(fields, {"runner": "ubuntu-latest", "heavy_ready": "false", "start_heavy": "false"})

    def test_multiple_heartbeat_documents_never_admit_either_pool(self):
        fresh = json.loads(heartbeat(idle=2))
        fresh["heavy"] = {"version": 1, "idle": 2}
        proof = json.dumps(fresh)
        for payload in ("{}\n" + proof, proof + "\n{}", proof + "\n" + proof, ""):
            with self.subTest(payload=payload):
                fields, _ = self.run_selection_details(HostScenario(heartbeat=payload), WAKE_CREDENTIALS)
                self.assertEqual(fields, {"runner": "ubuntu-latest", "heavy_ready": "false", "start_heavy": "false"})

    def test_online_build_host_takes_start_jobs_only_with_a_free_heavy_runner_for_each(self):
        pool = {**WAKE_CREDENTIALS, "HONUA_HEAVY_RUNNER": '{"group":"honua-heavy","labels":["honua-heavy"]}'}
        for idle, heavy_idle, start_heavy in (
            (2, 8, "true"), (0, 7, "true"), (0, 20, "true"),
            (2, 6, "false"), (1, 4, "false"), (2, 0, "false"), (0, 0, "false"),
        ):
            proof = json.loads(heartbeat(idle=idle))
            proof["heavy"] = {"version": 1, "idle": heavy_idle}
            with self.subTest(idle=idle, heavy_idle=heavy_idle):
                fields, _ = self.run_selection_details(HostScenario(heartbeat=json.dumps(proof)), pool)
                self.assertEqual(
                    fields,
                    {"runner": "honua-build", "heavy_ready": "true", "start_heavy": start_heavy},
                )

    def test_valid_heavy_runner_selectors_enable_all_start_jobs(self):
        proof = json.loads(heartbeat(idle=0))
        proof["heavy"] = {"version": 1, "idle": 8}
        for configured, enabled in (
            ('{"group":"honua-heavy","labels":["honua-heavy"]}', True),
            ('{"group":"honua-heavy","labels":"honua-heavy"}', True),
            ('{"group":"honua-heavy"}', True),
            ('["honua-heavy"]', True),
            ('"honua-heavy"', True),
            ("", False),
            ("[]", False),
            ('{"group":""}', False),
            ('{"group":"honua-heavy","labels":[]}', False),
            ('{"labels":["honua-heavy"]}', False),
            ('"honua-heavy"\n"other"', False),
            ("{", False),
        ):
            with self.subTest(configured=configured):
                environment = {**WAKE_CREDENTIALS, "HONUA_HEAVY_RUNNER": configured}
                fields, _ = self.run_selection_details(HostScenario(heartbeat=json.dumps(proof)), environment)
                self.assertEqual(fields["runner"], "honua-build")
                self.assertEqual(fields["heavy_ready"], "true")
                self.assertEqual(fields["start_heavy"], "true" if enabled else "false")

    def test_stale_or_invalid_proof_keeps_producers_and_start_jobs_hosted(self):
        fresh = json.loads(heartbeat(idle=0))
        cases = [
            (json.dumps({**fresh, "heavy": {"version": 1, "idle": 65}}), '["honua-heavy"]', "honua-build", "false"),
            (json.dumps({**fresh, "instance": "i-old", "heavy": {"version": 1, "idle": 8}}), '["honua-heavy"]', "ubuntu-latest", "false"),
            (json.dumps({**fresh, "at": int(time.time()) - 600, "heavy": {"version": 1, "idle": 8}}), '["honua-heavy"]', "ubuntu-latest", "false"),
        ]
        for payload, configured, runner, ready in cases:
            with self.subTest(payload=payload):
                environment = {**WAKE_CREDENTIALS, "HONUA_HEAVY_RUNNER": configured}
                fields, _ = self.run_selection_details(HostScenario(heartbeat=payload), environment)
                self.assertEqual(fields, {"runner": runner, "heavy_ready": ready, "start_heavy": "false"})

    def test_unset_label_selects_hosted_without_touching_aws(self):
        self.assertEqual(self.run_selection(HostScenario(label=""), WAKE_CREDENTIALS), ("runner=ubuntu-latest", ""))

    def test_missing_wake_credentials_select_hosted(self):
        self.assertEqual(self.selected_runner(HostScenario(), {}), "runner=ubuntu-latest")

    def test_fresh_heartbeat_with_two_idle_runners_selects_the_label(self):
        output, calls = self.run_selection(HostScenario(heartbeat=heartbeat(idle=2)), WAKE_CREDENTIALS)
        self.assertEqual(output, "runner=honua-build")
        self.assertNotIn("set-desired-capacity", calls)

    def test_busy_online_host_keeps_build_host_runner_instead_of_exiling_to_hosted(self):
        self.assertEqual(self.selected_runner(HostScenario(heartbeat=heartbeat(idle=1))), "runner=honua-build")
        self.assertEqual(self.selected_runner(HostScenario(heartbeat=heartbeat(idle=0))), "runner=honua-build")

    def test_heartbeat_from_a_replaced_or_silent_host_is_not_ready(self):
        for stale in (heartbeat(idle=2, instance="i-previous"), heartbeat(idle=2, age=600)):
            with self.subTest(heartbeat=stale):
                self.assertEqual(self.selected_runner(HostScenario(heartbeat=stale)), "runner=ubuntu-latest")

    def test_stopped_host_is_woken_and_the_gate_falls_back(self):
        output, calls = self.run_selection(HostScenario(desired="0", instance="None"), WAKE_CREDENTIALS)
        self.assertEqual(output, "runner=ubuntu-latest")
        self.assertIn("set-desired-capacity --auto-scaling-group-name honua-lane-build-host --desired-capacity 1", calls)

    def test_aws_failure_selects_hosted(self):
        self.assertEqual(self.selected_runner(HostScenario(), FAILING_AWS), "runner=ubuntu-latest")


class CiProducerRoutingTests(unittest.TestCase):
    def test_producer_uses_the_shared_advisory_selector(self):
        jobs = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())["jobs"]
        selector, build = jobs["producer-runner"], jobs["build"]
        self.assertEqual(build["runs-on"], PRODUCER_RUNNER)
        self.assertEqual(selector["if"], build["if"])
        self.assertIn("producer-runner", build["needs"])
        self.assertEqual(selector["with"]["hosted-runner"], "ubuntu-latest")
        self.assertEqual(selector["secrets"], {"wake-role": "${{ secrets.HONUA_PR_GATE_WAKE_ROLE_ARN }}"})
        self.assertEqual(selector["permissions"], {"contents": "read", "id-token": "write"})

    def test_producer_takes_the_selected_heavy_pool_else_hosted(self):
        heavy = {"group": "honua-heavy", "labels": ["honua-heavy"]}
        for selected, expected in ((json.dumps(heavy), heavy), ('"ubuntu-latest"', "ubuntu-latest"), ("", "ubuntu-latest")):
            with self.subTest(selected=selected):
                self.assertEqual(evaluate_producer_runner(selected), expected)

    def test_producer_bounds_workers_and_contains_setup_failure(self):
        build = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())["jobs"]["build"]
        self.assertEqual(build["env"]["DOTNET_PROCESSOR_COUNT"], "4")
        self.assertEqual(build["env"]["DOTNET_CLI_USE_MSBUILD_SERVER"], "false")
        self.assertEqual(build["env"]["MSBUILDDISABLENODEREUSE"], "1")
        self.assertNotIn("DOTNET_INSTALL_DIR", build["env"])
        self.assertIn(
            'echo "DOTNET_INSTALL_DIR=$RUNNER_TEMP/honua-ci-producer-sdk" >> "$GITHUB_ENV"',
            build["steps"][0]["run"],
        )
        for step in build["steps"]:
            if "sudo " in step.get("run", ""):
                self.assertEqual(step["if"], "runner.environment == 'github-hosted'")
            if step.get("run", "").startswith(("dotnet build ", "scripts/ci/dotnet-restore-retry.sh ")):
                self.assertIn("-maxcpucount:4", step["run"])


def evaluate_producer_runner(selected):
    """Evaluates the Build & Format runs-on expression for one selector output."""
    expression = PRODUCER_RUNNER.removeprefix("${{").removesuffix("}}").strip()
    expression = bracket_contexts(expression).replace("outputs.trunk-full-runner", "outputs['trunk-full-runner']")
    probe = ("const {expression, selected} = JSON.parse(require('fs').readFileSync(0, 'utf8'));"
             "const needs = {'producer-runner': {outputs: {runner: selected}}}, github = {ref: 'refs/heads/trunk', event_name: 'schedule', run_attempt: '1'};"
             "process.stdout.write(JSON.stringify(new Function('needs', 'github', 'fromJSON',"
             " `return (${expression});`)(needs, github, JSON.parse)));")
    context = json.dumps({"expression": expression, "selected": selected})
    result = subprocess.run(["node", "-e", probe], input=context, text=True, capture_output=True, check=True)
    return json.loads(result.stdout)


if __name__ == "__main__":
    unittest.main()
