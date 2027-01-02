const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const workflow = fs.readFileSync('.github/workflows/auto-merge-ready.yml', 'utf8');
const stepScript = name => workflow.split(`- name: ${name}\n`)[1].split('          script: |\n')[1]
  .split('\n      - name:')[0].replace(/^            /gm, '');
const bridge = fs.readFileSync('.github/workflows/pull-request-event-bridge.yml', 'utf8');
const script = stepScript('Enable auto-merge for the live pull request');
const subjectScript = stepScript('Resolve the pull request behind the bridge event');
const trunkScript = stepScript('Read the newest full CI verdict on trunk');
const ready = () => ({
  id: 'PR_1', state: 'OPEN', isDraft: false, baseRefName: 'trunk', mergeStateStatus: 'BLOCKED',
  headRepository: { nameWithOwner: 'honua-io/honua-server' },
  labels: { nodes: [], pageInfo: { hasNextPage: false } },
  commits: { totalCount: 1 }, autoMergeRequest: null,
});
function apiError(failure) {
  if (failure instanceof Error) return failure;
  const messages = Array.isArray(failure) ? failure : [failure];
  return Object.assign(new Error(`Request failed: ${messages.join('; ')}`), {
    errors: messages.map(message => ({ type: 'UNPROCESSABLE', message })),
  });
}
let trunkConclusion = 'success';
async function runWhileTrunkIs(conclusion, pr) {
  trunkConclusion = conclusion;
  try { return await run(pr); } finally { trunkConclusion = 'success'; }
}
async function run(pr, mutationError = null) {
  const mutations = [];
  const summary = { addHeading() { return this; }, addRaw() { return this; }, async write() {} };
  await vm.runInNewContext(`(async () => {${script}})()`, {
    context: { repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { notice() {}, summary },
    process: { env: { PR_NUMBER: '42', BOT_APP_SLUG: 'honua-io-bot', TRUNK_FULL_RUN_CONCLUSION: trunkConclusion, TRUNK_FULL_RUN_URL: 'https://runs/1' } },
    github: { rest: { issues: { async addLabels({ issue_number, labels }) {
      mutations.push({ action: 'label', issue_number, labels: [...labels] });
    } } }, async graphql(query, variables) {
      if (query.includes('query(')) return { repository: { pullRequest: pr } };
      const action = query.includes('disablePullRequestAutoMerge') ? 'disable' : 'enable';
      // { onEnable } lets the disable succeed and fails only the re-arm.
      const failure = mutationError?.onEnable ? action === 'enable' && mutationError.onEnable : mutationError;
      if (failure) throw apiError(failure);
      assert.match(query, /mutation\([^)]*\)\s*\{\s*(enable|disable)PullRequestAutoMerge\(/);
      mutations.push({ ...variables, action });
      return {};
    } },
  });
  return mutations;
}
test('single-commit PR enables squash; bundle enables merge', async () => {
  assert.equal((await run(ready()))[0].mergeMethod, 'SQUASH');
  const bundle = ready(); bundle.commits.totalCount = 3;
  assert.equal((await run(bundle))[0].mergeMethod, 'MERGE');
});
test('live draft, hold, fork, closed, deleted, or existing admission is untouched', async () => {
  for (const changes of [
    { baseRefName: 'feature' }, { isDraft: true }, { state: 'CLOSED' }, { headRepository: null },
    { headRepository: { nameWithOwner: 'fork/repo' } },
    { labels: { nodes: [{ name: 'hold' }], pageInfo: { hasNextPage: false } } },
    { labels: { nodes: [], pageInfo: { hasNextPage: true } } },
    { labels: { nodes: [{ name: 'train:hold' }], pageInfo: { hasNextPage: false } } },
    { labels: { nodes: [{ name: 'train:escalated' }], pageInfo: { hasNextPage: false } } },
    { autoMergeRequest: { mergeMethod: 'SQUASH' } },
  ]) assert.equal((await run({ ...ready(), ...changes })).length, 0);
  assert.equal((await run(null)).length, 0);
});
test('real API errors remain failures', async () => {
  await assert.rejects(run(ready(), 'publication rejected'), /publication rejected/);
});
test('bot credentials are scoped and contributor code is never executed', () => {
  assert.match(workflow, /secrets.BOT_APP_ID/);
  assert.match(workflow, /secrets.BOT_APP_PRIVATE_KEY/);
  assert.match(bridge, /types: \[opened, synchronize, reopened, ready_for_review, converted_to_draft, labeled, unlabeled, edited\]/);
  assert.doesNotMatch(bridge, /branches:/);
  assert.match(bridge, /^permissions: \{\}$/m);
  assert.doesNotMatch(bridge, /secrets\.|actions\/checkout/);
  // A ' #' inside a plain YAML scalar starts a comment and truncates the shell line.
  assert.doesNotMatch(bridge, /run: [^|\n]* #/);
  assert.match(workflow, /github.event.workflow_run.head_repository.full_name == github.repository/);
  assert.match(workflow, /github.event.workflow_run.conclusion == 'success'/);
  assert.match(workflow, /repositories: \$\{\{ github.event.repository.name \}\}/);
  assert.match(workflow, /permission-contents: write/);
  assert.match(workflow, /permission-pull-requests: write/);
  assert.match(workflow, /permission-workflows: write/);
  assert.match(workflow, /permissions: \{\}/);
  // workflow_run runs the trunk copy with a trunk ref, which the bot-app environment's
  // trunk-only rule admits; with no checkout, contributor code still never runs.
  assert.match(workflow, /^on:\n  workflow_run:\n    workflows: \["Pull Request Event Bridge"\]\n    types: \[completed\]\n/m);
  assert.match(bridge, /^name: Pull Request Event Bridge$/m);
  assert.doesNotMatch(workflow, /^  pull_request(_target)?:/m);
  assert.doesNotMatch(workflow, /actions\/checkout/);
  assert.match(workflow, /cancel-in-progress: false\n  queue: max/);
});

test('live ineligibility disables existing auto-merge', async () => {
  for (const changes of [
    { baseRefName: 'feature' },
    { headRepository: { nameWithOwner: 'fork/repo' } },
    { isDraft: true },
    { labels: { nodes: [{ name: 'hold' }], pageInfo: { hasNextPage: false } } },
    { labels: { nodes: [{ name: 'train:hold' }], pageInfo: { hasNextPage: false } } },
    { labels: { nodes: [{ name: 'train:escalated' }], pageInfo: { hasNextPage: false } } },
  ]) {
    const actions = await run({ ...ready(), autoMergeRequest: { mergeMethod: 'SQUASH' }, ...changes });
    assert.equal(actions.length, 1);
    assert.equal(actions[0].action, 'disable');
  }
});
test('existing merge methods survive commit-count changes', async () => {
  for (const mergeMethod of ['SQUASH', 'MERGE', 'REBASE']) {
    for (const totalCount of [1, 2, 3]) {
      assert.deepEqual(await run({ ...ready(), commits: { totalCount },
        autoMergeRequest: { mergeMethod } }), []);
    }
  }
});

test('already mergeable pull requests stay neutral without direct merging', async () => {
  for (const mergeStateStatus of ['CLEAN', 'UNSTABLE', 'HAS_HOOKS']) {
    assert.equal((await run({ ...ready(), mergeStateStatus })).length, 0);
  }
});
test('conflicted pull requests are not armed, but stale admission is still revoked', async () => {
  // A conflicted PR still reaches this job from a label event raised before the conflict.
  const dirty = ready(); dirty.mergeStateStatus = 'DIRTY';
  assert.deepEqual(await run(dirty), []);
  const held = ready(); held.mergeStateStatus = 'DIRTY'; held.autoMergeRequest = { mergeMethod: 'SQUASH' };
  held.labels.nodes = [{ name: 'hold' }];
  assert.deepEqual((await run(held)).map(mutation => mutation.action), ['disable']);
});
test('the bot key is requested only inside the trunk-only bot-app environment', () => {
  assert.match(workflow, /\n    environment: bot-app\n/);
});
test('Dependabot PRs are never armed or revoked', async () => {
  assert.deepEqual(await run({ ...ready(), author: { login: 'dependabot' } }), []);
  assert.deepEqual(await run({ ...ready(), author: { login: 'dependabot' }, isDraft: true,
    autoMergeRequest: { mergeMethod: 'SQUASH' } }), []);
});

test('retargeting away from trunk still revokes admission', () => {
  assert.match(bridge, /\(github\.event\.pull_request\.base\.ref == 'trunk' \|\| github\.event\.action == 'edited'\)/);
});

test('the bridge event resolves to its linked pull request, else the one open PR on its branch', async () => {
  const resolve = async (workflowRun, open) => vm.runInNewContext(`(async () => {${subjectScript}})()`, {
    context: { payload: { workflow_run: workflowRun }, repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { notice() {} },
    github: { rest: { pulls: { async list({ head }) {
      assert.equal(head, 'honua-io:fix/branch');
      return { data: open };
    } } } },
  });
  const linked = (number, base = 'trunk') => ({ number, base: { ref: base } });
  const open = (number, sha, base = 'trunk') => ({ ...linked(number, base), head: { sha } });
  const run = pullRequests => ({ head_branch: 'fix/branch', head_sha: 'new', pull_requests: pullRequests });
  assert.equal(await resolve(run([linked(7, 'release/x')]), []), '7');
  assert.equal(await resolve(run([linked(7, 'release/x'), linked(8)]), []), '8');
  assert.equal(await resolve(run([linked(7), linked(8)]), []), '');
  assert.equal(await resolve(run([]), [open(8, 'new')]), '8');
  assert.equal(await resolve(run([]), [open(8, 'old')]), '');
  assert.equal(await resolve(run([]), []), '');
  assert.equal(await resolve(run([]), [open(8, 'new'), open(9, 'new')]), '');
});
test('existing merge method survives becoming mergeable or conflicted', async () => {
  for (const mergeStateStatus of ['CLEAN', 'UNSTABLE', 'HAS_HOOKS', 'DIRTY']) {
    assert.deepEqual(await run({ ...ready(), mergeStateStatus, commits: { totalCount: 3 },
      autoMergeRequest: { mergeMethod: 'SQUASH' } }), []);
  }
});

test('mergeability computation race stays neutral only for the clean-status API error', async () => {
  const pr = { ...ready(), mergeStateStatus: 'UNKNOWN' };
  await run(pr, 'Pull request is in clean status');
  await assert.rejects(run(pr, 'publication rejected'), /publication rejected/);
  await assert.rejects(run(pr, ['Pull request is in clean status', 'publication rejected']), /publication rejected/);
  await assert.rejects(run(pr, new Error('network failure')), /network failure/);
  await assert.rejects(run(pr, new Error('Pull request is in clean status')), /clean status/);
  const emptyErrors = new Error('Pull request is in clean status');
  emptyErrors.errors = [];
  await assert.rejects(run(pr, emptyErrors), /clean status/);
});

test('merged or closed pull request with stale admission is left alone', async () => {
  // Queued runs can start after the merge; disabling then fails with "Can't disable auto-merge".
  for (const state of ['MERGED', 'CLOSED']) {
    assert.deepEqual(await run({ ...ready(), state, autoMergeRequest: { mergeMethod: 'SQUASH' } }), []);
    assert.deepEqual(await run({ ...ready(), state, autoMergeRequest: { mergeMethod: 'SQUASH' },
      labels: { nodes: [{ name: 'hold' }], pageInfo: { hasNextPage: false } } }), []);
  }
});

test('a bundle that grew after the bot armed squash switches to merge', async () => {
  for (const login of ['honua-io-bot', 'honua-io-bot[bot]']) {
    const grown = { ...ready(), commits: { totalCount: 3 },
      autoMergeRequest: { mergeMethod: 'SQUASH', enabledBy: { login } } };
    assert.deepEqual((await run(grown)).map(m => [m.action, m.mergeMethod]),
      [['disable', undefined], ['enable', 'MERGE']]);
  }
});
test('a lane-chosen method, a single commit, or a settled PR keeps the bot method', async () => {
  const armed = ({ mergeMethod = 'SQUASH', login = 'honua-io-bot', totalCount = 3, mergeStateStatus = 'BLOCKED' }) => ({
    ...ready(), commits: { totalCount }, mergeStateStatus, autoMergeRequest: { mergeMethod, enabledBy: { login } } });
  for (const pr of [
    armed({ login: 'lane-user' }), armed({ totalCount: 1 }), armed({ mergeMethod: 'MERGE', totalCount: 1 }),
    ...['CLEAN', 'UNSTABLE', 'HAS_HOOKS', 'DIRTY'].map(mergeStateStatus => armed({ mergeStateStatus })),
  ]) assert.deepEqual(await run(pr), []);
});
test('a failed re-arm after switching methods fails the run', async () => {
  const grown = { ...ready(), commits: { totalCount: 2 }, mergeStateStatus: 'UNKNOWN',
    autoMergeRequest: { mergeMethod: 'SQUASH', enabledBy: { login: 'honua-io-bot' } } };
  await assert.rejects(run(grown, 'Pull request is in clean status'), /clean status/);
  await assert.rejects(run(grown, { onEnable: 'Pull request is in clean status' }), /clean status/);
  const fresh = { ...ready(), mergeStateStatus: 'UNKNOWN' };
  await run(fresh, { onEnable: 'Pull request is in clean status' });
});
test('label and edit events start a job only when they can change admission', () => {
  assert.match(bridge, /&& \(github\.event\.action != 'edited' \|\| github\.event\.changes\.base != null\)\n/);
  assert.match(bridge, /\(\(github\.event\.action != 'labeled' && github\.event\.action != 'unlabeled'\)\n/);
  for (const name of ['hold', 'train:hold', 'train:escalated']) {
    assert.match(bridge, new RegExp(`github\\.event\\.label\\.name == '${name}'`));
  }
  assert.match(workflow, /BOT_APP_SLUG: \$\{\{ steps\.bot\.outputs\.app-slug \}\}/);
});

test('a red newest trunk full run holds a PR and labels it; trunk-fix is armed', async () => {
  for (const trunk of ['failure', 'timed_out', 'startup_failure']) {
    assert.deepEqual(await runWhileTrunkIs(trunk, ready()),
      [{ action: 'label', issue_number: 42, labels: ['trunk-red-hold'] }]);
    const held = ready(); held.labels.nodes = [{ name: 'trunk-red-hold' }];
    assert.deepEqual(await runWhileTrunkIs(trunk, held), []);
    const fix = ready(); fix.labels.nodes = [{ name: 'trunk-fix' }];
    assert.equal((await runWhileTrunkIs(trunk, fix))[0].mergeMethod, 'SQUASH');
  }
});
test('a green or unknown trunk arms a PR, even one still carrying the hold label', async () => {
  for (const trunk of ['success', 'unknown', '']) {
    const held = ready(); held.labels.nodes = [{ name: 'trunk-red-hold' }];
    assert.deepEqual((await runWhileTrunkIs(trunk, held)).map(m => m.action), ['enable']);
  }
});
test('a red trunk keeps an armed PR armed and still switches a grown bundle to merge', async () => {
  assert.deepEqual(await runWhileTrunkIs('failure', { ...ready(), autoMergeRequest: { mergeMethod: 'SQUASH' } }), []);
  const grown = { ...ready(), commits: { totalCount: 3 },
    autoMergeRequest: { mergeMethod: 'SQUASH', enabledBy: { login: 'honua-io-bot' } } };
  assert.deepEqual((await runWhileTrunkIs('failure', grown)).map(m => m.action), ['disable', 'enable']);
});
function pageOfRuns(runs, { page = 1, per_page: size }) {
  return {
    data: { workflow_runs: runs.slice((page - 1) * size, page * size) },
    headers: page * size < runs.length ? { link: `<https://api/runs?page=${page + 1}>; rel="next"` } : {},
  };
}
const trunkRun = (id, title, conclusion) => ({
  id, run_attempt: 1, status: conclusion ? 'completed' : 'in_progress', conclusion, display_title: title,
  head_branch: 'trunk', event: 'workflow_dispatch', head_repository: { full_name: 'honua-io/honua-server' },
  html_url: `https://runs/${id}`,
});
// The API lists only the newest attempt of a run; each earlier one is read by its number.
const runAgain = (id, title, conclusions) => {
  const attempts = conclusions.map((conclusion, index) => ({ ...trunkRun(id, title, conclusion), run_attempt: index + 1 }));
  return { ...attempts.at(-1), earlierAttempts: attempts.slice(0, -1) };
};
const affectedRuns = Array.from({ length: 250 }, (_, index) => (
  trunkRun(`affected-${index}`, 'CI affected a..b', 'success')));
function trunkRunsApi(runsByWorkflow) {
  return {
    async listWorkflowRuns(request) {
      assert.equal(request.branch, 'trunk');
      const runs = (runsByWorkflow[request.workflow_id] ?? []).filter(run => !request.status || run.status === request.status);
      return pageOfRuns(runs, request);
    },
    async getWorkflowRunAttempt({ run_id, attempt_number }) {
      const run = Object.values(runsByWorkflow).flat().find(candidate => candidate.id === run_id);
      return { data: run.earlierAttempts[attempt_number - 1] };
    },
  };
}
const redTrunkAlarm = {
  title: 'Trunk CI is red', user: { login: 'github-actions[bot]' }, html_url: 'https://issues/3' };
// Answers the two label queries of the trunk-red hold: the open alarm issues and the held pull requests.
const issuesByLabel = (alarms, held = []) => async (method, request) => {
  assert.equal(request.state, 'open');
  return { 'trunk-signal': alarms, 'trunk-red-hold': held }[request.labels];
};
async function newestFullRun(runs, { interopRuns = [], interopBlocks = '', alarms = [] } = {}) {
  const outputs = {};
  const byWorkflow = { 'ci.yml': runs, 'client-interop-nightly.yml': interopRuns };
  await vm.runInNewContext(`(async () => {${trunkScript}})()`, {
    context: { repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { setOutput(name, value) { outputs[name] = value; } },
    process: { env: { CLIENT_INTEROP_BLOCKS_TRUNK: interopBlocks } },
    github: { paginate: issuesByLabel(alarms), rest: { actions: trunkRunsApi(byWorkflow), issues: {} } },
  });
  return outputs;
}
test('the trunk verdict is the newest full run that reached a verdict', async () => {
  assert.deepEqual(await newestFullRun([
    trunkRun(4, 'CI affected affected abc..def', 'success'), trunkRun(3, 'CI full ', 'cancelled'),
    trunkRun(2, 'CI full ', 'failure'), trunkRun(1, 'CI full ', 'success'),
  ]), { conclusion: 'failure', url: 'https://runs/2' });
  assert.deepEqual(await newestFullRun([trunkRun(1, 'CI affected x', 'failure')]), { conclusion: 'unknown', url: '' });
});
test('an open red-trunk alarm of the watchdog makes a green or unknown trunk red', async () => {
  const red = { conclusion: 'failure', url: 'https://issues/3' };
  const green = { conclusion: 'success', url: 'https://runs/1' };
  const greenRuns = [trunkRun(1, 'CI full ', 'success')];
  assert.deepEqual(await newestFullRun(greenRuns, { alarms: [redTrunkAlarm] }), red);
  assert.deepEqual(await newestFullRun([], { alarms: [redTrunkAlarm] }), red);
  for (const other of [{ title: 'Trunk CI signal is stale' }, { user: { login: 'someone' } }]) {
    assert.deepEqual(await newestFullRun(greenRuns, { alarms: [{ ...redTrunkAlarm, ...other }] }), green);
  }
});
test('the trunk verdict is found behind more than a page of affected runs', async () => {
  const red = trunkRun(1, 'CI full ', 'failure');
  assert.deepEqual(await newestFullRun([...affectedRuns, red]), { conclusion: 'failure', url: 'https://runs/1' });
  assert.deepEqual(await newestFullRun(affectedRuns), { conclusion: 'unknown', url: '' });
});
test('a full run that failed to start is a red verdict, and a run without a title is skipped', async () => {
  assert.deepEqual(await newestFullRun([
    trunkRun(3, null, 'success'), trunkRun(2, 'CI full ', 'startup_failure'), trunkRun(1, 'CI full ', 'success'),
  ]), { conclusion: 'startup_failure', url: 'https://runs/2' });
});
const RERUN_VERDICTS = [
  { attempts: ['failure', null], verdict: 'failure' },
  { attempts: ['failure', 'cancelled'], verdict: 'failure' },
  { attempts: ['failure', 'cancelled', null], verdict: 'failure' },
  { attempts: ['failure', 'failure'], verdict: 'failure' },
  { attempts: ['failure', 'success'], verdict: 'success' },
  { attempts: ['success', null], verdict: 'success' },
];
test('a full run that is run again keeps its last verdict until the new attempt reaches one', async () => {
  for (const { attempts, verdict } of RERUN_VERDICTS) {
    const olderVerdict = verdict === 'success' ? 'failure' : 'success';
    for (const title of ['CI full ', 'CI routed abc']) {
      assert.deepEqual(await newestFullRun([runAgain(2, title, attempts), trunkRun(1, 'CI full ', olderVerdict)]),
        { conclusion: verdict, url: 'https://runs/2' }, attempts.join());
    }
  }
});
test('a full run without any verdict yet leaves the verdict to the run before it', async () => {
  for (const attempts of [[null], ['cancelled'], ['cancelled', null]]) {
    for (const olderVerdict of ['failure', 'success']) {
      assert.deepEqual(await newestFullRun([runAgain(2, 'CI full ', attempts), trunkRun(1, 'CI full ', olderVerdict)]),
        { conclusion: olderVerdict, url: 'https://runs/1' }, attempts.join());
    }
  }
});
test('every reader of the trunk verdict holds the same text', () => {
  const sharedText = (file, end) => fs.readFileSync(`.github/workflows/${file}`, 'utf8')
    .split('            const attemptWithVerdict = ')[1].split(end)[0];
  const attemptText = file => sharedText(file, '\n            };\n');
  const newestText = file => sharedText(file, '\n              return undefined;\n            };\n');
  const alarmText = file => fs.readFileSync(`.github/workflows/${file}`, 'utf8')
    .split('            const openRedTrunkAlarm = ')[1].split(';\n')[0];
  assert.equal(alarmText('trunk-red-hold-release.yml'), alarmText('auto-merge-ready.yml'));
  assert.equal(attemptText('trunk-red-hold-release.yml'), attemptText('auto-merge-ready.yml'));
  assert.equal(attemptText('trunk-signal-watchdog.yml'), attemptText('auto-merge-ready.yml'));
  assert.equal(newestText('trunk-red-hold-release.yml'), newestText('auto-merge-ready.yml'));
});
test('a red full interop nightly holds trunk only while the blocking flag is on', async () => {
  const ci = [trunkRun(1, 'CI full ', 'success')];
  const interopRuns = [trunkRun(3, 'Real-Client Interop lanes gdal', 'success'), trunkRun(2, 'Real-Client Interop full', 'failure')];
  assert.deepEqual(await newestFullRun(ci, { interopRuns }), { conclusion: 'success', url: 'https://runs/1' });
  assert.deepEqual(await newestFullRun(ci, { interopRuns, interopBlocks: 'true' }),
    { conclusion: 'failure', url: 'https://runs/2' });
  assert.deepEqual(await newestFullRun(ci, { interopRuns: [trunkRun(4, 'Real-Client Interop full', 'success')], interopBlocks: 'true' }),
    { conclusion: 'success', url: 'https://runs/1' });
});
test('trunk-fix and trunk-red-hold label events re-evaluate admission', () => {
  for (const name of ['trunk-fix', 'trunk-red-hold']) {
    assert.match(bridge, new RegExp(`github\\.event\\.label\\.name == '${name}'`));
  }
  assert.match(workflow, /TRUNK_FULL_RUN_CONCLUSION: \$\{\{ steps\.trunk\.outputs\.conclusion \}\}/);
});
test('a green full run on trunk releases every held pull request through the bot', async () => {
  const release = fs.readFileSync('.github/workflows/trunk-red-hold-release.yml', 'utf8');
  assert.match(release, /conclusion == 'success'/);
  assert.match(release, /startsWith\(github\.event\.workflow_run\.display_title, 'CI full'\)/);
  assert.match(release, /head_branch == 'trunk'/);
  assert.match(release, /github-token: \$\{\{ steps\.bot\.outputs\.token \}\}/);
  assert.doesNotMatch(release, /actions\/checkout/);
  const releaseScript = release.split('          script: |\n').at(-1).replace(/^            /gm, '');
  const removed = [];
  const summary = { addRaw() { return this; }, async write() {} };
  await vm.runInNewContext(`(async () => {${releaseScript}})()`, {
    context: { repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { info() {}, summary },
    process: { env: { CLIENT_INTEROP_BLOCKS_TRUNK: '', GREEN_RUN_URL: 'https://runs/9' } },
    github: {
      paginate: issuesByLabel([], [{ number: 7, pull_request: {} }, { number: 8 }, { number: 9, pull_request: {} }]),
      rest: {
        actions: { async listWorkflowRuns() { return { data: { workflow_runs: [] } }; } },
        issues: { listForRepo() {}, async removeLabel({ issue_number, name }) { removed.push([issue_number, name]); } },
      },
    },
  });
  assert.deepEqual(removed, [[7, 'trunk-red-hold'], [9, 'trunk-red-hold']]);
});

async function dispatchedRunVerdict(run, afterRun = '41') {
  const release = fs.readFileSync('.github/workflows/trunk-red-hold-release.yml', 'utf8');
  const verdictScript = release.split('          script: |\n')[1].split('\n\n')[0].replace(/^            /gm, '');
  const outputs = {};
  await vm.runInNewContext(`(async () => {${verdictScript}})()`, {
    context: { repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { info() {}, warning() {}, setOutput(name, value) { outputs[name] = value; } },
    process: { env: { AFTER_RUN: afterRun } },
    github: { rest: { actions: {
      async getWorkflowRun({ run_id }) {
        assert.equal(run_id, 41);
        return { data: run };
      },
    } } },
    setTimeout,
  });
  return outputs.release;
}

const greenDispatchedFullRun = {
  id: 41, status: 'completed', conclusion: 'success', head_branch: 'trunk', event: 'workflow_dispatch',
  head_repository: { full_name: 'honua-io/honua-server' }, path: '.github/workflows/ci.yml',
  display_title: 'CI full ', html_url: 'https://runs/41',
};

test('a green full run dispatched with the Actions token releases holds through its CI Gate dispatch', async () => {
  const ci = fs.readFileSync('.github/workflows/ci.yml', 'utf8');
  assert.match(ci, /gh workflow run trunk-red-hold-release\.yml --repo "\$\{GITHUB_REPOSITORY\}" --ref trunk -f after_run="\$\{GITHUB_RUN_ID\}"/);
  const release = fs.readFileSync('.github/workflows/trunk-red-hold-release.yml', 'utf8');
  assert.match(release, /needs\.dispatched-run\.outputs\.release == 'true'/);
  assert.equal(await dispatchedRunVerdict(greenDispatchedFullRun), 'true');
  assert.equal(await dispatchedRunVerdict({ ...greenDispatchedFullRun, display_title: 'CI routed abc' }), 'true');
});

test('a dispatched run that is red, affected, off trunk or of another workflow leaves holds in place', async () => {
  assert.equal(await dispatchedRunVerdict({ ...greenDispatchedFullRun, conclusion: 'failure' }), 'false');
  assert.equal(await dispatchedRunVerdict({ ...greenDispatchedFullRun, display_title: 'CI affected a..b' }), 'false');
  assert.equal(await dispatchedRunVerdict({ ...greenDispatchedFullRun, head_branch: 'feature' }), 'false');
  assert.equal(await dispatchedRunVerdict({ ...greenDispatchedFullRun, path: '.github/workflows/pr-gate.yml' }), 'false');
});

test('the watchdog releases holds without a run when it closes the alarm', async () => {
  assert.equal(await dispatchedRunVerdict(undefined, ''), 'true');
});

async function releaseScriptRemoved(clientInteropBlocks, runsByWorkflow, greenRun = { id: 41, run_attempt: 1 }) {
  const release = fs.readFileSync('.github/workflows/trunk-red-hold-release.yml', 'utf8');
  const releaseScript = release.split('          script: |\n').at(-1).replace(/^            /gm, '');
  const removed = [];
  const summary = { addRaw() { return this; }, async write() {} };
  await vm.runInNewContext(`(async () => {${releaseScript}})()`, {
    context: { repo: { owner: 'honua-io', repo: 'honua-server' } },
    core: { info() {}, summary },
    process: { env: {
      CLIENT_INTEROP_BLOCKS_TRUNK: clientInteropBlocks, GREEN_RUN_URL: 'https://runs/9',
      GREEN_RUN_WORKFLOW: `.github/workflows/${greenRun.workflow ?? 'ci.yml'}`,
      GREEN_RUN_ID: String(greenRun.id), GREEN_RUN_ATTEMPT: String(greenRun.run_attempt),
    } },
    github: {
      paginate: issuesByLabel(greenRun.alarms ?? [], [{ number: 7, pull_request: {} }]),
      rest: {
        actions: trunkRunsApi(runsByWorkflow),
        issues: { listForRepo() {}, async removeLabel({ issue_number, name }) { removed.push([issue_number, name]); } },
      },
    },
  });
  return removed;
}

const RELEASED = [[7, 'trunk-red-hold']];
const greenFullRun = trunkRun(41, 'CI full ', 'success');
test('release holds stay while the red-trunk alarm is open', async () => {
  const green = { id: 41, run_attempt: 1 };
  assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': [greenFullRun] }, { ...green, alarms: [redTrunkAlarm] }), []);
  assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': [greenFullRun] }, green), RELEASED);
});
test('release holds stay when a newer CI routed or CI full run failed even without CLIENT_INTEROP_BLOCKS_TRUNK', async () => {
  for (const conclusion of ['failure', 'timed_out', 'startup_failure']) {
    const routedRed = trunkRun(99, 'CI routed abc', conclusion);
    for (const interopBlocks of ['', 'true']) {
      assert.deepEqual(await releaseScriptRemoved(interopBlocks, { 'ci.yml': [routedRed, greenFullRun] }), []);
    }
    assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': [...affectedRuns, routedRed, greenFullRun] }), []);
  }
  for (const notAVerdict of [
    { head_repository: { full_name: 'fork/honua-server' } }, { event: 'push' }, { conclusion: 'cancelled' },
  ]) {
    const newer = { ...trunkRun(99, 'CI routed abc', 'failure'), ...notAVerdict };
    assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': [newer, greenFullRun] }), RELEASED);
  }
});
test('a red full run that is run again holds pull requests until the new attempt is green', async () => {
  for (const { attempts, verdict } of RERUN_VERDICTS) {
    assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': [runAgain(99, 'CI full ', attempts), greenFullRun] }),
      verdict === 'success' ? RELEASED : [], attempts.join());
  }
});
test('the attempt that just went green releases holds while the run list still shows it as running', async () => {
  const greenSecondAttempt = { id: 99, run_attempt: 2 };
  const removedFor = (...runs) => releaseScriptRemoved('', { 'ci.yml': [...runs, greenFullRun] }, greenSecondAttempt);
  const staleListing = runAgain(99, 'CI full ', ['failure', null]);
  assert.deepEqual(await removedFor(staleListing), RELEASED);
  assert.deepEqual(await removedFor(runAgain(99, 'CI full ', ['failure', 'success', 'failure'])), []);
  assert.deepEqual(await removedFor(trunkRun(100, 'CI full ', 'failure'), staleListing), []);
});
test('a run that just went green on its first attempt releases holds while the run list still shows it as running', async () => {
  const listing = [trunkRun(99, 'CI full ', null), trunkRun(41, 'CI full ', 'failure')];
  const greenFirstAttempt = { id: 99, run_attempt: 1 };
  assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': listing }, greenFirstAttempt), RELEASED);
  assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': listing.slice(1) }, greenFirstAttempt), RELEASED);
});
test('a green run releases no holds over a red run of another workflow', async () => {
  const redCi = { 'ci.yml': [trunkRun(41, 'CI full ', 'failure')],
    'client-interop-nightly.yml': [trunkRun(99, 'Real-Client Interop full', null)] };
  const greenInterop = { workflow: 'client-interop-nightly.yml', id: 99, run_attempt: 1 };
  assert.deepEqual(await releaseScriptRemoved('true', redCi, greenInterop), []);
  const redInterop = { 'ci.yml': [trunkRun(99, 'CI full ', null)],
    'client-interop-nightly.yml': [trunkRun(41, 'Real-Client Interop full', 'failure')] };
  assert.deepEqual(await releaseScriptRemoved('true', redInterop, { id: 99, run_attempt: 1 }), []);
});
test('a red run newer than the run that just went green keeps the holds', async () => {
  const listing = [trunkRun(100, 'CI full ', 'failure'), trunkRun(99, 'CI full ', null), trunkRun(41, 'CI full ', 'failure')];
  assert.deepEqual(await releaseScriptRemoved('', { 'ci.yml': listing }, { id: 99, run_attempt: 1 }), []);
});
