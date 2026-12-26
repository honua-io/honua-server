#!/usr/bin/env python3
"""Exercise draft admission and cancellation in the actual PR workflows."""

import json
import os
import re
from pathlib import Path
import subprocess
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[3]
WORKFLOWS = ROOT / ".github/workflows"
HEAVY = (
    "codeql.yml", "compose-release-lifecycle.yml", "export-portolan-check.yml", "geoarrow-interop-fixture.yml",
    "geoparquet-interop.yml",
    "serving-image-boundary.yml", "worker-gdal-image.yml",
)
DRAFT_GUARD = "github.event_name != 'pull_request' || !github.event.pull_request.draft"


def workflow(name):
    return yaml.load((WORKFLOWS / name).read_text(), Loader=yaml.BaseLoader)


def workflow_jobs(names):
    for name in names:
        for key, job in workflow(name)["jobs"].items():
            yield name, key, job


def job_scripts(job):
    return "\n".join(step.get("with", {}).get("script", "") for step in job["steps"])


def pr_admissions():
    for path in sorted(WORKFLOWS.glob("*.y*ml")):
        definition = workflow(path.name)
        triggers = definition.get("on", {})
        if "pull_request" not in triggers and "pull_request_target" not in triggers:
            continue
        for job in definition["jobs"].values():
            if not job.get("needs"):
                yield path.name, definition.get("concurrency", job.get("concurrency", {}))


def evaluate(condition, event, context=None):
    context = context or {}
    expression = condition.removeprefix("${{").removesuffix("}}").strip()
    expression = expression.replace("needs.runner-select", 'needs["runner-select"]')
    expression = re.sub(r"\.\*\.([A-Za-z_][A-Za-z0-9_]*)", r"?.map(item => item.\1)", expression)
    for step_id in ("docs-only", "generated-only"):
        expression = expression.replace(f"steps.{step_id}", f'steps["{step_id}"]')
    probe = r"""const {expression, github, needs, cancelled, env, steps, matrix} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const contains = (haystack, needle) => Array.isArray(haystack) ? haystack.includes(needle) : String(haystack ?? '').toLowerCase().includes(String(needle ?? '').toLowerCase());
process.stdout.write(JSON.stringify(new Function('github', 'needs', 'always', 'cancelled', 'inputs', 'vars', 'fromJSON', 'env', 'steps', 'matrix', 'format', 'contains', `return (${expression});`)(github, needs, () => true, () => cancelled, {server_image: '', existing_image: ''}, {GP_CANARY_URL: ''}, JSON.parse, env, steps, matrix, (template, ...args) => template.replace(/\{(\d+)\}/g, (_, index) => args[Number(index)]), contains)));
"""
    result = subprocess.run(["node", "-e", probe], input=json.dumps({
        "expression": expression, "github": event, "needs": context.get("needs", {}),
        "cancelled": context.get("cancelled", False),
        "env": context.get("env", {}), "steps": context.get("steps", {}),
        "matrix": context.get("matrix", {}),
    }), text=True, capture_output=True, check=True, timeout=10)
    return json.loads(result.stdout)


class PullRequestLoadTests(unittest.TestCase):
    def test_heavy_jobs_refuse_drafts_and_admit_ready_prs(self):
        for name, key, job in workflow_jobs(HEAVY):
            with self.subTest(workflow=name, job=key):
                condition = job.get("if", "true")
                self.assertIn(DRAFT_GUARD, condition)
                # The shared publish authorization runs only for a publishing dispatch, never for a PR.
                if job.get("needs") or job.get("uses") == "./.github/workflows/publish-authorization.yml":
                    continue
                event = {"event_name": "pull_request", "event": {
                    "pull_request": {"draft": True, "user": {"login": "contributor"}},
                }}
                self.assertFalse(evaluate(condition, event))
                event["event"]["pull_request"]["draft"] = False
                self.assertTrue(evaluate(condition, event))
                self.assertTrue(evaluate(condition, {"event_name": "workflow_dispatch", "event": {}}))

    def test_heavy_workflows_wake_on_readiness_and_cancel_on_draft_conversion(self):
        expected = {"opened", "reopened", "synchronize", "ready_for_review", "converted_to_draft"}
        for name in HEAVY:
            with self.subTest(workflow=name):
                types = workflow(name)["on"]["pull_request"].get("types", [])
                self.assertTrue(expected <= set(types), types)

    def test_each_pr_workflow_scopes_admission_by_pr_number(self):
        for name, concurrency in pr_admissions():
            with self.subTest(workflow=name):
                self.assertIn("github.event.pull_request.number", concurrency.get("group", ""))
                cancellation = concurrency.get("cancel-in-progress")
                if name == "pull-request-event-bridge.yml":
                    # Queued helper: a cancelled bridge run is a red mark on the PR
                    # page, and each completion re-reads the live pull request.
                    self.assertEqual(cancellation, "false")
                    self.assertEqual(concurrency.get("queue"), "max")
                elif name == "normalize-derived-artifacts.yml":
                    self.assertEqual(cancellation, "true")
                    self.assertNotIn("queue", concurrency)
                elif name in ("clean-code.yml", "repo-hygiene.yml"):
                    # Light required checks: only a new head cancels a running
                    # run; same-head events queue so the newest suite finishes.
                    self.assertEqual(cancellation, "${{ github.event.action == 'synchronize' }}")
                else:
                    triggers = workflow(name)["on"]
                    event_expr = (
                        "${{ github.event_name == 'pull_request_target' }}"
                        if "pull_request_target" in triggers and "pull_request" not in triggers
                        else "${{ github.event_name == 'pull_request' }}"
                    )
                    self.assertIn(cancellation, ("true", event_expr))

    def test_non_generating_normalization_events_cannot_cancel_producer(self):
        producer = workflow("normalize-derived-artifacts.yml")
        group = producer["concurrency"]["group"]

        def admission(action, **subject):
            event = {"event_name": "pull_request", "event": {
                "action": action, "pull_request": {"number": subject.get("number", 7639),
                    "draft": subject.get("draft", False), "head": {"sha": subject.get("head", "head-b")}},
                "changes": {"base": {"ref": {"from": subject.get("base_from")}}},
            }}
            return re.sub(r"\$\{\{.*?\}\}", lambda match: str(evaluate(match[0], event)), group)

        ready = admission("ready_for_review")
        for action in ("opened", "synchronize", "converted_to_draft", "edited"):
            self.assertNotEqual(admission(action, draft=True), ready, action)
        # A title/body edit during generation supplies no replacement envelope.
        self.assertNotEqual(admission("edited"), ready)
        self.assertEqual(admission("edited", base_from="old-base"), ready)
        self.assertEqual(admission("synchronize"), ready)
        self.assertNotEqual(admission("synchronize", number=7640), ready)
        # A delayed event for A must not cancel B and then shed as stale.
        for action in ("opened", "reopened", "synchronize", "ready_for_review", "edited"):
            self.assertNotEqual(admission(action, head="head-a", base_from="old-base"), ready, action)

    def test_normalization_cancels_only_eligible_pr_work(self):
        definition = workflow("normalize-derived-artifacts.yml")
        group = definition["concurrency"]["group"]
        self.assertEqual(definition["concurrency"]["cancel-in-progress"], "true")
        self.assertIn("!github.event.pull_request.draft", group)
        self.assertIn("github.event.changes.base.ref.from != null", group)
        self.assertIn("format('ignored-{0}', github.run_id)", group)
        condition = definition["jobs"]["generate"]["if"]
        for draft, action, changes, admitted in (
            (True, "synchronize", {}, False),
            (False, "synchronize", {}, True),
            (False, "ready_for_review", {}, True),
            (False, "edited", {"base": {"ref": {"from": "old-base"}}}, True),
            (False, "edited", {"base": {"ref": {"from": None}}}, False),
        ):
            with self.subTest(draft=draft, action=action, changes=changes):
                event = {"event_name": "pull_request", "event": {
                    "pull_request": {"draft": draft}, "action": action, "changes": changes,
                }}
                self.assertEqual(evaluate(condition, event), admitted)

    def test_stale_draft_events_cannot_cancel_ready_gate(self):
        gate = workflow("pr-gate.yml")
        group = gate["concurrency"]["group"]

        def admission(action, *, draft, number=7639):
            event = {"event_name": "pull_request", "ref": "refs/pull/7639/merge", "event": {
                "action": action, "pull_request": {"number": number, "draft": draft},
            }}
            return re.sub(r"\$\{\{.*?\}\}", lambda match: str(evaluate(match[0], event)), group)

        ready = admission("ready_for_review", draft=False)
        # GitHub may deliver a draft push after readiness starts the full gate.
        # Cancellation is safe only within the same readiness state and PR.
        for action in ("opened", "synchronize", "converted_to_draft"):
            with self.subTest(action=action):
                self.assertNotEqual(admission(action, draft=True), ready)
        self.assertEqual(admission("synchronize", draft=False), ready)
        self.assertEqual(admission("opened", draft=True), admission("synchronize", draft=True))
        self.assertNotEqual(admission("ready_for_review", draft=False, number=7640), ready)
        self.assertEqual(gate["concurrency"]["cancel-in-progress"], "true")

    def test_required_checks_keep_draft_admission_and_names(self):
        gate = workflow("pr-gate.yml")
        self.assertIn("ready_for_review", gate["on"]["pull_request"].get("types", []))
        self.assertIn("converted_to_draft", gate["on"]["pull_request"].get("types", []))
        # Ready runs report the exact required contexts. A draft run must not:
        # a ready transition creates them only after its heavy needs finish.
        for key, context in (("required", "PR Gate"), ("affected-shards", "PR Gate / Affected shards")):
            name = gate["jobs"][key]["name"]
            ready = evaluate(name, {"event_name": "pull_request", "event": {"pull_request": {"draft": False}}})
            self.assertEqual(ready, context, key)
            draft = evaluate(name, {"event_name": "pull_request", "event": {"pull_request": {"draft": True}}})
            self.assertEqual(draft, f"{context} (draft)", key)
        required = ("clean-code.yml", "repo-hygiene.yml")
        for name, key, job in workflow_jobs(required):
            with self.subTest(workflow=name, job=key):
                self.assertNotIn("draft", job.get("if", ""))

    def test_gate_heavy_jobs_refuse_drafts(self):
        jobs = workflow("pr-gate.yml")["jobs"]
        heavy = ["pr-gate", "fast-tests", "fast-server-tests", "ci-router-validation", "previous-image-compatibility"]
        if "server-test-producer" in jobs:
            heavy.append("server-test-producer")
        draft = {"event_name": "pull_request", "event": {"pull_request": {"draft": True}}}
        self.assertEqual(jobs["runner-select"]["if"], DRAFT_GUARD)
        # Draft-admission evidence reads a skipped runner select as a draft; that
        # holds only while its draft guard is the sole way it can be skipped.
        self.assertNotIn("needs", jobs["runner-select"])
        self.assertFalse(evaluate(DRAFT_GUARD, draft))
        for key in heavy:
            with self.subTest(job=key):
                # A job without its own condition is skipped when a needed job is
                # skipped, so runner-selected jobs inherit the runner-select guard.
                if "if" in jobs[key]:
                    self.assertEqual(jobs[key]["if"], DRAFT_GUARD)
                else:
                    needs = jobs[key]["needs"]
                    needs = [needs] if isinstance(needs, str) else needs
                    self.assertIn("runner-select", needs)
                    for dependency in needs:
                        if dependency == "runner-select":
                            continue
                        upstream = jobs[dependency]
                        if "if" in upstream:
                            self.assertEqual(upstream["if"], DRAFT_GUARD)
                        else:
                            self.assertEqual(upstream["needs"], "runner-select")
        for key in ("affected-shards-select", "affected-shard", "affected-shard-held", "affected-shards"):
            self.assertIn("!github.event.pull_request.draft", jobs[key]["if"])
        self.assertEqual(jobs["required"]["if"], "always()")
        self.assertIn("!github.event.pull_request.draft", jobs["runner-select"].get("if", ""))

    def test_required_aggregate_admits_drafts_and_fails_closed_for_ready_prs(self):
        jobs = workflow("pr-gate.yml")["jobs"]
        required = jobs["required"]
        # Protocol proofs and path-gated lanes run only when the diff selects them, so a skip is a pass.
        optional_proofs = {"protocol-client-tests", "serving-smoke-verdict", "postgres-compat", "aot-publish-smoke", "protocol-profiles", "js-typecheck"}
        dependencies = {"pr-gate", "fast-tests", "fast-server-tests", "format", "ci-router-validation",
                        "affected-shards", "previous-image-compatibility", *optional_proofs}
        if "server-test-producer" in jobs:
            dependencies.add("server-test-producer")
        self.assertEqual(set(required["needs"]), dependencies)
        verdict = next(step for step in required["steps"] if step.get("name") == "Require build, tests, format, CI router validation, and affected shards")

        def run_verdict(results, event_environment):
            environment = dict(os.environ, **event_environment)
            self.assertEqual(verdict["env"]["PR_IS_DRAFT"], "${{ github.event.pull_request.draft }}")
            for name, expression in verdict["env"].items():
                if name == "PR_IS_DRAFT":
                    continue
                dependency = expression.removeprefix("${{ needs.").removesuffix(".result }}")
                self.assertIn(dependency, required["needs"])
                environment[name] = results[dependency]
            return subprocess.run(
                ["bash"], input=verdict["run"], env=environment,
                text=True, capture_output=True, timeout=10,
            ).returncode

        def run_ready_verdict(results):
            return run_verdict(results, {"GITHUB_EVENT_NAME": "pull_request", "PR_IS_DRAFT": "false"})

        def run_draft_verdict(results, event="pull_request"):
            return run_verdict(results, {"GITHUB_EVENT_NAME": event, "PR_IS_DRAFT": "true"})

        ready = dict.fromkeys(required["needs"], "success")
        self.assertEqual(run_ready_verdict(ready), 0)
        draft = dict.fromkeys(required["needs"], "skipped")
        draft["format"] = "success"
        self.assertEqual(run_draft_verdict(draft), 0)
        self.assertNotEqual(run_ready_verdict(draft), 0)
        self.assertNotEqual(run_draft_verdict(draft, event="workflow_dispatch"), 0)
        for dependency in required["needs"]:
            for result in ("skipped", "failure", "cancelled", ""):
                if dependency != "format" and result == "skipped":
                    self.assertEqual(run_draft_verdict(dict(draft, **{dependency: result})), 0)
                else:
                    self.assertNotEqual(run_draft_verdict(dict(draft, **{dependency: result})), 0)
                with self.subTest(dependency=dependency, result=result):
                    if dependency in optional_proofs and result == "skipped":
                        self.assertEqual(run_ready_verdict(dict(ready, **{dependency: result})), 0)
                    else:
                        self.assertNotEqual(run_ready_verdict(dict(ready, **{dependency: result})), 0)

    def test_ready_pr_waits_for_the_previous_image_proof(self):
        jobs = workflow("pr-gate.yml")["jobs"]
        required = jobs["required"]
        self.assertIn("previous-image-compatibility", required["needs"])
        self.assertNotIn("continue-on-error", jobs["previous-image-compatibility"])
        verdict = next(step for step in required["steps"] if "PREVIOUS_IMAGE_RESULT" in step.get("env", {}))
        passing = {name: "success" for name in verdict["env"]}
        # GitHub gives an empty result for a job that `needs` does not list, and so does not wait for.
        not_awaited = ""
        for result in ("success", "failure", "cancelled", "skipped", not_awaited):
            with self.subTest(result=result):
                environment = {**os.environ, **passing, "PREVIOUS_IMAGE_RESULT": result,
                               "GITHUB_EVENT_NAME": "pull_request", "PR_IS_DRAFT": "false"}
                run = subprocess.run(["bash"], input=verdict["run"], env=environment,
                                     text=True, capture_output=True, timeout=10)
                self.assertEqual(run.returncode == 0, result == "success")
                if result != "success":
                    self.assertIn(f"previous-image-compatibility={result}", run.stdout)

    def test_workflow_lint_runs_once_before_fast_build_and_diff_skips(self):
        steps = workflow("pr-gate.yml")["jobs"]["fast-tests"]["steps"]
        lint = next(step for step in steps if step.get("name") == "Lint workflow syntax and expressions")
        self.assertEqual(lint["run"], "bash scripts/ci/validate-workflows.sh")
        self.assertNotIn("continue-on-error", lint)
        self.assertLess(steps.index(lint), next(i for i, step in enumerate(steps) if step.get("id") == "docs-only"))
        self.assertIn("matrix.test-group == 'architecture'", lint["if"])
        self.assertNotIn("docs-only", lint["if"])
        self.assertNotIn("generated-only", lint["if"])

    def test_format_runs_for_drafts_despite_skipped_runner_selection(self):
        condition = workflow("pr-gate.yml")["jobs"]["format"]["if"]
        event = {"event_name": "pull_request", "event": {"pull_request": {"draft": True}}}
        needs = {"runner-select": {"result": "skipped"}}
        self.assertTrue(evaluate(condition, event, {"needs": needs}))
        self.assertFalse(evaluate(condition, event, {"needs": needs, "cancelled": True}))
        event["event"]["pull_request"]["draft"] = False
        self.assertFalse(evaluate(condition, event, {"needs": needs}))
        needs["runner-select"]["result"] = "success"
        self.assertTrue(evaluate(condition, event, {"needs": needs}))

    def test_draft_format_matrix_excludes_analyzers(self):
        include = workflow("pr-gate.yml")["jobs"]["format"]["strategy"]["matrix"]["include"]
        for draft in (True, False):
            event = {"event_name": "pull_request", "event": {"pull_request": {"draft": draft}}}
            rows = evaluate(include, event) if isinstance(include, str) else include
            with self.subTest(draft=draft):
                if draft:
                    self.assertEqual([row["check"] for row in rows], ["Format"])
                    self.assertEqual(rows[0]["format"], "true")
                    self.assertEqual(rows[0]["analyzer-build"], "false")
                else:
                    self.assertIn("Format", [row["check"] for row in rows])
                    self.assertEqual(
                        {row["analyzer-partition"] for row in rows if row["analyzer-build"] == "true"},
                        {"source", "tests"},
                    )

    def test_draft_format_steps_run_before_review_release(self):
        format_steps = workflow("pr-gate.yml")["jobs"]["format"]["steps"]
        env = {"REVIEW_FIRST_MODE": "enforce"}
        steps = {key: {"outputs": {field: "false"}} for key, field in (
            ("docs-only", "docs_only"), ("generated-only", "generated_only"),
        )}
        event = {"event_name": "pull_request", "run_attempt": 1,
                 "event": {"pull_request": {"draft": True}}}
        for draft, attempt in ((True, 1), (False, 1), (False, 2)):
            event["event"]["pull_request"]["draft"] = draft
            event["run_attempt"] = attempt
            for step in format_steps:
                name = step.get("name", "")
                is_checkout = step.get("uses", "").startswith("actions/checkout@")
                if name not in ("Await exact-head review", "Setup .NET", "Restore", "Format Check") and not is_checkout:
                    continue
                with self.subTest(step=name or "checkout", draft=draft, attempt=attempt):
                    review_wait = not draft and attempt == 1
                    self.assertEqual(
                        evaluate(step.get("if", "true"), event, {
                            "env": env, "steps": steps, "matrix": {"format": "true"},
                        }),
                        review_wait if name == "Await exact-head review" else not review_wait,
                    )

    def test_only_formatter_restores_before_the_shared_action(self):
        job = workflow("pr-gate.yml")["jobs"]["format"]
        condition = next(step["if"] for step in job["steps"] if step.get("name") == "Restore")
        event = {"event_name": "pull_request", "run_attempt": 2,
                 "event": {"pull_request": {"draft": False}}}
        rows = evaluate(job["strategy"]["matrix"]["include"], event)
        self.assertEqual(len(rows), 4)
        for row in rows:
            for docs_only, generated_only in ((False, False), (True, False), (False, True)):
                with self.subTest(check=row["check"], docs=docs_only, generated=generated_only):
                    context = {
                        "matrix": row, "env": {"REVIEW_FIRST_MODE": "enforce"},
                        "steps": {
                            "docs-only": {"outputs": {"docs_only": str(docs_only).lower()}},
                            "generated-only": {"outputs": {"generated_only": str(generated_only).lower()}},
                        },
                    }
                    self.assertEqual(
                        evaluate(condition, event, context),
                        row["format"] == "true" and not docs_only and not generated_only,
                    )

    def test_optional_pr_jobs_refuse_drafts(self):
        for path in sorted(WORKFLOWS.glob("*.y*ml")):
            definition = workflow(path.name)
            if "pull_request" not in definition.get("on", {}):
                continue
            if path.name in ("pr-gate.yml", "clean-code.yml", "repo-hygiene.yml", "auto-merge-ready.yml"):
                continue
            with self.subTest(workflow=path.name):
                types = definition["on"]["pull_request"].get("types", [])
                self.assertIn("ready_for_review", types)
                if path.name != "normalize-derived-artifacts.yml" and definition.get("concurrency", {}).get("cancel-in-progress") != "false":
                    self.assertIn("converted_to_draft", types)
            for key, job in definition["jobs"].items():
                with self.subTest(workflow=path.name, job=key):
                    condition = job.get("if", "true")
                    if job.get("needs") and "always()" not in condition and "!cancelled()" not in condition:
                        continue
                    event = {"event_name": "pull_request", "ref": "refs/pull/1/merge", "event": {
                        "pull_request": {"draft": True}, "inputs": {},
                    }}
                    needs = {
                        dependency: {"result": "success", "outputs": {"selected": '["fixture"]'}}
                        for dependency in job.get("needs", [])
                    }
                    self.assertFalse(evaluate(condition, event, {"needs": needs}), condition)

    def test_serving_boundary_requires_successful_detection_and_ready_pr(self):
        condition = workflow("serving-image-boundary.yml")["jobs"]["build-and-verify"]["if"]
        event = {"event_name": "pull_request", "event": {"pull_request": {"draft": False}}}
        needs = {"detect": {"result": "success", "outputs": {"selected": '["fixture"]'}}}
        self.assertTrue(evaluate(condition, event, {"needs": needs}))
        event["event"]["pull_request"]["draft"] = True
        self.assertFalse(evaluate(condition, event, {"needs": needs}))
        event["event"]["pull_request"]["draft"] = False
        needs["detect"]["result"] = "failure"
        self.assertFalse(evaluate(condition, event, {"needs": needs}))
        needs["detect"]["result"] = "success"
        needs["detect"]["outputs"]["selected"] = "[]"
        self.assertFalse(evaluate(condition, event, {"needs": needs}))
        needs["detect"]["outputs"]["selected"] = '["fixture"]'
        self.assertFalse(evaluate(condition, event, {"needs": needs, "cancelled": True}))
        self.assertNotIn("matrix.", condition)

    def test_pull_request_detection_drops_lambda_after_the_policy_case(self):
        steps = workflow("serving-image-boundary.yml")["jobs"]["detect"]["steps"]
        run = next(step["run"] for step in steps if "chosen=()" in step.get("run", ""))
        start = run.index("chosen=()")
        fragment = run[start:run.index("emit", start)]
        fragment = fragment.replace("${{ github.event_name }}", "$EVENT_NAME")
        self.assertIn('docker/Dockerfile.lambda.aot', run)
        for event_name, expected in (
            ("pull_request", "generic\n"),
            ("workflow_dispatch", "generic\nlambda\n"),
            ("push", "generic\nlambda\n"),
        ):
            completed = subprocess.run(
                ["bash", "-c", "generic=true\nlambda=true\n" + fragment + "printf '%s\\n' \"${chosen[@]}\""],
                check=True, capture_output=True, text=True, env={**os.environ, "EVENT_NAME": event_name},
            )
            self.assertEqual(completed.stdout, expected, event_name)

    def test_auto_merge_control_admits_draft_cleanup_only(self):
        condition = workflow("pull-request-event-bridge.yml")["jobs"]["notify"]["if"]
        event = {"repository": "owner/repo", "event": {
            "action": "synchronize", "pull_request": {
                "draft": True, "head": {"repo": {"full_name": "owner/repo"}},
                "base": {"ref": "trunk"}, "user": {"login": "contributor"},
            },
        }}
        self.assertFalse(evaluate(condition, event))
        event["event"]["action"] = "converted_to_draft"
        self.assertTrue(evaluate(condition, event))
        trusted = workflow("auto-merge-ready.yml")["jobs"]["enable"]["if"]
        completion = {"repository": "owner/repo", "event": {"workflow_run": {
            "event": "pull_request", "conclusion": "success",
            "head_repository": {"full_name": "owner/repo"}}}}
        self.assertTrue(evaluate(trusted, completion))
        completion["event"]["workflow_run"]["head_repository"]["full_name"] = "fork/repo"
        self.assertFalse(evaluate(trusted, completion))

    def test_auto_merge_control_skips_label_and_edit_events_that_cannot_change_admission(self):
        condition = workflow("pull-request-event-bridge.yml")["jobs"]["notify"]["if"]

        def admitted(action, **fields):
            event = {"repository": "owner/repo", "event": {"action": action, **fields, "pull_request": {
                "draft": False, "head": {"repo": {"full_name": "owner/repo"}},
                "base": {"ref": "trunk"}, "user": {"login": "contributor"},
            }}}
            return evaluate(condition, event)

        for action in ("labeled", "unlabeled"):
            for name in ("hold", "train:hold", "train:escalated"):
                self.assertTrue(admitted(action, label={"name": name}), (action, name))
            self.assertFalse(admitted(action, label={"name": "bundle-exception"}), action)
        self.assertTrue(admitted("edited", changes={"base": {"ref": {"from": "other"}}}))
        self.assertFalse(admitted("edited", changes={"body": {"from": "old"}}))
        self.assertTrue(admitted("synchronize"))

    def test_review_gate_admits_draft_conversion_to_shed_it(self):
        bridge = workflow("pull-request-event-bridge.yml")["jobs"]["notify"]["if"]
        for action, draft, admitted in (("opened", True, False),
                                         ("synchronize", True, False),
                                         ("converted_to_draft", True, True),
                                         ("ready_for_review", False, True)):
            with self.subTest(action=action):
                event = {"event_name": "pull_request", "repository": "owner/repo", "event": {
                    "action": action, "pull_request": {
                        "draft": draft, "head": {"repo": {"full_name": "owner/repo"}},
                        "base": {"ref": "trunk"}, "user": {"login": "contributor"}}}}
                self.assertEqual(evaluate(bridge, event), admitted)
        gate = workflow("review-gate.yml")
        condition = gate["jobs"]["resolve"]["if"]
        for name, conclusion, admitted in (("Pull Request Event Bridge", "success", True),
                                           ("Pull Request Event Bridge", "skipped", False),
                                           ("Review Event Bridge", "skipped", False),
                                           ("PR Gate", "failure", True)):
            with self.subTest(workflow=name, conclusion=conclusion):
                event = {"event_name": "workflow_run", "event": {
                    "workflow_run": {"name": name, "conclusion": conclusion}}}
                self.assertEqual(evaluate(condition, event), admitted)
        attest = gate["jobs"]["attest"]["concurrency"]
        self.assertEqual(attest["cancel-in-progress"], "false")
        self.assertEqual(attest["queue"], "max")

    def test_new_concurrency_preserves_independent_non_pr_runs(self):
        names = ("availability-evidence-contract.yml", "capacity-evidence-contract.yml",
                 "close-external-prs.yml", "gp-customcode-runtime.yml", "gp-lifecycle-qualification.yml",
                 "gp-qualification-harness-checks.yml", "mcp-inspector-pagination.yml", "release-bundle-tooling.yml")
        for name in names:
            with self.subTest(workflow=name):
                group = workflow(name)["concurrency"]["group"]
                self.assertIn("github.event.pull_request.number || github.run_id", group)
                expression = group[group.index("${{"):]
                manual = {"run_id": 123, "event": {"pull_request": {}}}
                push = {"run_id": 124, "event": {"pull_request": {}}}
                self.assertNotEqual(evaluate(expression, manual), evaluate(expression, push))
                manual["event"]["pull_request"]["number"] = 42
                push["event"]["pull_request"]["number"] = 42
                self.assertEqual(evaluate(expression, manual), evaluate(expression, push))


if __name__ == "__main__":
    unittest.main()
