#!/usr/bin/env python3
"""Full-run light share in ci.yml: fork-guarded routing, one plan, exactly-once shards and the summary gate."""
from itertools import product
import json
import os
from pathlib import Path
import subprocess
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
LIGHT_SHARD_RUNNER = (
    "${{ vars.HONUA_LIGHT_SHARD_RUNNER"
    " && (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository)"
    " && (!github.event.workflow_run || github.event.workflow_run.head_repository.full_name == github.repository)"
    " && fromJSON(vars.HONUA_LIGHT_SHARD_RUNNER) || 'ubuntu-latest' }}"
)
FULL_RUN_WITHOUT_AFFECTED_CAP = "(github.event_name == 'schedule' || github.event_name == 'workflow_dispatch' && !inputs.selective_base)"
PLAN = "needs.shard-runner-split.outputs.plan"
LIGHT_PLANNED = PLAN + " && fromJson(" + PLAN + ").light[0]"



class FullRunLightShareTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())["jobs"]
        cls.hosted, cls.light, cls.split = (cls.jobs[name] for name in ("server-tests", "server-tests-light", "shard-runner-split"))

    def test_light_shards_run_the_hosted_shard_job_unchanged(self):
        for key in ("name", "timeout-minutes", "env", "services", "steps"):
            with self.subTest(key=key):
                self.assertEqual(self.light[key], self.hosted[key])
        self.assertFalse(self.light["strategy"]["fail-fast"])
        self.assertEqual(self.light["needs"], ["changes", "targeted-shards", "build", "shard-runner-split"])

    def test_light_shards_take_only_the_planned_share_on_the_light_pool(self):
        self.assertEqual(self.light["runs-on"], LIGHT_SHARD_RUNNER)
        self.assertEqual(self.light["if"], "${{ " + LIGHT_PLANNED + " && true || false }}")
        self.assertEqual(self.light["strategy"]["matrix"]["include"], "${{ fromJson(" + PLAN + ").light }}")
        self.assertEqual(self.light["strategy"]["max-parallel"], "${{ fromJson(" + PLAN + ").max_parallel }}")
        for pool in ("HONUA_HEAVY_RUNNER", "HONUA_PR_GATE_RUNNER", "HONUA_CI_HEAVY_RUNNER", "honua-build", "honua-heavy"):
            self.assertNotIn(pool, self.light["runs-on"])

    def test_light_runner_expression_keeps_forks_and_unset_pools_hosted(self):
        probe = """const {expression, event, fork, light} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const repository = 'owner/repo', source = fork ? 'fork/repo' : repository;
const payload = event === 'pull_request' ? {pull_request: {head: {repo: {full_name: source}}}} :
    event === 'workflow_run' ? {workflow_run: {head_repository: {full_name: source}}} : {};
const github = {repository, event_name: event, event: payload}, vars = {HONUA_LIGHT_SHARD_RUNNER: light};
process.stdout.write(JSON.stringify(new Function('github', 'vars', 'fromJSON', `return (${expression});`)(github, vars, JSON.parse)));
"""
        pool = {"group": "honua-light", "labels": ["honua-light"]}
        for event, fork, configured in product(
                ["schedule", "workflow_dispatch", "pull_request", "workflow_run"], [False, True], [False, True]):
            trusted = event not in {"pull_request", "workflow_run"} or not fork
            expected = pool if configured and trusted else "ubuntu-latest"
            context = {"expression": self.light["runs-on"][3:-2].strip(), "event": event, "fork": fork,
                       "light": json.dumps(pool) if configured else ""}
            with self.subTest(event=event, fork=fork, configured=configured):
                result = subprocess.run(["node", "-e", probe], input=json.dumps(context),
                                        text=True, capture_output=True, check=True)
                self.assertEqual(json.loads(result.stdout), expected)

    def test_hosted_shards_keep_the_whole_selection_without_a_split(self):
        self.assertEqual(self.hosted["needs"], ["changes", "targeted-shards", "build", "shard-runner-split", "producer-runner"])
        self.assertTrue(self.hosted["if"].startswith(
            "${{ !cancelled() && needs.changes.result == 'success' && needs.targeted-shards.result == 'success'"
            " && needs.build.result == 'success' && "))
        self.assertNotIn("shard-runner-split.result", self.hosted["if"])
        self.assertEqual(self.hosted["strategy"]["matrix"]["include"],
                         "${{ needs.shard-runner-split.result == 'success' && " + PLAN + " && fromJson(" + PLAN
                         + ").hosted || fromJson(needs.targeted-shards.outputs.matrix_include) }}")

    def test_every_shard_runs_exactly_once_whatever_the_split_produced(self):
        probe = """const {expressions, split, plan} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const needs = {'shard-runner-split': {result: split, outputs: {plan}},
               'targeted-shards': {outputs: {matrix_include: JSON.stringify(['a', 'b', 'c'])}}};
const evaluate = (expression) => new Function('needs', 'fromJson', `return (${expression
  .replace(/needs\\.([a-z-]+)/g, "needs['$1']")});`)(needs, JSON.parse);
const [hosted, light, lightMatrix, planned] = expressions;
// GitHub expands a job's matrix only after its condition admits it.
const runsLight = split === 'success' && Boolean(evaluate(light));
process.stdout.write(JSON.stringify([evaluate(hosted), runsLight, runsLight ? evaluate(lightMatrix) : [], evaluate(planned)]));
"""
        check = next(step for step in self.jobs["test-all"]["steps"] if step.get("name") == "Check required test job results")
        expressions = [self.hosted["strategy"]["matrix"]["include"], self.light["if"],
                       self.light["strategy"]["matrix"]["include"], check["env"]["LIGHT_PLANNED"]]
        expressions = [expression[3:-2].strip() for expression in expressions]
        split_plan = json.dumps({"hosted": ["a"], "light": ["b", "c"], "max_parallel": 2})
        hosted_only = json.dumps({"hosted": ["a", "b", "c"], "light": [], "max_parallel": 1})
        cases = [("success", split_plan, True), ("success", hosted_only, False), ("success", "", False),
                 ("failure", "", False), ("failure", split_plan, False), ("skipped", "", False)]
        for split, plan, light in cases:
            with self.subTest(split=split, plan=plan):
                result = subprocess.run(["node", "-e", probe], text=True, capture_output=True, check=True,
                                        input=json.dumps({"expressions": expressions, "split": split, "plan": plan}))
                hosted, runs_light, light_include, planned = json.loads(result.stdout)
                ran = hosted + light_include
                self.assertEqual(sorted(ran), ["a", "b", "c"])
                self.assertIs(runs_light, light)
                self.assertEqual(planned, "true" if light else "false")

    def test_split_runs_hosted_only_for_full_runs_of_the_default_branch(self):
        self.assertEqual(self.split["runs-on"], "ubuntu-latest")
        self.assertEqual(self.split["needs"], ["changes", "targeted-shards"])
        for clause in (FULL_RUN_WITHOUT_AFFECTED_CAP, "github.ref == format('refs/heads/{0}', github.event.repository.default_branch)",
                       "vars.HONUA_LIGHT_SHARD_RUNNER != ''"):
            self.assertIn(clause, self.split["if"])
        self.assertEqual(self.split["permissions"], {"contents": "read", "id-token": "write"})
        for shard_job in (self.hosted, self.light):
            self.assertNotIn("permissions", shard_job)

    def test_split_cannot_fail_and_defaults_to_no_light_share(self):
        for step in self.split["steps"]:
            with self.subTest(step=step.get("name") or step.get("uses")):
                self.assertTrue(step["continue-on-error"])
                self.assertLessEqual(step["timeout-minutes"], 2)
        self.assertLess(sum(step["timeout-minutes"] for step in self.split["steps"]), self.split["timeout-minutes"])
        # One plan holds both shares; a failed split step publishes none.
        self.assertEqual(self.split["outputs"], {"plan": "${{ steps.split.outcome == 'success' && steps.split.outputs.plan || '' }}"})
        split = next(step for step in self.split["steps"] if step.get("id") == "split")
        self.assertEqual(split["if"], "steps.checkout.outcome == 'success' && steps.matrix.outcome == 'success'")
        self.assertEqual(split["env"]["CREDENTIAL_OUTCOME"], "${{ steps.credential.outcome }}")
        self.assertIn('if [[ "${CREDENTIAL_OUTCOME}" == success ]]; then', split["run"])
        credential = next(step for step in self.split["steps"]
                          if step.get("uses", "").startswith("aws-actions/configure-aws-credentials@"))
        self.assertEqual(credential["with"]["role-to-assume"], "${{ secrets.HONUA_PR_GATE_WAKE_ROLE_ARN }}")
        self.assertNotIn("set-desired-capacity", (ROOT / "scripts/ci/select-full-run-light-runners.sh").read_text())

    def test_test_summary_gates_both_shard_jobs(self):
        self.assertIn("server-tests", self.jobs["test-all"]["needs"])
        self.assertIn("server-tests-light", self.jobs["test-all"]["needs"])
        self.assertIn("shard-runner-split", self.jobs["test-all"]["needs"])
        check = next(step for step in self.jobs["test-all"]["steps"] if step.get("name") == "Check required test job results")
        self.assertEqual(check["env"]["LIGHT_PLANNED"],
                         "${{ needs.shard-runner-split.result == 'success' && " + LIGHT_PLANNED + " && 'true' || 'false' }}")
        self.assertEqual(check["env"]["LIGHT_RESULT"], "${{ needs.server-tests-light.result }}")
        self.assertIn('if [[ "${LIGHT_PLANNED}" == true && "${LIGHT_RESULT}" != success ]]', check["run"])
        self.assertNotIn("contains(needs.*.result", check["run"])

    def test_a_failed_split_alone_never_fails_the_test_summary(self):
        check = next(step for step in self.jobs["test-all"]["steps"] if step.get("name") == "Check required test job results")
        self.assertEqual(check["env"]["NEED_RESULTS"], "${{ join(needs.*.result, ' ') }}")
        self.assertEqual(check["env"]["SPLIT_RESULT"], "${{ needs.shard-runner-split.result }}")
        gate = check["run"].split("gating=", 1)[1]
        gate = "gating=" + gate.split('echo "All test suite jobs passed."', 1)[0]
        cases = [("success success success", "success", 0), ("success failure success", "failure", 0),
                 ("failure failure success", "failure", 1), ("success cancelled", "skipped", 1),
                 ("success failure skipped", "skipped", 1), ("cancelled success", "cancelled", 0)]
        for results, split, status in cases:
            with self.subTest(results=results, split=split):
                env = {**os.environ, "NEED_RESULTS": results, "SPLIT_RESULT": split}
                result = subprocess.run(["bash", "-c", gate], env=env, capture_output=True, text=True)
                self.assertEqual(result.returncode, status, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
