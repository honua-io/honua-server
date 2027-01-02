'use strict';

const { isDeepStrictEqual } = require('node:util');

const PR_GATE_WORKFLOW = '.github/workflows/pr-gate.yml';
// The stable required `PR Gate` context is now the fail-closed aggregator. The
// dispatcher must inspect the build/test job because it owns the admission
// receipt and review wait steps used to authorize attempt 2.
const PR_GATE_JOB = 'PR Gate / Build and tests';
const ADMISSION_RECEIPT_STEP = 'Admission receipt';
const WAIT_FOR_REVIEW_STEP = 'Await exact-head review';
const EXPENSIVE_STEPS = new Set([
  'Free disk space',
  'Setup .NET',
  'Lean gate (build + fast unit/architecture smoke)',
  'Test serving-image boundary detector',
]);

function runAttempt(run) {
  return Number(run.run_attempt ?? run.runAttempt ?? 0);
}

function runHead(run) {
  return run.head_sha ?? run.headSha ?? '';
}

function runPath(run) {
  return run.path ?? '';
}

function runCreatedAt(run) {
  return run.created_at ?? run.createdAt ?? '';
}

function runPullNumbers(run) {
  return (run.pull_requests ?? run.pullRequests ?? [])
    .map(pull => Number(pull.number))
    .filter(Number.isInteger);
}

function uniqueNumbers(values) {
  return [...new Set((values ?? []).map(Number).filter(Number.isInteger))];
}

function selectExactAdmissionRun({ runs, prNumber, head, associatedPullNumbers = [] }) {
  const pr = Number(prNumber);
  const associated = uniqueNumbers(associatedPullNumbers);
  const exactHeadRuns = (runs ?? []).filter(run => {
    if (run.name !== 'PR Gate' || run.event !== 'pull_request') return false;
    return runHead(run) === head && runPath(run) === PR_GATE_WORKFLOW;
  });
  const candidates = exactHeadRuns.filter(run => {

    const pullNumbers = runPullNumbers(run);
    if (pullNumbers.length > 0) return pullNumbers.includes(pr);

    // GitHub omits workflow_run.pull_requests for forks. In that case the
    // caller must independently resolve the commit association, and it must
    // identify exactly this one open PR. Anything ambiguous fails closed.
    return associated.length === 1 && associated[0] === pr;
  });

  if (candidates.length === 0) {
    if (exactHeadRuns.length > 0) {
      return {
        action: 'block',
        reason: 'exact-head PR Gate run has no unique association with this open PR',
      };
    }
    return { action: 'wait', reason: 'no exact-head pull_request PR Gate run is visible yet' };
  }

  const uniqueCandidates = [...new Map(candidates.map(run => [Number(run.id), run])).values()];
  for (const candidate of uniqueCandidates) {
    if (!Number.isInteger(Number(candidate.id)) || Number.isNaN(Date.parse(runCreatedAt(candidate)))) {
      return { action: 'block', reason: 'exact-head PR Gate run identity/timestamp is malformed' };
    }
  }
  uniqueCandidates.sort((left, right) => {
    const timeDifference = Date.parse(runCreatedAt(right)) - Date.parse(runCreatedAt(left));
    return timeDifference || Number(right.id) - Number(left.id);
  });

  // Closing and reopening a PR creates a second run for the unchanged head.
  // The newest canonical run is the current admission subject; older same-head
  // runs are historical evidence and must not strand the PR.
  return { action: 'selected', run: uniqueCandidates[0] };
}

function stepByName(job, name) {
  return (job.steps ?? []).filter(step => step.name === name);
}

function evaluateReviewFirstDispatch({
  mode,
  reviewReady,
  snapshotTruncated = false,
  runs,
  jobs = [],
  prNumber,
  head,
  associatedPullNumbers = [],
}) {
  if (!['observe', 'enforce'].includes(mode)) {
    return { action: 'block', reason: `unsupported review-first mode: ${mode}` };
  }
  if (snapshotTruncated) {
    return { action: 'block', reason: 'review snapshot is truncated' };
  }
  if (!reviewReady) {
    return { action: 'noop', reason: 'exact-head review is not ready' };
  }

  const selection = selectExactAdmissionRun({
    runs, prNumber, head, associatedPullNumbers,
  });
  if (selection.action !== 'selected') return selection;

  const run = selection.run;
  const runId = Number(run.id);
  if (run.status !== 'completed') {
    return { action: 'wait', reason: 'exact-head admission run has not completed', runId };
  }
  if (runAttempt(run) > 1) {
    return { action: 'noop', reason: `verification already reached attempt ${runAttempt(run)}`, runId };
  }
  if (runAttempt(run) !== 1) {
    return { action: 'block', reason: `invalid admission run attempt ${runAttempt(run)}`, runId };
  }

  const gateJobs = jobs.filter(job => job.name === PR_GATE_JOB);
  if (gateJobs.length !== 1) {
    return {
      action: 'block',
      reason: `expected one ${PR_GATE_JOB} job in the latest attempt; found ${gateJobs.length}`,
      runId,
    };
  }
  const job = gateJobs[0];
  const receipts = stepByName(job, ADMISSION_RECEIPT_STEP);
  if (receipts.length !== 1 || receipts[0].conclusion !== 'success') {
    return { action: 'block', reason: 'admission receipt is missing or unsuccessful', runId };
  }

  if (mode === 'observe') {
    return {
      action: 'observe',
      reason: 'exact-head review would release expensive verification in enforce mode',
      runId,
    };
  }

  if (run.conclusion !== 'failure' || job.conclusion !== 'failure') {
    return {
      action: 'block',
      reason: 'enforced admission attempt did not fail closed while awaiting review',
      runId,
    };
  }
  const waitSteps = stepByName(job, WAIT_FOR_REVIEW_STEP);
  if (waitSteps.length !== 1 || waitSteps[0].conclusion !== 'failure') {
    return { action: 'block', reason: 'review wait receipt is missing or unsuccessful', runId };
  }

  for (const step of job.steps ?? []) {
    if (EXPENSIVE_STEPS.has(step.name) && step.conclusion !== 'skipped') {
      return {
        action: 'block',
        reason: `expensive step ran during admission: ${step.name}`,
        runId,
      };
    }
  }

  return {
    action: 'rerun',
    reason: 'exact-head review released the completed admission run',
    runId,
  };
}

const HTTP_INTERNAL_SERVER_ERROR = 500;
const HTTP_BAD_GATEWAY = 502;
const HTTP_SERVICE_UNAVAILABLE = 503;
const HTTP_GATEWAY_TIMEOUT = 504;
const TRANSIENT_HTTP_STATUSES = new Set([
  HTTP_INTERNAL_SERVER_ERROR,
  HTTP_BAD_GATEWAY,
  HTTP_SERVICE_UNAVAILABLE,
  HTTP_GATEWAY_TIMEOUT,
]);
const TRANSIENT_ERROR_CODES = new Set([
  'ECONNRESET',
  'ETIMEDOUT',
  'EAI_AGAIN',
  'ECONNREFUSED',
  'UND_ERR_CONNECT_TIMEOUT',
  'UND_ERR_SOCKET',
]);

function isTransientApiError(error) {
  if (!error || typeof error !== 'object') return false;
  const status = Number(error.status ?? error.response?.status ?? 0);
  if (Number.isFinite(status) && status > 0) return TRANSIENT_HTTP_STATUSES.has(status);
  if (typeof error.code === 'string' && TRANSIENT_ERROR_CODES.has(error.code)) return true;
  return /\b(?:500|502|503|504)\b|bad gateway|service unavailable|gateway timeout/i.test(
    String(error.message ?? ''),
  );
}

async function delayBeforeRetry(delayMs, attempt) {
  if (delayMs > 0) {
    await new Promise(resolve => setTimeout(resolve, delayMs * attempt));
  }
}

async function attemptEvaluation(evaluate, attempt, { maxAttempts, retryDelayMs }) {
  try {
    return { ok: true, value: await evaluate() };
  } catch (error) {
    if (!isTransientApiError(error) || attempt >= maxAttempts) throw error;
    await delayBeforeRetry(retryDelayMs, attempt);
    return { ok: false };
  }
}

async function callWithTransientRetry(evaluate, options = {}) {
  const settings = { maxAttempts: 3, retryDelayMs: 250, ...options };
  for (let attempt = 1; ; attempt += 1) {
    const result = await attemptEvaluation(evaluate, attempt, settings);
    if (result.ok) return result.value;
  }
}

async function stabilizeReviewFirstEvaluation(evaluate, retryOptions) {
  const first = await callWithTransientRetry(evaluate, retryOptions);
  const second = await callWithTransientRetry(evaluate, retryOptions);
  if (!isDeepStrictEqual(first, second)) {
    throw new Error('Review-first review/admission state changed during final joint snapshot.');
  }
  return second;
}

module.exports = {
  ADMISSION_RECEIPT_STEP,
  EXPENSIVE_STEPS,
  PR_GATE_JOB,
  PR_GATE_WORKFLOW,
  WAIT_FOR_REVIEW_STEP,
  evaluateReviewFirstDispatch,
  isTransientApiError,
  selectExactAdmissionRun,
  stabilizeReviewFirstEvaluation,
};
