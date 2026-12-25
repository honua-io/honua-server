'use strict';

// Keeps one rolling issue per failing scheduled workflow job across the organisation's
// repositories: opened on the first failure, a comment per later failing run, closed on green and
// reopened (not duplicated) when the job fails again. A workflow listed in `stopTheLine` also keeps
// one owner issue for the whole red run. Called by .github/workflows/scheduled-failure-issues.yml.
// Plain API calls only; no model is involved. This repository is public, so logs and the
// job summary never name a private repository.

const LABEL = 'scheduled-failure';
const FAILED = new Set(['failure', 'timed_out', 'startup_failure']);
const SETTLED = new Set(['success', ...FAILED]);
const NO_JOB = '(no job ran)';
const HOUR = 3600 * 1000;
const ALREADY_EXISTS = 422;
const DUE_HOURS = 24;
const DEFAULT_ISSUES_PER_RUN = 5;
const DEFAULT_RUNS_PER_WORKFLOW = 6;
const DEFAULT_LOOKBACK_HOURS = 72;
const SHORT_SHA = 10;
const PRIVATE_LABEL = 'a private repository';
const TIME_LIMIT = /^The job has exceeded the maximum execution time of /;
const CANCELLED_JOBS_QUERY = `query($suite: ID!) {
  node(id: $suite) {
    ... on CheckSuite {
      checkRuns(first: 100, filterBy: { checkType: LATEST, conclusions: [CANCELLED] }) {
        pageInfo { hasNextPage }
        nodes { databaseId annotations(first: 50) { pageInfo { hasNextPage } nodes { message } } }
      }
    }
  }
}`;

const markerFor = key => `<!-- ${LABEL} key=${key} -->`;
const runMarkerFor = run => `<!-- ${LABEL} run=${run.id} -->`;
const jobKeyOf = (path, name) => `${path}::${name.replace(/\s+/g, '_')}`;
const titleOf = (workflowName, jobName) => `Scheduled run failing: ${workflowName} / ${jobName}`;
const keyOf = body => (String(body || '').match(/<!-- scheduled-failure key=(\S+) -->/) || [])[1];
const fileOf = path => path.split('/').pop();
const isoSeconds = date => date.toISOString().replace(/\.\d+Z$/, 'Z');
const shortSha = run => run.head_sha.slice(0, SHORT_SHA);
const byCreated = (a, b) => Date.parse(a.created_at) - Date.parse(b.created_at);
const ref = (ctx, issueNumber) => `${ctx.label}#${ctx.isPrivate ? '' : issueNumber}`;

function ownerFor(config, repo, path) {
  const entry = config.repos?.[repo] || {};
  return { ...config.defaultOwner, ...(entry.default || {}), ...(entry.workflows?.[fileOf(path)] || {}) };
}

// Automation dispatches that carry a workflow's scheduled work. Each rule names the ref
// (`default` for the default branch, otherwise a pattern) and optionally the run-title pattern of
// a complete run, so partial runs (honua-server "CI affected") never count. The dispatching
// `actor` must match the rule's `actor` pattern, a bot account unless the rule says otherwise:
// an orchestrator that dispatches with a person's token is recognised by its ref and title.
const BOT_ACTOR = '\\[bot\\]$';
// `actor` is who dispatched the run; a person's rerun changes only `triggering_actor`.
const dispatchedByRuleActor = (rule, run) => new RegExp(rule.actor || BOT_ACTOR).test(run.actor?.login || '');
const onRuleRef = (rule, run, defaultBranch) =>
  (rule.ref === 'default' ? run.head_branch === defaultBranch : new RegExp(rule.ref).test(run.head_branch || ''));

function isRuledBotDispatch({ config, repo, defaultBranch }, run) {
  const rule = config.dispatchWorkflows?.[repo]?.[fileOf(run.path)];
  if (run.event !== 'workflow_dispatch' || !rule || !dispatchedByRuleActor(rule, run)) return false;
  return onRuleRef(rule, run, defaultBranch) && new RegExp(rule.title || '').test(run.display_title || '');
}

function isSweptRun(ctx, run) {
  const ignored = ctx.config.ignore?.[ctx.repo] || [];
  if (ignored.includes(fileOf(run.path))) return false;
  return run.event === 'schedule' || isRuledBotDispatch(ctx, run);
}

// GitHub reports a job stopped by its own time limit as cancelled, like one stopped by a person or
// by a newer run; only the job's annotation tells them apart. One request covers all of a run's jobs.
async function timedOutJobIds(ctx, run) {
  const { node } = await ctx.github.graphql(CANCELLED_JOBS_QUERY, { suite: run.check_suite_node_id });
  if (!node?.checkRuns) throw new Error('no check results returned');
  const { nodes: jobs, pageInfo } = node.checkRuns;
  const timedOut = jobs.filter(job => job.annotations.nodes.some(({ message }) => TIME_LIMIT.test(message)));
  const incomplete = pageInfo.hasNextPage || jobs.some(job => job.annotations.pageInfo.hasNextPage);
  if (!timedOut.length && incomplete) throw new Error('the list of annotations is incomplete');
  return new Set(timedOut.map(job => job.databaseId));
}

// A cancelled run whose reason cannot be read is no result: neither a failure nor a pass.
async function hitTimeLimit(ctx, run) {
  try {
    const jobIds = await timedOutJobIds(ctx, run);
    ctx.timedOutJobs.set(run.id, jobIds);
    return jobIds.size > 0;
  } catch (error) {
    const which = ctx.isPrivate ? `a run in ${ctx.label}` : `${ctx.label} run ${run.id}`;
    const detail = ctx.isPrivate ? `HTTP ${error.status || 'error'}` : error.message;
    ctx.core.warning(`cannot read why ${which} was cancelled, so it counts as no result: ${detail}`);
    return false;
  }
}

const jobFailed = (ctx, run, job) =>
  FAILED.has(job.conclusion) || Boolean(ctx.timedOutJobs.get(run.id)?.has(job.id));

// Settled swept runs per workflow path, oldest first.
async function runsByWorkflow(ctx, runs) {
  const byPath = new Map();
  const seen = new Set();
  for (const run of runs) {
    if (seen.has(run.id) || run.status !== 'completed' || !isSweptRun(ctx, run)) continue;
    seen.add(run.id);
    if (!SETTLED.has(run.conclusion) && !(run.conclusion === 'cancelled' && await hitTimeLimit(ctx, run))) continue;
    if (!byPath.has(run.path)) byPath.set(run.path, []);
    byPath.get(run.path).push(run);
  }
  for (const list of byPath.values()) list.sort(byCreated);
  return byPath;
}

// Cached per sweep: a run's jobs are read for filing, hand-off checks and per-job closes.
async function jobsOf(ctx, run) {
  const { github, owner, repo, jobCache } = ctx;
  if (!jobCache.has(run.id)) {
    jobCache.set(run.id, github.paginate('GET /repos/{owner}/{repo}/actions/runs/{run_id}/jobs', {
      owner, repo, run_id: run.id, filter: 'latest', per_page: 100,
    }));
  }
  return jobCache.get(run.id);
}

// A workflow with a successJobs pattern (honua-server's nightly container build hands off to a
// candidate-tag run) is green only when a matching job succeeded; a hand-off-only success is ignored.
async function withoutHandoffs(ctx, path, runs) {
  const pattern = ctx.config.successJobs?.[ctx.repo]?.[fileOf(path)];
  if (!pattern) return runs;
  const kept = [];
  for (const run of runs) {
    const proof = run.conclusion !== 'success'
      || (await jobsOf(ctx, run)).some(job => job.conclusion === 'success' && new RegExp(pattern).test(job.name));
    if (proof) kept.push(run);
  }
  return kept;
}

// Create-and-ignore-422 instead of probing: a failed request's path lands in the public log.
async function ensureLabel(ctx, name) {
  const { github, owner, repo, labelCache } = ctx;
  const id = `${repo}/${name}`;
  if (labelCache.has(id)) return;
  try {
    await github.request('POST /repos/{owner}/{repo}/labels', {
      owner, repo, name, color: name === LABEL ? 'b60205' : 'ededed',
    });
  } catch (error) {
    if (error.status !== ALREADY_EXISTS) throw error;
  }
  labelCache.add(id);
}

// Octokit's request log prints the path of every failed request; private names are replaced.
function redactLogs(github, privateNames) {
  if (!github.log || !privateNames.length) return;
  const pattern = new RegExp(privateNames.map(name => name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|'), 'g');
  const redact = value => (typeof value === 'string' ? value.replace(pattern, PRIVATE_LABEL) : value);
  for (const level of ['debug', 'info', 'warn', 'error']) {
    const original = github.log[level];
    if (typeof original === 'function') github.log[level] = (...args) => original(...args.map(redact));
  }
}

// Gate and summary jobs fail because a job they need failed; they get an issue only when nothing else
// failed. Cancelled jobs stand in when a failed run has no failed job.
async function failedJobs(ctx, run) {
  const jobs = await jobsOf(ctx, run);
  const failed = jobs
    .filter(job => jobFailed(ctx, run, job))
    .sort((a, b) => Date.parse(a.started_at || 0) - Date.parse(b.started_at || 0));
  const downstream = new RegExp(ctx.config.downstreamJobPattern || '^$');
  const causes = failed.filter(job => !downstream.test(job.name));
  if (causes.length) return causes;
  if (failed.length) return failed;
  const cancelled = jobs.filter(job => job.conclusion === 'cancelled');
  return cancelled.length ? cancelled : [{ name: NO_JOB, html_url: run.html_url }];
}

function issueBody({ run, job, jobs, lane, key, due, workflowName }) {
  const others = jobs.filter(other => other.name !== job.name).map(other => `\`${other.name}\``);
  const lines = [
    job.stopTheLine
      ? `The full run of **${workflowName}** is red. Stop the line: only fixes or reverts for the failing jobs merge into their area until a full run is green.`
      : `The scheduled workflow **${workflowName}** failed in job \`${job.name}\`.`,
    '',
    `- Run: ${run.html_url} (${run.created_at}, ${run.event}, \`${shortSha(run)}\`)`,
    `- Job: ${job.html_url}`,
    `- Owner lane: \`${lane.lane}\``,
    `- Due: ${due}`,
  ];
  if (others.length) lines.push(`- ${job.stopTheLine ? 'Failed jobs' : 'Other failed jobs in this run'}: ${others.join(', ')}`);
  lines.push('', 'Fix the cause, or quarantine it with a ticket. This issue closes itself when this job, or the',
    'whole workflow, succeeds in a later scheduled run; each new failing run adds a comment.',
    '', markerFor(key), runMarkerFor(run));
  return lines.join('\n');
}

async function comment(ctx, issueNumber, body) {
  const { github, owner, repo } = ctx;
  await github.request('POST /repos/{owner}/{repo}/issues/{issue_number}/comments', {
    owner, repo, issue_number: issueNumber, body,
  });
}

// A success closes only issues whose recorded runs are all older (run ids only grow), so a failed
// run being re-run, or a cancelled re-run, never lets an earlier success close it.
async function newestRecordedRun(ctx, issue) {
  const texts = [issue.body, ...(await commentsOf(ctx, issue)).map(item => item.body)];
  const ids = texts.flatMap(text => [...String(text || '').matchAll(/<!-- scheduled-failure run=(\d+) -->/g)]);
  return Math.max(0, ...ids.map(match => Number(match[1])));
}

async function closeIssues(ctx, issues, { run, what = 'Scheduled run' }) {
  const { github, owner, repo, report } = ctx;
  for (const issue of issues) {
    if (await newestRecordedRun(ctx, issue) > run.id) continue;
    await comment(ctx, issue.number, `${what} ${run.html_url} succeeded on \`${shortSha(run)}\`; closing.`);
    await github.request('PATCH /repos/{owner}/{repo}/issues/{issue_number}', {
      owner, repo, issue_number: issue.number, state: 'closed', state_reason: 'completed',
    });
    issue.state = 'closed';
    report.closed.push(ref(ctx, issue.number));
  }
}

// The issues list returns `comments` as a count, so fetched comment lists are cached per sweep.
// Only the issue author's comments are kept: the bot opened the issue, and run markers written by
// anyone else (public repositories accept comments from any user) must not steer the sweep.
async function commentsOf(ctx, issue) {
  const { github, owner, repo, commentCache } = ctx;
  if (!commentCache.has(issue.number)) {
    const all = await github.paginate('GET /repos/{owner}/{repo}/issues/{issue_number}/comments', {
      owner, repo, issue_number: issue.number, per_page: 100,
    });
    commentCache.set(issue.number, all.filter(item => item.user?.login === issue.user?.login));
  }
  return commentCache.get(issue.number);
}

async function mentionsRun(ctx, issue, run) {
  const marker = runMarkerFor(run);
  if (issue.body?.includes(marker)) return true;
  return (await commentsOf(ctx, issue)).some(item => item.body?.includes(marker));
}

const claimText = (ctx, { lane, run, due }) =>
  `claimed: ${lane.lane} ${isoSeconds(ctx.now)} - auto-assigned owner of ${fileOf(run.path)} (due ${due})`;

// An issue whose claim comment failed after it was opened gets the claim on a later sweep.
async function recordFailure(ctx, { issue, run, job, jobs, lane, due }) {
  const comments = await commentsOf(ctx, issue);
  if (!comments.some(item => item.body?.startsWith('claimed: '))) {
    const claim = claimText(ctx, { lane, run, due });
    await comment(ctx, issue.number, claim);
    comments.push({ body: claim });
  }
  if (await mentionsRun(ctx, issue, run)) return;
  const failing = job.stopTheLine
    ? `, failed jobs ${jobs.filter(other => !other.stopTheLine).map(other => `\`${other.name}\``).join(', ')}`
    : `, job ${job.html_url}`;
  const body = `Failed again: ${run.html_url} (${run.created_at}, \`${shortSha(run)}\`)${failing}.\n\n${runMarkerFor(run)}`;
  await comment(ctx, issue.number, body);
  comments.push({ body });
  ctx.report.updated.push(ref(ctx, issue.number));
}

async function openIssue(ctx, args) {
  const { github, owner, repo, report } = ctx;
  for (const name of args.labels) await ensureLabel(ctx, name);
  const body = issueBody(args);
  const { data: issue } = await github.request('POST /repos/{owner}/{repo}/issues', {
    owner, repo, labels: args.labels, body,
    title: titleOf(args.workflowName, args.job.name),
  });
  report.opened.push(ref(ctx, issue.number));
  const claim = claimText(ctx, args);
  await comment(ctx, issue.number, claim);
  ctx.commentCache.set(issue.number, [{ body: claim }]);
  return { number: issue.number, body, state: 'open', user: issue.user };
}

async function workflowNameOf(ctx, run) {
  const { github, owner, repo, workflowNames } = ctx;
  if (!workflowNames.has(run.workflow_id)) {
    const { data } = await github.request('GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}', {
      owner, repo, workflow_id: run.workflow_id,
    });
    workflowNames.set(run.workflow_id, data.name || run.path);
  }
  return workflowNames.get(run.workflow_id);
}

// The newest closed issue for a job is its rolling issue, unless someone retired it as not planned.
// Issues closed inside the run window are already known; older ones are found by exact title.
const isRollingCandidate = (issue, key) => issue.state !== 'open' && issue.state_reason !== 'not_planned'
  && !issue.pull_request && issue.user?.type === 'Bot' && keyOf(issue.body) === key;

async function closedRollingIssue(ctx, { issues, key, title }) {
  const known = issues.filter(issue => isRollingCandidate(issue, key)).sort((a, b) => b.number - a.number)[0];
  if (known) return known;
  const { github, owner, repo } = ctx;
  try {
    const found = await github.paginate('GET /search/issues', {
      q: `repo:${owner}/${repo} is:issue is:closed label:${LABEL} in:title "${title.replace(/"/g, '')}"`,
      sort: 'created', order: 'desc', per_page: 20,
    });
    return found.filter(issue => issue.title === title && isRollingCandidate(issue, key))
      .sort((a, b) => b.number - a.number)[0];
  } catch (error) {
    ctx.core?.warning(`rolling issue search failed (${error.status || 'error'}); opening a new issue`);
    return undefined;
  }
}

async function reopenIssue(ctx, issue) {
  const { github, owner, repo, report } = ctx;
  await github.request('PATCH /repos/{owner}/{repo}/issues/{issue_number}', {
    owner, repo, issue_number: issue.number, state: 'open',
  });
  report.reopened.push(ref(ctx, issue.number));
  return { ...issue, state: 'open', state_reason: 'reopened' };
}

// A run already recorded on a closed issue (closed by hand or by a fix PR) is not filed again.
async function recordedOnClosed(ctx, { issues, key, run }) {
  for (const issue of issues.filter(item => item.state !== 'open' && keyOf(item.body) === key)) {
    if (await mentionsRun(ctx, issue, run)) return true;
  }
  return false;
}

const stopTheLineJob = (ctx, path, run) => {
  const name = ctx.config.stopTheLine?.[ctx.repo]?.[fileOf(path)];
  return name ? { name, html_url: run.html_url, stopTheLine: true } : null;
};

async function fileRunFailures(ctx, { path, run, issues }) {
  const failed = await failedJobs(ctx, run);
  const owner = stopTheLineJob(ctx, path, run);
  const jobs = owner ? [owner, ...failed] : failed;
  const lane = ownerFor(ctx.config, ctx.repo, path);
  const labels = ['bug', lane.area, LABEL].filter(Boolean);
  const due = isoSeconds(new Date(ctx.now.getTime() + DUE_HOURS * HOUR));
  let budget = ctx.config.maxIssuesPerRun || DEFAULT_ISSUES_PER_RUN;
  for (const job of jobs) {
    const key = jobKeyOf(path, job.name);
    const existing = issues.find(issue => issue.state === 'open' && keyOf(issue.body) === key);
    if (await recordedOnClosed(ctx, { issues, key, run })) continue;
    if (existing) {
      await recordFailure(ctx, { issue: existing, run, job, jobs, lane, due });
    } else if (budget > 0 || job.stopTheLine) {
      if (!job.stopTheLine) budget -= 1;
      const workflowName = await workflowNameOf(ctx, run);
      const closed = await closedRollingIssue(ctx, { issues, key, title: titleOf(workflowName, job.name) });
      if (closed) {
        const reopened = await reopenIssue(ctx, closed);
        const known = issues.indexOf(closed);
        issues.splice(known < 0 ? issues.length : known, known < 0 ? 0 : 1, reopened);
        await recordFailure(ctx, { issue: reopened, run, job, jobs, lane, due });
      } else {
        issues.push(await openIssue(ctx, { run, job, jobs, lane, key, due, labels, workflowName }));
      }
    }
  }
}

async function listRuns(ctx, since) {
  const { github, owner, repo, config } = ctx;
  const window = { owner, repo, per_page: 100, created: `>=${since}`, exclude_pull_requests: true };
  const runs = await github.paginate('GET /repos/{owner}/{repo}/actions/runs', { ...window, event: 'schedule' });
  for (const workflow_id of Object.keys(config.dispatchWorkflows?.[repo] || {})) {
    runs.push(...await github.paginate('GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}/runs', {
      ...window, workflow_id, event: 'workflow_dispatch',
    }));
  }
  return runs;
}

// Bot-opened issues only. Every open issue regardless of age (a weekly workflow's issue may be untouched for days), plus
// issues closed inside the run window, whose run markers stop a recorded run being filed again.
async function knownIssues(ctx, since) {
  const { github, owner, repo } = ctx;
  const list = params => github.paginate('GET /repos/{owner}/{repo}/issues', { owner, repo, labels: LABEL, per_page: 100, ...params });
  const issues = [...await list({ state: 'open' }), ...await list({ state: 'closed', since })];
  return issues.filter(issue => !issue.pull_request && issue.user?.type === 'Bot' && keyOf(issue.body));
}

// An open issue that records none of the runs after the workflow's last success belongs to a
// failure that success fixed, even though a later run failed in another job.
async function closeFixedIssues(ctx, { issues, success, laterRuns }) {
  const fixed = [];
  for (const issue of issues.filter(item => item.state === 'open')) {
    let current = false;
    for (const run of laterRuns) current = current || await mentionsRun(ctx, issue, run);
    if (!current) fixed.push(issue);
  }
  await closeIssues(ctx, fixed, { run: success });
}

// An open issue whose job ran again after its newest recorded failure and succeeded the last
// time it settled is fixed, even while another job keeps the workflow red. Runs are read newest
// first and the scan stops at the job's latest verdict; skipped or cancelled jobs give none.
async function latestJobVerdict(ctx, { path, runs, key, after }) {
  for (const run of [...runs].reverse()) {
    if (run.id <= after) return null;
    const job = (await jobsOf(ctx, run)).find(item => jobKeyOf(path, item.name) === key);
    if (job?.conclusion === 'success') return { run, job };
    if (job && jobFailed(ctx, run, job)) return null;
  }
  return null;
}

async function closeJobsNowPassing(ctx, { path, runs, issues }) {
  for (const issue of issues.filter(item => item.state === 'open')) {
    const after = await newestRecordedRun(ctx, issue);
    const passed = await latestJobVerdict(ctx, { path, runs, key: keyOf(issue.body), after });
    if (passed) await closeIssues(ctx, [issue], { run: passed.run, what: `Job \`${passed.job.name}\` in scheduled run` });
  }
}

// The newest failed runs after the workflow's last success are filed oldest first, so a job that
// failed only in an earlier run still gets its issue; a successful newest run closes them all.
// A failure followed by a success before any sweep is not filed.
async function sweepWorkflow(ctx, { path, runs, issues }) {
  const latest = runs[runs.length - 1];
  if (latest.conclusion === 'success') {
    await closeIssues(ctx, issues.filter(issue => issue.state === 'open'), { run: latest });
    return;
  }
  const lastSuccess = runs.map(run => run.conclusion).lastIndexOf('success');
  const laterRuns = runs.slice(lastSuccess + 1);
  const cap = ctx.config.maxRunsPerWorkflow || DEFAULT_RUNS_PER_WORKFLOW;
  for (const run of laterRuns.slice(-cap)) {
    await fileRunFailures(ctx, { path, run, issues });
  }
  // Close as fixed only when every failure after the success was replayed this sweep.
  if (lastSuccess >= 0 && laterRuns.length <= cap) await closeFixedIssues(ctx, { issues, success: runs[lastSuccess], laterRuns });
  await closeJobsNowPassing(ctx, { path, runs, issues });
}

async function sweepRepo(ctx) {
  const since = isoSeconds(new Date(ctx.now.getTime() - (ctx.config.lookbackHours || DEFAULT_LOOKBACK_HOURS) * HOUR));
  const byPath = await runsByWorkflow(ctx, await listRuns(ctx, since));
  const known = await knownIssues(ctx, since);
  for (const [path, swept] of byPath) {
    const runs = await withoutHandoffs(ctx, path, swept);
    if (!runs.length) continue;
    const issues = known.filter(issue => keyOf(issue.body).startsWith(`${path}::`));
    await sweepWorkflow(ctx, { path, runs, issues });
  }
}

async function sweep({ github, core, config, owner, now = new Date() }) {
  const repos = (await github.paginate('GET /installation/repositories', { per_page: 100 }))
    .filter(repo => repo.owner?.login === owner && !repo.archived && !repo.disabled)
    .filter(repo => !(config.skipRepos || []).includes(repo.name))
    .sort((a, b) => a.name.localeCompare(b.name));
  redactLogs(github, repos.filter(repo => repo.private).map(repo => repo.name));
  const report = { opened: [], reopened: [], updated: [], closed: [], errors: [] };
  const shared = { github, core, owner, config, now, report, labelCache: new Set() };
  for (const repo of repos) {
    const label = repo.private ? PRIVATE_LABEL : repo.name;
    const ctx = {
      ...shared, repo: repo.name, defaultBranch: repo.default_branch, isPrivate: Boolean(repo.private), label,
      commentCache: new Map(), workflowNames: new Map(), jobCache: new Map(), timedOutJobs: new Map(),
    };
    try {
      await sweepRepo(ctx);
    } catch (error) {
      const detail = repo.private ? `HTTP ${error.status || 'error'}` : `${error.status || ''} ${error.message}`.trim();
      report.errors.push(`${label}: ${detail}`);
      core.warning(`scheduled-failure sweep of ${label} failed: ${detail}`);
    }
  }
  core.info(`swept ${repos.length} repositories: ${JSON.stringify(report)}`);
  if (report.errors.length === repos.length && repos.length) throw new Error('every repository sweep failed');
  return report;
}

module.exports = { sweep, ownerFor, keyOf, markerFor, LABEL };
