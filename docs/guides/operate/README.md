---
type: index
title: "Operating Honua"
description: "Honua's day-2 operating model is one loop shared by humans, Console, and MCP agents: observe, diagnose, remediate, learn, and graduate."
---
# Operating Honua

Honua's day-2 operating model is one loop shared by humans, Console, and MCP
agents: observe, diagnose, remediate, learn, and graduate. The server stays the
source of truth for health, findings, proposals, approvals, and execution. Tools
may explain or propose, but the control plane applies only deterministic,
authorized operations. Start with the [protected-update Operate
scenario](scenario.md), then use the [metric inventory](metrics.md) and [evidence
posture contract](evidence-posture.md) to decide whether a successful read is
actually actionable.

The infrastructure control plane provisions the placement;
the server control plane configures resources and owns governed operations.
The terminal client is the model seat, with a separate human approval principal.

## Make a protected change

Review the intended change, the affected service and whether recovery is available,
then have one authorized person approve it (the requester may approve unless `Operations:Approval:AllowSelfApproval` is set to `false`, in which case a second principal must approve). Honua stages and checks a
supported change before activation, observes it for the declared protection
window, and either confirms success or restores and verifies the previous version.
The terminal and optional Console show progress from the same durable server
operation. Git branches, PRs, telemetry queries and Helm/Argo settings belong in
advanced deployment details, not the ordinary approval flow.

The [scenario's progress table](scenario.md#progress-and-protection) explains
**Checking update**, **Updating**, **Confirming service health**, **Update complete**,
**Previous version restored**, and **Needs attention**. Restoration requires
functional recovery evidence; traffic routing or a provider acknowledgement
alone cannot establish it. Show unavailable protection, its expiry and any
required operator action plainly before approval.

Unknown telemetry blocks a new change. During an already-approved protected
operation, its bound policy may require deterministic recovery despite missing
telemetry. That recovery does not authorize another change, broaden scope or
allow the proposer to approve itself. Unsupported changes stop before mutation;
unproven recovery requires attention. Fix-forward remains an explicitly approved
option when appropriate to the failure and schema compatibility.

> **Customer alerting is Preview in 2026.1.** Alert zones, rules, evaluation,
> delivery channels, and their Console Operate views require an explicit
> `alerts.geofence` capability opt-in. The qualification lanes and operational
> evidence described here prove the implementation; they are not a GA claim.

## The loop

The loop starts with a server-computed posture instead of a dashboard-specific
guess:

> Call `GET /api/v1/operate/status`; Console/Operate routes are not exposed by the OpenAPI explorer. Honua Console's **Operate → Health** view shows the operational snapshot from `GET /api/v1/admin/observability/ops-health`.

`GET /api/v1/operate/status` returns one `healthy`, `degraded`, or `unhealthy`
verdict plus rollups for deploys, jobs, alerts, migrations (`available: false` and `classification: "unknown"` when migration planning fails), findings, telemetry
backends, agent usage, an explicitly sourced platform-SLO posture, and a separately named node-local retained-tail
diagnostic. An `ops:read` key can read
this and the read-only observability surfaces without gaining rollback or
proposal authority.

`agentUsage` lists, for this replica and the configured window, the layers
agents use most through MCP tools and the layers and tools whose requests were
refused, split into authorization and capability refusals, with bytes returned.
The same counts are exported as the `honua.mcp.agent.usage.requests` and
`honua.mcp.agent.usage.bytes` metrics without layer labels. Intent hints are
off unless `Mcp:AgentUsage:CaptureAgentIntent` is set for the install; see the
[MCP agent usage settings](../../reference/configuration/environment-variables.md#mcp-agent-usage).

The retained tail is replica-local and counts only server errors (5xx),
including those reported inside an HTTP 200 answer. It is not platform
availability or an error budget, and it cannot satisfy a protected update's
required telemetry. See the [inventory](metrics.md#platform-slo-and-local-diagnostics).

1. Observe: read `GET /api/v1/operate/status`, `GET /api/v1/admin/observability/ops-health`,
   `GET /api/v1/admin/observability/ops-health/history`, and
   `GET /api/v1/admin/observability/events`. MCP clients use
   `honua_ops_health`, `honua_operate_events`, and the `honua://ops/health`
   resource for the same posture.
2. Diagnose: read `GET /api/v1/admin/observability/findings` or call
   `honua_ops_findings`. Findings are deterministic, evaluated on demand, and
   include evidence references. No server-side model call is involved.
3. Remediate: when a finding has a real executor, propose its action with
   `POST /api/v1/admin/observability/findings/{findingId}/propose` or call
   `honua_propose_finding`. The MCP tool creates an approval proposal only;
   the operator REST route follows gateway policy and can directly execute an
   auto-safe action. Keep the model workflow on the proposal-only MCP path.
4. Learn: use the persisted ops-health history and fused operate timeline to
   understand whether the action improved health. This is operational memory,
   not model training.
5. Graduate: promote a repeated, deterministic, low-risk concern up the autonomy
   ladder only after its signal, executor, guardrails, and proof exist.

## The two seats

The Console `/operate` seat is the human seat. It reads the same status,
history, events, alerts, and findings as the REST APIs, and it is where one
person approves proposals with an interactive sign-in (the requester may
approve unless an operator turned self-approval off). A separate approver is
needed only when self-approval is disabled.

The MCP seat is the agent seat. It can observe through read-only tools and
resources, diagnose findings, and propose in-scope control-plane operations. It
does not get a second approval path. If the gateway returns a `proposalId`, the
agent waits for an authorized person to resolve it in Console.

The useful split is:

| Task | Console `/operate` | MCP agent seat |
|---|---|---|
| Read current posture | Status, health, findings, alerts, timeline | `honua_ops_health`, `honua_ops_findings`, `honua_alert_events`, `honua_operate_events` |
| See what happened earlier | `GET /api/v1/admin/observability/ops-events` | `honua_ops_events` |
| Investigate evidence | Drill into the endpoint named by `source` or `evidenceRefs` | Read the same resources and include evidence in the proposal rationale |
| Discover routable fixes | Operator action catalogs | `honua_supported_operation_kinds` (read-only, live executor catalog) |
| Propose a fix | `findings/{id}/propose` and approval inbox actions | `honua_propose_finding` plus the typed deploy/release proposal tools |
| Approve or reject | Human approval inbox | Not allowed |
| Mutate source GIS data | Human protocol/API workflows only | Not exposed; agents never edit source data |

Current MCP status: observability read tools and schema-closed proposal tools are
present. `honua_supported_operation_kinds` reports the actually routable operation
classes without requiring write authority; do not assume unsupported kinds.

### See what happened earlier

A finding closes when its problem ends. To see events after that, list what the server stored with
`GET /api/v1/admin/observability/ops-events`. The [admin API contract](../../developer/api-specs/admin-api.json)
describes its parameters and answer.

The answer is newest first. `kind`, `from` and `to` narrow it, and `nextCursor` fetches the next page. Each
event names its alarm, deployment or resource when it has one, and the finding it led to. Account numbers are left out.

- Events are deleted 30 days after the server received them. The latest event of a condition that is still open is kept.
- `collecting` is `false` when the server has no operations event queue. An empty list then does not mean that nothing happened.

An agent reads the same list with `honua_ops_events`.

## The autonomy ladder

Every concern sits on an explicit rung:

| Rung | Meaning |
|---|---|
| L0 observable | The server reports the signal in status, health, history, metrics, or events. |
| L1 diagnosable | A deterministic finding explains the condition and points at evidence. |
| L2 remediable | The finding can route a real operation through the gateway and approval lane. |
| L3 autonomous | A policy explicitly allows AutoApply under guardrails, audit, lease/singleton execution, and a kill switch. |

The default `Unattended` profile enables the Tier 1 allowlist, which is currently
empty: no shipped actuator has proven automatic compensation. Findings can
propose actions for human approval. L3 additionally requires a deterministic,
idempotent, rate-limited action with automatic compensation, no data or security
effect, bounded cost and scope, durable policy and budget reservation, and the
global kill switch to be off. A saved `AutoApply` policy cannot loosen these
action requirements. Autonomous attempts pass through the operation gateway and
write audit, outcome, notification, and convergence evidence.

Current rung by concern:

| Concern | Current rung | Notes |
|---|---:|---|
| Aggregate operating posture | L0 | `GET /api/v1/operate/status` gives one server verdict and drill-down sources. |
| Ops health history and cluster aggregation | L0 | `GET /api/v1/admin/observability/ops-health/history` stores bounded rollups for reconnect gap-fill and trend views. |
| Alert dispatch dead letters | L2 | The `alert-dispatch-backlog` rule proposes `alerts.redrive_dead_letters` for human approval. Delivered notifications cannot be undone, so redrive is ineligible for Tier 1 even with a saved `AutoApply` policy. |
| Alert channel pause/resume | L2 | Privacy-safe per-channel backlog health identifies a failing channel and offers a scoped `alerts.pause_channel` proposal. Pause remains approval-gated and non-auto-safe because it suppresses delivery; healthy channels continue dispatching. |
| Database bounded-admission pressure | L1 | Pressure read from the admission gate itself is measured against the limit, so no tune is offered; check database capacity and slow queries. A `db.tune_bounded_admission` action lowers one server task's target for 15 minutes, then the configured limit applies again. |
| Deploy stuck in manual intervention | L2 when a prior revision is known | The finding can propose a rollback Deploy operation only when the previous revision is recorded. |
| Platform release runtime divergence | L2 | The finding proposes a Deploy operation to the declared artifact. Compose uses live readback, including targets pinned to that declared artifact; other backends use the recorded revision for unpinned targets. |
| Managed Compose service down or unready | L2 | `managed-compose-service-unhealthy` proposes a bounded `compose.restart_service` for the configured service after one authorized human approves (a second principal is required only when `Operations:Approval:AllowSelfApproval` is set to `false`) and verifies readiness. |
| Platform release config skew | L1 | Explicit config pins cannot be cleared by runtime action; change configuration and redeploy. |
| Key-ring access | L1 | `key-ring-unavailable` reports a failed wrap and unwrap probe against the configured key service. |
| Sign-in provider discovery | L1 | `idp-unreachable` reports an enabled provider whose public HTTPS discovery document cannot be read or has a mismatched issuer. |
| Object storage access | L1 | `object-storage-unreachable` reports, once a minute, that the server cannot list the object storage it writes exports and analysis results to. The next successful probe clears it. |
| Temporary storage | L1 | `temporary-storage-unusable` reports, once a minute, that the server running the check cannot write to the directory in `TMPDIR` or `TemporaryFiles__StorageDirectory`, for example because the disk is full. The next successful check clears it. |
| Repeated sign-in failures | L1 | `repeated-sign-in-failures` raises a Warning when one or more client sources exceed the failed sign-in threshold and enter lockout, and clears once the lockout windows expire. |
| Available Honua release | L1 | `honua-release-available` links to public release notes. Upgrades require human approval. |
| Pending contract migrations | L1 | Contracting is operator-sequenced. It must not be auto-applied. |
| GP queue depth | L1 | The finding points at the scale concern; no safe automatic scale action ships in this slice. |
| Local backend on incompatible substrate | L1 | The finding explains the topology problem; remediation is a deployment decision. |
| Generic serving latency or error-rate SLO breach | L1 | No single safe generic action exists outside a specific deploy operation. |

### Scheduled key-ring, sign-in and release checks

Read `honua_ops_findings` or the MCP resource `honua://ops/findings` to see
these findings. Long-running hosts sample once a minute, with sign-in discovery
cached for five minutes and the public GitHub latest-release feed cached for
24 hours (a failed release-feed read retries sooner). API Lambda hosts also
register the sampler while their execution environment is running.
Event-handler-only Lambda profiles evaluate checks on a findings read. Lambda
caches last only for the lifetime of the execution environment. Each replica keeps its own cache. Before each sign-in probe, it
refreshes persisted provider configuration even when it serves no admin requests.
Provider configuration changes therefore appear in these sampled health findings
within the five-minute interval; request authentication refreshes independently.

Once a minute, each running host with a configured key ring tests whether its wrapping key
can protect and recover a fresh challenge. If `key-ring-unavailable` appears, check the
key service, the retained key and the host identity's permissions. After access returns,
the next successful probe clears the finding.

Sign-in checks send no credentials and accept only public HTTPS destinations,
without redirects, cookies or proxies. Private-address discovery endpoints are
reported as unreachable. A provider failure does not stop public map serving.
Checks use a five-second request budget and a 64 KiB response limit. Restore the
provider or correct its configuration, then allow the five-minute cache to expire.

Alert-sink checks read the attributes of the configured SNS topic or SQS queue
(`sns:GetTopicAttributes`, `sqs:GetQueueAttributes`). A role that may send but not
read them is not reported as a failure. While deliveries succeed, they show that the
sink works; otherwise the check's evidence source is `unavailable`. The
`alert-delivery-degraded` finding follows the deliveries themselves. It opens when the
last attempt failed or at least two attempts failed within the past hour. A retry that
succeeds clears a single failure. Three failures in a row are `Critical` until a
delivery succeeds.

Release checks compare the running assembly version with the public latest
stable release, including numeric `rc.N` ordering. A missing release produces no
notice; a failed release-feed read produces a sanitized `self-check-unavailable`
warning and is retried after five minutes, then 10, 20 and 40 minutes and hourly
after that; a successful retry clears it. Each
failed scheduled check writes a warning log, event ID 9499, naming the check and
the failure class (for example `HTTP 503` or a DNS or connection error) without
the exception message. OIDC discovery probe failures (from both scheduled checks
and admin provider tests) write a warning log, event ID 9500, naming the provider
ID and sanitized failure class without credentials or response bodies. A failed findings store read (workflow operations,
external events) logs one warning (event 7463) naming the source, the read and
its failure class, never the error text; an unchanged failure is logged at most
every five minutes. Review release notes before approving an
upgrade. None of these findings includes an executable recommended action.
They do not by themselves prove inbox or email delivery: that requires deployment
notification wiring and live validation.

Opt a rule into AutoApply only if all of these are true:

- The signal is deterministic and bounded to one concern.
- The recommended action already has a real executor and is proven by tests.
- The action is idempotent or safely retryable.
- Guardrails can only tighten the action tier, never loosen it.
- A kill switch can stop evaluation before another action is submitted.
- Audit records identify the rule, evidence, proposal/action id, actor, and
  result.

Never automate contract or breaking migrations, data deletion, cross-environment
promotion, source-data edits, or any action whose approval gate says it is
data-affecting.

### Configure bounded autonomy

Read the live policy and track record before graduating a rule:

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `GET /api/v1/admin/observability/autonomy/policies/alert-dispatch-backlog`.

The following example keeps dead-letter redrive in `ProposeOnly`. Its bounds
limit future eligible automatic actions; they do not bypass the human approval
required for redrive. Policy updates require admin authorization and are audited.

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `PUT /api/v1/admin/observability/autonomy/policies/alert-dispatch-backlog` with this body:

```json
{
  "mode": "ProposeOnly",
  "maxAutoActionsPerWindow": 2,
  "windowSeconds": 600,
  "maxBlastRadius": 2,
  "reason": "redrive requires human approval"
}
```

Freeze all autonomous evaluation immediately with the global kill switch. This
does not delete the saved rule policies; setting it back to `false` restores
their eligibility after the incident review.

Run `PUT /api/v1/admin/observability/autonomy/settings` with `{"killSwitchEnabled":true,"reason":"incident freeze"}`.

Hosts without the durable control plane fail closed: autonomy is inert and
policy changes are read-only even if configuration asks for AutoApply.

## Rollback taxonomy

Use "rollback" precisely. There are two families.

The public capability keys make the distinction machine-readable:
`ops.findings` is available with the findings endpoint, `ops.autonomy` is
available only with the durable operation store, and `deploy.rollback` is
available only when at least one configured target backend advertises a real
rollback implementation.

The documentation registry groups these runtime capabilities under
[Admin Control Plane](../../okf/capabilities/admin.control-plane.md) and
[observability](../../okf/capabilities/ops.observability.md). An aggregate capability
does not prove rollback for the selected target; inspect that target's backend,
prior revision and protection policy.

| Backend family | `rollbackSupported` | What a rollback request means |
|---|---:|---|
| Kubernetes/ECS GitOps hand-off | `false` | Honua cannot revert the workload. The operation becomes `ManualInterventionRequired`; revert the pinned revision in the GitOps repository and verify it out of band. |
| Argo Rollouts, Lambda alias, and direct cloud adapters that implement revert | `true` when registered/configured | Honua calls the backend rollback operation and records the observed provider outcome. It reports `RolledBack` only after the prior revision is serving, healthy and passes a configured functional query ([completion proof](../deploy/upgrade-and-rollback.md#rollback-completion-proof)). Support remains operation- and prior-revision-dependent. |
| Missing/unregistered backend or no prior revision | unavailable | No automatic rollback is claimed; plan/findings surfaces must direct the operator to manual recovery. |

Platform version rollback moves compute back to a known revision. During a
deploy-API-managed rollout, `POST /api/v1/admin/deploy/operations/{operationId}/rollback`
asks the backend to repoint traffic or aliases when the operation has the
needed prior revision and backend support. Outside an in-flight operation, the
preferred model is forward deploy to a prior image or artifact revision. When a
declared platform release is in use, update the declaration to the prior
serving artifact and call `POST /api/v1/admin/platform-release/converge`; the
converge API creates per-target Deploy operations for divergent server deployments
and defers worker-image convergence to the next GP dispatch.

Service/config rollback uses metadata release history. Metadata-release rollback
is endpoint- or cockpit-driven against an existing metadata release operation
and its rollback plan. The gateway executor for `MetadataRelease` is create-only
by design; it does not invent a new rollback payload for an already-submitted
release operation.

A metadata release stages its change as a separate revision and keeps every
reader on the current revision until the change passes its smoke check. It then
switches over in one step, and only if nobody else published in the meantime.
A concurrent publish is rebased onto, not overwritten. Rolling back removes only
what that release added, keeps later changes to other services, and never
restores or rewrites feature data. The operation reports `RolledBack` only after
the recovered service passes the same checks. Releases that drop or retype
fields, or run a data job that writes anything other than the new optional
fields, are refused before anything changes.

Telemetry-gated deploy backends can trigger rollback during a configured rollout
when their error-rate, latency, or synthetic health-probe gates breach. That is
deploy-safety behavior for a specific operation. It is not a blanket unattended
operate floor. The default story is fix forward through health-gated proposals
unless a rollback path is explicitly approved and available.

## Upgrade safety

The safe upgrade posture is preflight first, additive schema first, and database
restore last.

1. Preflight:

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `GET /api/v1/admin/deploy/preflight?includeDiagnostics=true`.

   Proceed only when coordinated deploy readiness, migration state, database
   compatibility, and platform-release projection are understood.

2. Gate contract migrations on existing databases when you need an explicit
   human step:

   ```bash
   Database__MigrationSafety__ContractApplyPolicy=Gate
   HONUA_APPROVE_CONTRACT_MIGRATIONS=<nonce printed by the migration safety error>
   Database__MigrationSafety__BackupCommand="your-backup-command"
   ```

   Fresh installs still provision fully. Existing databases can require the
   explicit approval flag before reviewed contract-phase scripts run.

3. Single-node compose upgrades are not zero-downtime. The safe flow is:
   preflight, backup, pull the new image, start it with the same environment,
   verify `/healthz/ready`, then keep the previous tag and the verified
   pre-upgrade backup. You can return to the previous release's image without
   that backup when both releases are later than 2026.1-rc.2; any older image
   needs it restored first.

4. Serverless or managed deployments may run migrations out of band with
   `HONUA_SKIP_MIGRATIONS=true`; keep the same preflight and contract-gate
   discipline.

See [Upgrade and rollback](../deploy/upgrade-and-rollback.md) and
[Docker Compose upgrade and rollback](../deploy/docker-compose.md#upgrade--rollback)
for the command-level runbooks.

## When you want Grafana

Grafana is optional depth, not the front door. Operators should be able to see
the live and historical posture through `/operate`, the admin observability
endpoints, and the MCP read tools without installing Prometheus or Grafana.

Use the `docker/monitoring/` bundle or your managed metrics backend when you
need:

- long-retention Prometheus metrics beyond the bounded ops-health rollups;
- dashboarding for SRE teams that already live in Grafana;
- deep trace and log correlation through an OTLP/LGTM stack;
- custom alert routing outside Honua's built-in alert and findings surfaces;
- capacity planning across multiple services or environments.

For a local or single-node bundle, first complete the credential setup in
[Monitor Honua Server](../deploy/monitoring.md#steps): mint an API key with only
the read-only `admin:read` grant, save it in a file readable only by you, and
export `HONUA_METRICS_SCRAPE_KEY_FILE` to that file's absolute path. Export
`HONUA_MONITORING_GRAFANA_PASSWORD` with a password you choose for Grafana.
Both variables are required. Then, from the repository root in the same shell:

```bash
docker compose -f docker/monitoring/compose.yml up -d
```

See [Monitor Honua Server](../deploy/monitoring.md) for metrics, alert rules,
OTLP, and the one-command monitoring bundle.

## Honest limits

The operating model ships: persisted cluster health, realtime fan-out, the Console
Operate views, MCP observability and platform tools, and real operation
executors. Autonomous remediation remains a release gap:

- No current action qualifies for Tier 1. Dead-letter redrive requires human
  approval because delivery cannot be compensated. A future Tier 1 action needs
  proven automatic compensation, convergence, guardrails, and live release-gate
  evidence before the server can claim autonomous recovery for that concern.
- GP queue depth is diagnosable, but the server does not invent a generic scale
  action. Kubernetes HPA and cloud/serverless substrate scaling remain deployment
  concerns; HTTP serving does not claim scale-to-zero.
- Generic latency/error SLO breaches remain findings unless they occur inside a
  deploy operation with a known health-gated rollback path.
- Contract/breaking migrations, destructive changes, source-data edits, and
  cross-environment promotion always retain explicit human governance.
- The bounded built-in history is operational memory, not a TSDB. Use the
  optional OTLP/LGTM integration for long retention and deep correlation.
- Pool saturation, slow queries, tile-cache seeding, warehouse, raster and 3D
  performance, hosted-model operation, EKS and Azure are not prerequisites for
  the bounded protected-update scenario.

## Related docs

- [Monitor Honua Server](../deploy/monitoring.md)
- [Upgrade and rollback](../deploy/upgrade-and-rollback.md)
- [Connect AI agents to Honua over MCP](../connect/ai-agents-mcp.md)
