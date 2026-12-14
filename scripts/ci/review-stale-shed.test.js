'use strict';

// Behavioural contract for the "Shed superseded review event" step in
// review-gate.yml and review-event-bridge.yml.
//
// The shed decides whether the trusted attestation job runs at all, so a text
// assertion is not enough: these tests lift the actual `script:` body out of
// the workflow and execute it against fake `github`/`core`/`context` objects.
// A drift in the YAML is a failing test here, not a silent behaviour change in
// production.

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const WORKFLOWS = path.join(__dirname, '..', '..', '.github', 'workflows');

// Lift the first `script: |` block that follows the named step out of the
// workflow and undo its YAML block indentation.
const extractStepScript = (workflow, stepName) => {
  const source = fs.readFileSync(path.join(WORKFLOWS, workflow), 'utf8');
  const stepAt = source.indexOf(`- name: ${stepName}`);
  assert.notEqual(stepAt, -1, `${workflow} has no step named ${stepName}`);
  const rest = source.slice(stepAt);
  const blockAt = rest.indexOf('script: |\n');
  assert.notEqual(blockAt, -1, `${stepName} in ${workflow} has no script block`);
  const lines = rest.slice(blockAt + 'script: |\n'.length).split('\n');
  const indent = /^ +/.exec(lines[0])[0].length;
  const body = [];
  for (const line of lines) {
    if (line.trim() !== '' && /^ +/.exec(line)?.[0].length < indent) break;
    body.push(line.slice(indent));
  }
  const script = body.join('\n').trimEnd();
  assert.ok(script.length > 0, `${stepName} in ${workflow} yielded an empty script`);
  return script;
};

const GATE_SHED = extractStepScript('review-gate.yml', 'Shed superseded review event');
const BRIDGE_SHED = extractStepScript('review-event-bridge.yml', 'Shed superseded review event');
const ATTEST_SHED = extractStepScript('review-gate.yml', 'Shed superseded review subject');

// Minimal stand-ins for the github-script globals the shed touches.
const runShed = async (script, { payload = {}, env = {}, pull, associated = [], statuses = [] }) => {
  const outputs = {};
  const notices = [];
  const summaryLines = [];
  const infos = [];
  let failure = null;
  const calls = { pullsGet: 0, listAssociated: 0 };

  const summary = {
    addRaw(text) { summaryLines.push(text); return summary; },
    async write() { return summary; },
  };
  const core = {
    setOutput(key, value) { outputs[key] = value; },
    notice(message) { notices.push(message); },
    info(message) { infos.push(message); },
    setFailed(message) { failure = message; },
    summary,
  };
  const github = {
    rest: {
      pulls: {
        async get() {
          calls.pullsGet += 1;
          assert.ok(pull, 'shed called pulls.get but the test provided no pull request');
          return { data: pull };
        },
      },
      repos: {
        async listPullRequestsAssociatedWithCommit() {
          calls.listAssociated += 1;
          return { data: associated };
        },
        async listCommitStatusesForRef() {
          calls.listStatuses = (calls.listStatuses || 0) + 1;
          return { data: statuses };
        },
      },
    },
  };
  const context = {
    payload,
    eventName: payload.eventName,
    repo: { owner: 'honua-io', repo: 'honua-server' },
  };

  // The attest shed runs before any checkout, so it reads its
  // subject from `env:` rather than from the webhook payload.
  const sandbox = { github, core, context, console, require, process: { env } };
  const runner = vm.runInNewContext(
    `(async () => {\n${script}\n})`, vm.createContext(sandbox), { timeout: 5000 });
  await runner();

  return {
    superseded: outputs.superseded === 'true',
    notices, summaryLines, infos, failure, calls,
  };
};

const OPEN_PR = { number: 42, state: 'open', base: { ref: 'trunk' }, head: { sha: 'a'.repeat(40) } };
const MERGED_PR = { number: 42, state: 'closed', base: { ref: 'trunk' }, head: { sha: 'a'.repeat(40) } };

test('late old-head workflow_run still reconciles the current head after cancelling its resolver', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { head_sha: 'b'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
  });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
});

test('a later PR Gate attempt does not re-attest a head whose newest status succeeded', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { name: 'PR Gate', run_attempt: 2, head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
    statuses: [{ context: 'Review Gate', state: 'success' }],
  });
  assert.equal(result.superseded, true);
  assert.equal(result.failure, null);
  assert.match(result.notices.join('\n'), /already has Review Gate success/);
});

test('PR Gate attempt 1 still attests when Review Gate already succeeded', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { name: 'PR Gate', run_attempt: 1, head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
    statuses: [{ context: 'Review Gate', state: 'success' }],
  });
  assert.equal(result.superseded, false);
  assert.equal(result.calls.listStatuses || 0, 0);
});

test('a later PR Gate attempt still attests when the newest Review Gate status failed', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { name: 'PR Gate', run_attempt: 2, head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
    statuses: [
      { context: 'Review Gate', state: 'failure' },
      { context: 'Review Gate', state: 'success' },
    ],
  });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
});

test('a later PR Gate attempt still attests when Review Gate has no status', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { name: 'PR Gate', run_attempt: 2, head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
    statuses: [],
  });
  assert.equal(result.superseded, false);
});

test('review-gate admits a workflow_run that is still the current head', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    pull: OPEN_PR,
  });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
});

test('review-gate sheds every event whose pull request is already closed', async () => {
  // The terminal stale case. Attesting a merged head spends the trusted job to
  // publish a RED `Review Gate` status on a commit no admission can consume,
  // because `pull request is not open` scores as a blocking reason.
  for (const payload of [
    { issue: { number: 42, pull_request: {} } },                          // issue_comment
    { workflow_run: { head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    { workflow_run: { name: 'Pull Request Event Bridge', head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } },
    { client_payload: { pr: 42, head_sha: 'a'.repeat(40) } },             // repository_dispatch
  ]) {
    const result = await runShed(GATE_SHED, { payload, pull: MERGED_PR });
    assert.equal(result.superseded, true, `not shed: ${JSON.stringify(payload)}`);
    assert.match(result.notices.join('\n'), /PR #42 is closed/);
  }
});

test('a pull request bridge event for a PR retargeted away from trunk is shed', async () => {
  const payload = { workflow_run: { name: 'Pull Request Event Bridge', head_sha: 'a'.repeat(40), pull_requests: [{ number: 42 }] } };
  const retargeted = await runShed(GATE_SHED, { payload, pull: { ...OPEN_PR, base: { ref: 'release/x' } } });
  assert.equal(retargeted.superseded, true);
  assert.match(retargeted.notices.join('\n'), /targets release\/x, not trunk/);
  const onTrunk = await runShed(GATE_SHED, { payload, pull: OPEN_PR });
  assert.equal(onTrunk.superseded, false);
});

test('an issue_comment carries no subject SHA but still reaches the closed check', async () => {
  // Regression guard. The shed used to return early on a missing subject SHA,
  // which exempted issue_comment -- the single highest-volume review-gate
  // trigger -- from the shed entirely.
  const shed = await runShed(GATE_SHED, {
    payload: { issue: { number: 42, pull_request: {} } },
    pull: MERGED_PR,
  });
  assert.equal(shed.calls.pullsGet, 1, 'issue_comment must resolve its pull request');
  assert.equal(shed.superseded, true);

  const admitted = await runShed(GATE_SHED, {
    payload: { issue: { number: 42, pull_request: {} } },
    pull: OPEN_PR,
  });
  assert.equal(admitted.superseded, false, 'an open PR comment must still be attested');
});

test('review-gate never shells out to the association API without a subject SHA', async () => {
  const result = await runShed(GATE_SHED, {
    payload: { workflow_run: { head_sha: undefined, pull_requests: [] } },
  });
  assert.equal(result.calls.listAssociated, 0);
  assert.equal(result.calls.pullsGet, 0);
  assert.equal(result.superseded, false, 'an unidentifiable event must fall through, not shed');
});

test('review-gate sheds neutrally: a job summary line and no failure', async () => {
  // The packet contract. `attest` is gated on an empty `pr` output, so the shed
  // must never turn a superseded event into a red run.
  const result = await runShed(GATE_SHED, {
    payload: { issue: { number: 42, pull_request: {} } },
    pull: MERGED_PR,
  });
  assert.equal(result.failure, null, 'the review-gate shed must not fail the run');
  assert.equal(result.summaryLines.length, 1);
  assert.match(result.summaryLines[0], /^Shed superseded review event: /);
});

test('the bridge sheds a moved head and a closed pull request', async () => {
  const moved = await runShed(BRIDGE_SHED, {
    payload: { pull_request: { number: 42 }, review: { commit_id: 'b'.repeat(40) } },
    pull: OPEN_PR,
  });
  assert.equal(moved.superseded, true);

  const closed = await runShed(BRIDGE_SHED, {
    payload: { pull_request: { number: 42 }, comment: { commit_id: 'a'.repeat(40) } },
    pull: MERGED_PR,
  });
  assert.equal(closed.superseded, true);
  assert.match(closed.notices.join('\n'), /PR #42 is closed/);
});

test('the bridge completes neutrally when superseded', async () => {
  for (const pull of [OPEN_PR, MERGED_PR]) {
    const result = await runShed(BRIDGE_SHED, {
      payload: { pull_request: { number: 42 }, review: { commit_id: 'b'.repeat(40) } },
      pull,
    });
    assert.equal(result.superseded, true);
    assert.equal(result.failure, null);
    assert.match(result.summaryLines.join('\n'), /Shed superseded review event/);
  }
});

test('the bridge admits a live review on the current head', async () => {
  const result = await runShed(BRIDGE_SHED, {
    payload: { pull_request: { number: 42 }, review: { commit_id: 'a'.repeat(40) } },
    pull: OPEN_PR,
  });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
});

test('review helpers queue superseded events per PR and skip draft payloads', () => {
  const gate = fs.readFileSync(path.join(WORKFLOWS, 'review-gate.yml'), 'utf8');
  const bridge = fs.readFileSync(path.join(WORKFLOWS, 'review-event-bridge.yml'), 'utf8');
  // A cancelled helper run is a red mark on the PR page; queued runs shed or
  // reconcile to the live head.
  assert.match(gate, /group: review-resolve-pr-\$\{\{[^\n]*\n\s*cancel-in-progress: false\n\s*queue: max/);
  assert.match(bridge, /group: review-event-bridge-pr-\$\{\{[^\n]*\n(\s*#[^\n]*\n)*\s*cancel-in-progress: false\n\s*queue: max/);
  assert.match(gate, /group: review-gate-\$\{\{ needs\.resolve\.outputs\.pr \}\}\n(\s*#[^\n]*\n)*\s*cancel-in-progress: false\n\s*queue: max/);
  const cancellation = [...(gate + bridge).matchAll(/^\s*cancel-in-progress:\s*(.*?)\s*$/gm)];
  assert.deepEqual(cancellation.map(match => match[1]), ['false', 'false', 'false']);
  assert.match(bridge, /if: .*&& !github\.event\.pull_request\.draft/);
  const pullRequestBridge = fs.readFileSync(path.join(WORKFLOWS, 'pull-request-event-bridge.yml'), 'utf8');
  assert.match(pullRequestBridge, /!github\.event\.pull_request\.draft \|\| github\.event\.action == 'converted_to_draft'/);
  // CodeQL already implements the same admission policy, including ready events.
  const codeql = fs.readFileSync(path.join(WORKFLOWS, 'codeql.yml'), 'utf8');
  assert.match(codeql, /types: \[.*ready_for_review.*\]/);
  assert.match(codeql, /group: codeql-\$\{\{ github\.event\.pull_request\.number \|\| github\.ref \}\}\n\s*cancel-in-progress: true/);
  assert.match(codeql, /github\.event_name != 'pull_request' \|\| !github\.event\.pull_request\.draft/);
});

test('review helpers shed live drafts even for payloads without a draft flag', async () => {
  for (const [script, payload, env] of [
    [BRIDGE_SHED, { pull_request: { number: 42 }, review: { commit_id: 'a'.repeat(40) } }, {}],
    [ATTEST_SHED, {}, { PR: '42' }],
  ]) {
    const result = await runShed(script, {
      payload, env, pull: { ...OPEN_PR, draft: true }, associated: [OPEN_PR],
    });
    assert.equal(result.superseded, true);
    assert.equal(result.failure, null);
    assert.match(result.notices.join('\n'), /PR #42 is a draft/);
  }
});

// -- The second staleness window: `attest` queues, and the subject moves. ----
//
// `resolve` decides staleness when the event ARRIVES; `attest` then serializes
// behind every other event for the same pull request. These tests cover the gap
// between those two moments, which is where the measured waste lives: 27 of 63
// sampled `attest` failures on trunk were `pull request is not open`.

test('attest sheds a pull request that merged while the attestation queued', async () => {
  const result = await runShed(ATTEST_SHED, {
    env: { PR: '42', SUBJECT_HEAD: 'a'.repeat(40) },
    pull: MERGED_PR,
  });
  assert.equal(result.superseded, true);
  assert.match(result.notices.join('\n'), /PR #42 became closed while this attestation queued/);
});

test('attest NEVER sheds a moved head: it is the live-head fallback', async () => {
  // The trusted attestation re-reads the live head so queued events cannot
  // leave the current commit without its required Review Gate status.
  const result = await runShed(ATTEST_SHED, { env: { PR: '42' }, pull: OPEN_PR });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
  // The shed may not grow a head comparison, and the job must not be handed a
  // bound subject to compare against.
  assert.doesNotMatch(ATTEST_SHED, /head\.sha|SUBJECT_HEAD|headRefOid/);
  const gate = fs.readFileSync(path.join(WORKFLOWS, 'review-gate.yml'), 'utf8');
  const attestJob = gate.slice(gate.indexOf('\n  attest:'));
  assert.doesNotMatch(attestJob, /needs\.resolve\.outputs\.head/);
});

test('attest admits an open pull request', async () => {
  const result = await runShed(ATTEST_SHED, { env: { PR: '42' }, pull: OPEN_PR });
  assert.equal(result.superseded, false);
  assert.equal(result.failure, null);
  assert.equal(result.calls.pullsGet, 1);
});

test('the attest shed is neutral: no failure, no commit status, one summary line', async () => {
  // The whole safety argument. This shed only ever WITHHOLDS an attestation, so
  // it cannot admit a pull request that would otherwise have been blocked. A
  // `createCommitStatus` here would break that, and a `setFailed` would turn a
  // merged pull request into a red run instead of a quiet one.
  const result = await runShed(ATTEST_SHED, {
    env: { PR: '42', SUBJECT_HEAD: 'a'.repeat(40) },
    pull: MERGED_PR,
  });
  assert.equal(result.failure, null);
  assert.equal(result.summaryLines.length, 1);
  assert.match(result.summaryLines[0], /^Shed superseded review subject: /);
  assert.doesNotMatch(ATTEST_SHED, /createCommitStatus/);
  assert.doesNotMatch(ATTEST_SHED, /setFailed/);
});

test('every paid step of the trusted attestation is behind the shed', () => {
  // A new step added above or beside the guard would silently reopen the window.
  const gate = fs.readFileSync(path.join(WORKFLOWS, 'review-gate.yml'), 'utf8');
  const attestJob = gate.slice(gate.indexOf('\n  attest:'));
  const shedAt = attestJob.indexOf('- name: Shed superseded review subject');
  assert.notEqual(shedAt, -1, 'attest must shed before it works');
  const steps = attestJob.split('\n      - ').slice(1);
  for (const marker of [
    'uses: actions/checkout@',
    'name: Attest current PR head',
  ]) {
    const step = steps.find(candidate => candidate.includes(marker));
    assert.ok(step, `attest lost its "${marker}" step`);
    assert.match(
      step,
      /if: steps\.subject\.outputs\.superseded != 'true'/,
      `"${marker}" runs before the shed decides`,
    );
  }
});

// Exercise status publication separately from the paid admission API queries.
const runReviewStatus = async (review, statusError) => {
  const script = extractStepScript('review-gate.yml', 'Attest current PR head');
  const start = script.indexOf('const initialReview = await evaluateCurrentReview();');
  const end = script.indexOf('// The trusted default-branch workflow', start);
  assert.ok(start >= 0 && end > start);
  const result = { statuses: [], summaries: [], failure: null };
  const summary = {
    addHeading() { return summary; },
    addRaw(message) { result.summaries.push(message); return summary; },
    async write() {},
  };
  const sandbox = {
    evaluateCurrentReview: async () => review,
    prNumber: 42,
    // These cases model an open pull request; closed ones are covered separately.
    shedIfClosed: async () => false,
    context: { repo: { owner: 'honua-io', repo: 'honua-server' }, serverUrl: 'https://github.com' },
    core: { notice() {}, summary, setFailed(message) { result.failure = message; } },
    github: { rest: { repos: { async createCommitStatus(status) {
      if (statusError) throw statusError;
      result.statuses.push(status);
    } } } },
  };
  await vm.runInNewContext(`(async () => {${script.slice(start, end)}})()`, sandbox);
  return result;
};

for (const [name, isDraft, reasons, expected] of [
  ['draft', true, ['pull request is a draft'], 'pending'],
  ['blocking review', false, ['unresolved review threads'], 'failure'],
  ['ready exact-head review', false, [], 'success'],
]) {
  test(`review helper completes neutrally for ${name} while preserving required status`, async () => {
    const result = await runReviewStatus({
      head: 'a'.repeat(40), isDraft, reasons, reviewDescription: 'Exact-head review accepted',
    });
    assert.equal(result.failure, null);
    assert.equal(result.statuses.length, 1);
    assert.equal(result.statuses[0].context, 'Review Gate');
    assert.equal(result.statuses[0].sha, 'a'.repeat(40));
    assert.equal(result.statuses[0].state, expected);
    assert.equal(result.summaries.length, expected === 'success' ? 0 : 1);
  });
}

test('review helper fails on a missing snapshot or a real status publication error', async () => {
  assert.match((await runReviewStatus(null)).failure, /not found/);
  await assert.rejects(runReviewStatus({
    head: 'a'.repeat(40), isDraft: true, reasons: ['pull request is a draft'],
  }, new Error('status publication failed')), /status publication failed/);
});

const NORMALIZATION_SHED = extractStepScript('normalize-derived-artifacts.yml', 'Shed superseded normalization subject');
const NORMALIZATION_CONSUMER = extractStepScript('normalize-derived-artifacts-consumer.yml', 'Resolve exact PR and download artifact as bytes');
test('normalization producer sheds moved, draft, or closed subjects without data', async () => {
  for (const pull of [
    { state: 'closed', draft: false, head: { sha: 'old' } },
    { state: 'open', draft: true, head: { sha: 'old' } },
    { state: 'open', draft: false, head: { sha: 'new' } },
  ]) {
    const result = await runShed(NORMALIZATION_SHED, {
      payload: { pull_request: { number: 7, head: { sha: 'old' } } }, pull,
    });
    assert.equal(result.superseded, true);
    assert.equal(result.failure, null);
  }
});
test('normalization consumer sheds moved, draft, or closed subjects before artifact access', async () => {
  for (const pr of [
    { state: 'closed', draft: false, head: { sha: 'old' } },
    { state: 'open', draft: true, head: { sha: 'old' } },
    { state: 'open', draft: false, head: { sha: 'new' } },
  ]) {
    const outputs = {};
    const summary = { addRaw() { return this; }, async write() {} };
    await vm.runInNewContext(`(async () => {${NORMALIZATION_CONSUMER}})()`, {
      require,
      context: { repo: { owner: 'honua-io', repo: 'honua-server' }, payload: { workflow_run: {
        name: 'Derived Artifact Normalization', path: '.github/workflows/normalize-derived-artifacts.yml',
        event: 'pull_request', conclusion: 'success', repository: { full_name: 'honua-io/honua-server' },
        head_sha: 'old', pull_requests: [{ number: 7 }],
      } } },
      github: { rest: { pulls: { async get() { return { data: pr }; } } } },
      core: { notice() {}, summary, setOutput(key, value) { outputs[key] = value; } },
    });
    assert.equal(outputs.superseded, 'true');
  }
});

// A ready transition can race the successful producer's workflow_run event at
// the same SHA. Historical admission, rather than the current draft flag,
// determines whether an envelope could have been produced.
const runNormalizationHandoff = async ({
  skipped = true, total = 2, attempt = 1, generatorConclusion = 'success',
  packagerConclusion = 'skipped',
} = {}) => {
  const outputs = {};
  const calls = [];
  const summary = { addRaw() { return this; }, async write() {} };
  const jobs = [
    { name: 'Generate bounded normalization projections', conclusion: generatorConclusion, steps: [
      { name: 'Record superseded normalization admission', conclusion: skipped ? 'success' : 'skipped' },
    ] },
    { name: 'Produce data-only normalization envelope', conclusion: packagerConclusion },
  ];
  const repository = { full_name: 'honua-io/honua-server' };
  await vm.runInNewContext(`(async () => {${NORMALIZATION_CONSUMER}})()`, {
    require: name => name === './scripts/ci/normalization-mutation'
      ? { inspectNormalizationTarget: async () => ({ writable: true }) } : require(name),
    context: { repo: { owner: 'honua-io', repo: 'honua-server' }, payload: { workflow_run: {
      id: 9, run_attempt: attempt, name: 'Derived Artifact Normalization',
      path: '.github/workflows/normalize-derived-artifacts.yml', event: 'pull_request',
      conclusion: 'success', repository, head_sha: 'old',
      pull_requests: [{ number: 7, base: { sha: 'base' } }],
    } } },
    github: { rest: {
      pulls: { async get() { return { data: {
        state: 'open', draft: false, head: { sha: 'old', repo: repository },
        base: { sha: 'base', ref: 'trunk', repo: repository },
      } }; } },
      actions: {
        async listJobsForWorkflowRunAttempt(args) {
          assert.equal(args.run_id, 9);
          assert.equal(args.attempt_number, attempt);
          calls.push('jobs');
          return { data: { total_count: total, jobs } };
        },
        async listWorkflowRunArtifacts() {
          calls.push('artifacts');
          return { data: { total_count: 0, artifacts: [] } };
        },
      },
    } },
    core: { notice() {}, summary, setOutput(key, value) { outputs[key] = value; } },
  });
  return { outputs, calls };
};

test('normalization consumer preserves skipped draft admission after same-SHA ready transition', async () => {
  const result = await runNormalizationHandoff({ attempt: 2 });
  assert.equal(result.outputs.superseded, 'true');
  assert.deepEqual(result.calls, ['jobs']);
});

test('normalization consumer still rejects missing artifacts without historical skip proof', async () => {
  await assert.rejects(runNormalizationHandoff({ skipped: false }), /Expected one non-expired/);
  await assert.rejects(runNormalizationHandoff({ total: 101 }), /bounded page/);
});


test('normalization consumer sheds job-level draft skips after same-SHA ready transition', async () => {
  const result = await runNormalizationHandoff({ generatorConclusion: 'skipped', skipped: false, attempt: 2 });
  assert.equal(result.outputs.superseded, 'true');
  assert.deepEqual(result.calls, ['jobs']);
});

test('normalization consumer requires both jobs skipped for job-level draft admission', async () => {
  await assert.rejects(runNormalizationHandoff({
    generatorConclusion: 'skipped', packagerConclusion: 'success', skipped: false,
  }), /Expected one non-expired/);
  await assert.rejects(runNormalizationHandoff({
    generatorConclusion: 'failure', skipped: false,
  }), /Expected one non-expired/);
});

// A draft transition must enter the same publication concurrency group as the
// running attestation before it can return without publishing a status.
test('draft conversion and later comments cancel active attestation before shedding the live draft', async () => {
  const pullRequestBridge = fs.readFileSync(path.join(WORKFLOWS, 'pull-request-event-bridge.yml'), 'utf8');
  assert.match(pullRequestBridge, /!github\.event\.pull_request\.draft \|\| github\.event\.action == 'converted_to_draft'/);
  for (const payload of [
    { workflow_run: { name: 'Pull Request Event Bridge', head_sha: 'b'.repeat(40), pull_requests: [{ number: 42 }] } },
    { issue: { number: 42 } },
    { workflow_run: { head_sha: 'b'.repeat(40), pull_requests: [{ number: 42 }] } },
  ]) {
    const pull = { ...OPEN_PR, draft: true };
    const resolved = await runShed(GATE_SHED, { payload, pull });
    assert.equal(resolved.superseded, false, 'must reach the shared attest cancellation group');
    const attested = await runShed(ATTEST_SHED, { payload, pull, env: { PR: '42' } });
    assert.equal(attested.superseded, true, 'must stop before checkout or publication');
    assert.equal(attested.failure, null);
  }
});


test('unresolved fork completions cannot cancel a resolver for another run', async () => {
  const gate = fs.readFileSync(path.join(WORKFLOWS, 'review-gate.yml'), 'utf8');
  const expression = /group: review-resolve-pr-\$\{\{ (.*?) \}\}/.exec(gate)[1];
  const payload = {
    workflow_run: {
      head_sha: 'b'.repeat(40), pull_requests: [],
      head_repository: { full_name: 'contributor/fork' }, head_branch: 'feature',
    },
  };
  // GitHub expressions treat missing properties as empty, falsy values.
  const optionalExpression = expression.replaceAll('.', '?.').replaceAll('[0]', '?.[0]');
  const group = (event, run) => vm.runInNewContext(optionalExpression, {
    github: { event, event_name: 'workflow_run', run_id: run },
  });
  const current = {
    workflow_run: { ...payload.workflow_run, head_sha: OPEN_PR.head.sha },
  };
  assert.notEqual(group(payload, 101), group(current, 100));
  // Even the same commit can have a missing/ambiguous association on a later event.
  assert.notEqual(group(current, 102), group(current, 100));
  assert.notEqual(group(payload, 101), group({
    workflow_run: { ...current.workflow_run, pull_requests: [{ number: 42 }] },
  }, 100));
  assert.equal(group({ issue: { number: 42 } }, 100),
    group({ workflow_run: { ...current.workflow_run, pull_requests: [{ number: 42 }] } }, 101));
  for (const associated of [[], [OPEN_PR, { ...OPEN_PR, number: 43 }]]) {
    const shed = await runShed(GATE_SHED, { payload, associated });
    assert.equal(shed.superseded, false);
    const target = extractStepScript('review-gate.yml', 'Resolve every event to one pull request');
    const result = await vm.runInNewContext(`(async () => {${target}})()`, {
      context: { payload, repo: { owner: 'honua-io', repo: 'honua-server' } },
      github: { rest: { repos: {
        listPullRequestsAssociatedWithCommit: async () => ({ data: associated }),
      } } },
      core: { notice() {} },
    });
    assert.equal(result, '');
  }
});
