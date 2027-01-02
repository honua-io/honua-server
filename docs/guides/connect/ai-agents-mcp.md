---
type: guide
title: "Connect AI agents to Honua over MCP"
description: "Point any MCP-capable agent (Claude Code, Claude Desktop, or your own client) at Honua's built-in MCP endpoint to plan, validate, dry-run, and execute geoprocessing work with the same authorization rules as every other protocol."
resource: "honua://capability/ai.mcp-discovery"
resources:
  - "honua://capability/ai.agent-operations"
  - "honua://capability/ai.approval-workflows"
  - "honua://capability/operations.proposals"
---
# Connect AI agents to Honua over MCP

Honua's agent endpoint is `POST /mcp`: JSON-RPC 2.0 over Streamable HTTP. It supports per-request protocol revision `2026-07-28` and legacy initialize sessions on `2025-06-18` or `2025-03-26`. Any MCP-capable agent connects to it and gets the same tools, the same authorization checks, and the same approval rules as every other protocol. An agent can discover the catalog, query features, plan and run geoprocessing, observe operational health, publish hosted maps, and *propose* control-plane changes. It never approves its own proposals, and no feature-edit tool is ever advertised.

Which tool calls an agent may make is an edition boundary: reading is Community, changing anything is Pro, and organisational approval policy is Enterprise. See [What an agent can do in each edition](agent-capabilities-and-editions.md).

**Prerequisites:** a running server ([quickstart](../../get-started/quickstart.md))
and an authenticated identity for tool calls ([authentication](../secure/authentication.md)).
An empty server is enough to connect an agent and configure services and layers.
A [published layer](../publish/publish-layers.md) is needed when the requested task
queries data. Before the server exists, an installation agent uses the authorized
host's deployment tools; it connects to MCP after startup. Start with the
[GIS workflow-language guide](../workflows/use-workflow-language.md) for the full
setup, administration, operations, and realtime-map journeys. A coding agent
that also runs shell commands on the install host should follow
[Work with AI coding agents](working-with-ai-agents.md), which the Compose
package ships as `AGENTS.md`.

The handshake methods (`initialize`, `tools/list`, `resources/list`, `resources/templates/list`) are open. Anonymous `tools/list` requests return an empty tools array with the selected view's metadata; the explicit `full` export requires authentication. With `Mcp:RequireAuthForDiscovery=true`, the default of a server in Production mode, the handshake methods need sign-in too. The AWS Launch Stack sets this from its `Mcp` parameter: `On`, the default, leaves the handshake open, and `SignInForDiscovery` closes it. Authenticate before discovering tools. `tools/call` and `resources/read` require an authenticated principal plus the matching operator grant. Obtain a scoped API key from your Honua administrator and send it in `X-API-Key`, or obtain an OAuth access token from the configured identity provider and send it in `Authorization: Bearer`. When both are present, the bearer token is evaluated first.

Layer references also require tenant-visible publications and shared resource access for the requested operation. Entity resolution and grounding rank only readable publications and omit services without readable publications or service metadata access. A layer-specific grant preserves the layer candidate while service candidates require service metadata access. `honua_render_map` checks every requested layer before invoking the renderer; layer-specific style operations use the same checked resolver. Rendering checks query access, catalog and layer discovery check metadata access, and applying a style preset checks administrative resource access in addition to its operation authorization.

## Protocol compatibility

Modern clients can call `server/discover` without initializing a session. Each request supplies its protocol version and client capabilities in `params._meta` under the keys `io.modelcontextprotocol/protocolVersion` and `io.modelcontextprotocol/clientCapabilities` (unqualified `protocolVersion` or `clientCapabilities` keys are rejected with `-32602`), with the matching `MCP-Protocol-Version` and `Mcp-Method` HTTP headers. Tool calls, resource reads and prompt retrieval also mirror the tool name, resource URI or prompt name in `Mcp-Name`. Discovery lists the revisions accepted through this per-request model; the initialize result describes the legacy revision selected for that session.

Modern requests ignore protocol session and event-replay headers. They return complete result envelopes, except a tool that needs more input (see [Clarification and approval in the client](#clarification-and-approval-in-the-client)). Catalog/resource responses include private caching hints with a zero freshness lifetime. Legacy clients retain initialize, sessions, batching and the optional server notification stream.

Every `/mcp` request that carries an `Origin` header, on any protocol revision, must come from the origin of the configured `Public:BaseUrl` (`PUBLIC_BASE_URL`) or from an origin the server's CORS policy allows; others get 403 before authentication. Pages served from the public origin, such as the Console and Studio, need no CORS entry; the configured value decides, not the request's `Host` header, and its scheme, host and port must match the page's exactly (an `http://` base URL does not cover a page served over HTTPS). Clients that send no `Origin` (command-line agents, server-side proxies) are unaffected. `POST /mcp` must declare `Content-Type: application/json` (parameters such as `charset` are allowed); after authentication, any other media type gets 415 with a JSON-RPC invalid-request error and the request is not processed.

With OIDC replay protection enabled, a validated OIDC bearer token is reusable across modern requests on `/mcp`. Its registration binds the exact validated token. Use separate access tokens for modern MCP, legacy MCP sessions and ordinary HTTP: reuse across those surfaces returns 401. Legacy bearer tokens remain bound to their issued session, and ordinary HTTP tokens remain reusable on that API. Token expiry, audience, scopes, tenant and operator grants are checked for every request.

Replay registrations retain their original expiration through the token's expiry plus configured clock skew. The configured retention maximum can refuse longer-lived tokens; see [bearer replay retention](../secure/authentication.md#bearer-replay-retention) for settings and shared-store behavior.

Modern governed proposal calls retain the existing session-bound evidence requirement. Real-client interoperability and Skills extension conformance require their own verification. Use the file installation route for operating skills where available.

### Clarification and approval in the client

Modern requests support Multi Round-Trip Requests (MRTR, SEP-2322). Instead of a complete result, a tool may return `resultType: "input_required"` with `inputRequests` and an opaque `requestState`. The client asks the person, then repeats the same `tools/call` with `inputResponses` and the unchanged `requestState`. Any instance can answer the retry: the state is signed with the same key as stateless session ids, bound to the caller, the tool and its arguments, and expires. A changed, expired or foreign `requestState`, or `inputResponses` without one, is refused with `-32602` and data code `invalid_request_state`. The tool does not run.

- **Clarification.** When the request's `clientCapabilities` declare `elicitation` (form mode), `honua_ground_candidates` and `honua_clarify_intent` ask their questions as a form under the key `clarify`. Accepting continues the same intent with every answer given so far. Declining returns the usual `clarification` envelope. Multi-select questions still use the envelope.
- **Approval.** When the request declares `elicitation.url` and the server has `Mcp:ApprovalConsoleUrl`, a change that needs approval files its proposal as before and asks the client to open that proposal in Console under the key `approve`. The person approves there with their own sign-in. On the retry the server reads the proposal back and reports it: still awaiting approval, running, completed, rejected or failed. It does not ask again; follow a pending proposal as before. Accepting the request in the client only opens the page. It never counts as approval, and the retry never runs the change.

Clients that declare neither mode, and legacy sessions, get the same results as before.

**Approval status names.** A change waiting for a person's approval is `AwaitingApproval` on proposals, deploy operations and publication status. Operation handles report the same state as `RequiresApproval` (with `requiresApproval: true`), and status filters such as `honua_deploy_operations` accept either name. Package review lists the requirement as `requires_approval`. An MCP call refused because it needs approval returns `failed_precondition` with `approvalRequired: true`, plus `proposalId` and `resourceUri` when a proposal was filed; REST problem details use the code `approval_required`.

## API-key proposals

The published MCP tool `honua_admin_api_key_revoke` submits a proposal through the canonical operation runtime. An allowed policy decision creates a durable pending proposal with separate operation-instance, proposal and audit identities; the key remains active until approved execution. Policy denials and dry-run-first requirements still refuse execution. These proposal submissions reject `dryRun: true`. Folder mutations use the same proposal-only runtime. Operator-gated tools without a proposal adapter retain their approval-required refusal.

One authorized human resolves the sealed proposal through the [interactive Console approval flow](../secure/authentication.md#human-operation-approval). The requester may be that human; an API key or MCP bearer cannot approve. Replay checks current original-requester authority and uses that original principal, with a single execution claim. A client tool-consent callback does not constitute server approval.

API-key creation and rotation are excluded from the MCP catalog because they produce one-time secret material. Create or rotate keys through the authenticated administrative API, outside any agent session. Keep the one-time key in its protected secret channel and out of model context and transcripts; do not ask an agent to call an API-key creation or rotation tool.

Clients may send one printable `Idempotency-Key` header of up to 128 characters on proposal calls. The runtime binds it to the authenticated principal, tenant, proposal mode and request fingerprint. An identical retry returns the existing proposal; changed input cannot reuse that key. Proposal calls bypass the published response cache. Missing durable proposal, audit or secret-aware runtime support fails closed. This source behavior does not establish installed qualification.

Without a key, an agent that files the same change again while its first request is still open gets that request back, with the same `proposalId`, and the answer says that it was already filed. Once the request has ended, the same change files a new one.

## Folder management

The `folders` view exposes `honua_list_folders`, `honua_create_folder`,
`honua_update_folder`, `honua_delete_folder` and `honua_move_service`. Mutations
submit canonical proposals; review and approve them in Console. Supply the
catalog ETag from the Folder listing as `If-Match`. Moving a Service uses its
logical name and an explicit `folderId`; null selects Root. The optional
namespace follows the resolved tenant and is preserved during approval replay.

Use `honua_admin_services_list` with `folderId` to discover Services in a Folder,
or `folderId: "root"` for Root. Its existing paging and service-access checks
apply. Published-service metadata reports Folder ID/name, public name and display
title while keeping its logical service ID and resource URI stable.
`honua_publish_service` accepts the same Folder selection: omit it to preserve
membership or supply null for Root. Its optional `publicName` is the immutable
public Service leaf name, independent of the logical name and display title.

## Connect a client

**Claude Code.** For an admin agent, add the `configure` workflow view to the server URL in the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "honua": {
      "type": "http",
      "url": "http://localhost:8080/mcp?view=configure",
      "headers": { "X-API-Key": "${HONUA_API_KEY}" }
    }
  }
}
```

The `configure` view exposes the administrative connection, import, publishing, access-policy and styling
tools; the bounded end-to-end setup path uses the `setup` view (see [workflow views](#workflow-views-bounded-discovery)). A stock client needs no JSON-RPC `_meta`: keep `?view=configure`
on the URL, or send `X-Honua-Workflow-View: configure` on each request. Use your
deployment's port; in the packaged quickstart, admin work goes to the serving instance at
`http://localhost:18080/mcp?view=configure`. The management endpoint on port 18082 is a separate
instance for release status, upgrades and rollback; use it with `?view=operate`. View selection changes discovery only;
every tool call still requires its usual authorization.

### Sign in on the AWS Launch Stack

MCP is enabled on a default [AWS Launch Stack](../deploy/cloud-deployments.md#launch-stack-aws)
install; there is no switch to turn on. The endpoint is `/mcp` on the stack's public address.
An agent signs in with an API key: an administrator creates it in Console under
**Settings** > **API keys**, choosing the permissions below, and puts it in the agent's
`X-API-Key` header. The key is shown once; keep it in the agent's secret store, out of
prompts and transcripts.

To register a database connection over MCP, store the password in Secrets Manager under the
stack output `ConnectionSecretPrefix` (`honua/<installation-id>/connections/`); the agent passes
`aws:secretsmanager:` followed by the secret's full name as `secretReference`. The server refuses
any other reference before filing a proposal; register that connection in the Console instead.

**Agent API key.** Create it in Console as above, or in the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/api-keys` with this body:

```json
{
  "name": "honua-local-agent",
  "kind": "agent",
  "permissions": ["agent", "admin:read", "admin:write", "read:*"],
  "expiresAt": null
}
```

`"kind": "agent"` makes it an agent key, which always carries the `agent` grant (the server adds the grant when it is missing); the key's `kind` is shown when keys are listed. The `agent` grant marks the key as an agent credential (see [Agent changes need one human approval](#agent-changes-need-one-human-approval)). `admin:read` and `admin:write` cover the administrative tools; `read:*` grants data reads (`honua_list_layers`, `honua_query_features`, `honua_render_map`, catalog grounding) across every service. Name the data authority explicitly: a key without a full-admin grant is scope-governed, and `admin:read` alone cannot read any layer — resource access then requires a matching `read:` grant and is otherwise denied, so `tools/call honua_list_layers` returns an empty list. For a read-only agent use `["agent", "admin:read", "read:*"]`: it reads the administrative tools, the capability and entity discovery tools, grounding and the catalog resources, and it cannot change anything. A key with only `read:` grants (beside `agent`) can use the same discovery tools and catalog resources, but not the administrative tools. Both keys find only the layers and services that their `read:` grants cover, and grounding suggests no processes to them. To confine data reads, replace `read:*` with `read:{service}`, `read:{service}/*` or `read:{service}/{layer}` grants. Access policies, field masks and row-level filters still apply. See the [grant grammar](../../reference/admin-api/users-roles-licensing.md#grant-grammar).

### Agent changes need one human approval

Give an agent its own key with the `agent` grant, never the bootstrap admin password or a full-admin key. Every call on `/mcp` is treated as an agent call whatever key it carries, and so is any request made with an `agent`-grant key or with [a credential that was recently used on `/mcp`](#a-key-used-on-mcp-counts-as-an-agent-everywhere). For an agent caller:

- An access-policy change, a change to a published layer's metadata, a staged dataset import or a publish (`honua_admin_services_access_policy_set`, `honua_admin_services_layer_metadata_set`, `honua_op_dataset_stage_import`, `honua_admin_layer_publish`, `honua_publish_service`, or the same operations through `POST /api/v1/operations/{operationId}/submit`) does not execute. It files a proposal and returns `status: "RequiresApproval"` with its `proposalId`. A person approves it in Console **Approvals**; see [approve an agent-proposed change](../secure/approve-agent-changes.md).
- Running a plan, cancelling a job, ingesting a dataset or a job artifact, and publishing a job result (`honua_execute_plan`, `honua_cancel_job`, `honua_ingest_dataset`, `honua_ingest_job_artifact`, `honua_publish_result`) also file a proposal instead of running, and return `status: "AwaitingApproval"` with a `proposalId` and the next step. Read `honua://proposals/{proposalId}`: once a person approves, the call runs once with exactly the arguments the agent sent, and the proposal's `executionOperationId` (the `jobId` for a plan) or `resourceIds` (the imported table or published layer) carry the outcome. `Rejected`, `Expired` or `Failed` means nothing ran.
- The administrator exemption from approval does not apply, even when the key also carries `admin` or `admin:write`. A direct admin REST call to change an access policy or a layer's metadata, or to publish a layer, is refused with `type: "urn:honua:approval-required"`, and the message says how to submit the change for approval.
- Any other change made by calling a REST route directly that is under `/api/v1/admin` or `/api/v1/console`, or that requires administrator authority (`POST`, `PUT`, `PATCH` or `DELETE`), is refused the same way, with policy `operator.agent.admin-route`. Make the change through `POST /api/v1/operations/{operationId}/submit` or the matching MCP tool, which runs it or files a proposal as the operation policy decides; if no operation covers the change, ask a person. Reads are not affected. The exceptions are routes that apply their own agent rule, such as creating a Console content item the agent owns and keeps personal and editing that item (editing content someone else owns, or content that others can see or that is shared by tier, link or embed, is refused with policy `operator.agent.content-visibility` and made by a person; an agent matches as owner only by its key id or subject), and routes that change nothing, such as connection tests, validation and preview calls, source discovery and scans, and the permission check `POST /api/v1/console/actions/check`. Deleting a Console content item, commenting on a shared map, running a published workflow, and writes that require administrator authority outside the admin API (SensorThings writes, field collection sync, spec apply, OGC style changes, temporal rollback, enrichment dataset changes) are made by a person.
- A hosted map publication (`honua_publish_map`) an agent requests is a proposal too, even when the caller is an administrator.
- Enabling or disabling a layer directly over admin REST is refused for an agent (`operator.agent.layer-state`); use `honua_admin_layer_set_enabled` (in the `metadata` view and `full` catalog) or `POST /api/v1/operations/admin.layer.set-enabled/submit`, which files a proposal for one human approval in Console **Approvals**.
- Changing role definitions or permissions (`POST`/`PUT`/`DELETE /api/v1/admin/roles*`, `PUT /api/v1/admin/roles/{id}/permissions`) or OAuth scopes (`PUT`/`DELETE /api/v1/admin/oauth-scopes*`) directly over admin REST is refused for an agent (`operator.agent.access-grants`). Through MCP (`honua_admin_role_permissions_set` in the `access` view; `honua_admin_role_create`, `honua_admin_role_update`, `honua_admin_role_delete`, `honua_admin_oauth_scope_define`, and `honua_admin_oauth_scope_delete` in the `full` catalog) or `POST /api/v1/operations/{operationId}/submit`, those changes file a proposal for one human approval in Console **Approvals**.
- Some changes remain refused for an agent and must be made by a person in Console: refreshing a layer directly over admin REST (`operator.agent.layer-state`; no refresh tool is projected onto MCP), OAuth client registration (`POST /api/v1/admin/oauth-clients`, excluded from MCP and refused even from a proposal an agent made), and publishing, republishing or rolling back Console content publications or changing their sharing.
- The key cannot create, rotate or revoke API keys directly. A key created from a proposal the agent made is an agent key even after a person approves it (`"kind": "standard"` is refused), and the agent cannot rotate a standard key, so it cannot obtain an API key without the `agent` grant.
- An agent that uses a person's token, the bootstrap admin password or a standard key only against the REST API, and never on `/mcp`, looks like that person, and none of these rules apply. Give an agent only an agent key.

This rule is built in and applies whether or not `Operations:Policy` is enabled and whatever the `OperatorApproval` settings are; operator policy rules cannot remove it.

**Claude Desktop** and other desktop clients connect directly to `POST /mcp` when they support remote Streamable HTTP MCP servers with custom headers or OAuth 2.1. Honua does not ship a dedicated stdio proxy package; a stdio-only client needs a generic Streamable-HTTP-to-stdio bridge to reach `POST /mcp`.

**Other clients using legacy MCP HTTP** connect through initialize sessions: send credentials as the `X-API-Key` header (or your deployment's bearer token) on every request. The initialize handshake is the standard one:

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "initialize",
  "params": {
    "protocolVersion": "2025-03-26",
    "capabilities": {},
    "clientInfo": { "name": "honua-docs", "version": "1" }
  }
}
```

#### A key used on `/mcp` counts as an agent everywhere

After a standard key, the bootstrap admin password or a person's token is used on `/mcp`, the server also treats REST requests with that same credential as an agent's:

- It lasts one hour after the last `/mcp` call for a key or the password. For a sign-in token it lasts until the token expires, 24 hours at most.
- A direct admin change with that credential is refused with `urn:honua:approval-required`. The same change sent through `POST /api/v1/operations/{operationId}/submit` is held as a proposal for a person to approve when the agent rules above ask for it. Reads are not affected.
- Feature and attachment edits with that credential are refused too, including edits from a desktop client that signs in with the same key.
- A person signed in to Console in the browser is not affected.

This does not replace an agent key. Give the agent its own agent key, and use a different key for your own scripts. If your script is refused after you used its key on `/mcp`, give the script a new key that is never used there.

### Verify

The [quickstart](../../get-started/quickstart.md) publishes the server on
`http://localhost:18080` (`HONUA_HTTP_PORT`). The handshake is open, but an
anonymous `tools/list` returns an empty array, so this check sends an API key.
Set `HONUA_API_KEY` to the key your agent uses, then use the published MCP
Python client to initialize the session and list tools:

```bash
python3 -m pip install 'mcp==2.1.1'
```

```bash
python3 - <<'PY'
import asyncio
import os

from mcp import ClientSessionGroup
from mcp.client.session_group import StreamableHttpParameters

async def discover():
    server = StreamableHttpParameters(
        url="http://localhost:18080/mcp",
        headers={"X-API-Key": os.environ["HONUA_API_KEY"]},
    )
    async with ClientSessionGroup() as group:
        session = await group.connect_to_server(server)
        listed = await session.list_tools()
        names = [tool.name for tool in listed.tools]
    if not any(name.startswith("honua_") for name in names):
        raise SystemExit(names)
    print("\n".join(names))

asyncio.run(discover())
PY
```

The script prints the `honua_*` tools in the server's default workflow view (11 discovery and plan/job tools on a quickstart) and exits non-zero when none is listed, which is what a missing or unknown key produces. Each tool carries a JSON Schema input definition. Which ones appear depends on the deployment profile (see [Which tools and resources appear](#which-tools-and-resources-appear-capability-gating)), so treat `tools/list` as the authoritative inventory rather than counting the families below. From your agent, "list the Honua tools and validate an empty plan" should return a structured violation list (for example `EMPTY_PLAN_ID`), not an error.

Each tool descriptor also carries MCP behavior `annotations` (`title`, `readOnlyHint` and `destructiveHint`; tools that change state add `idempotentHint`, and the geocoding and routing tools add `openWorldHint`) and an `outputSchema` describing the tool's `structuredContent` result, so schema-driven clients can reason about safety and validate responses.

Most successful tool results return their data twice: as `structuredContent` and as the same serialized JSON in a `text` content block, so clients that pass only `content` to the model still see the full result. For results at or above 1,024 characters, tools that provide a summary send it as one line after the opening notice and before the JSON. Two cases leave the full data only in `structuredContent`:

- `honua_query_features` stays summary-only in `content` to save tokens and keep the full 112 KiB page budget for `structuredContent`; its text block tells the model how many features matched and that the features or count are in `structuredContent.features` or `structuredContent.count`.
- Any other result whose serialized JSON exceeds the 64 KiB inline text cap omits the duplicate JSON text block and sends only its summary (or `"Result payload exceeds inline text cap; read structuredContent."`).

Tool results, including failed ones, carry stored and external data, so the server marks them as untrusted. The first `text` block is a notice with an opening marker, the last is a closing marker, and the data sits in the blocks between them. Both markers carry a random boundary that is new for every result, and `_meta` repeats it with `"dataTrust": "untrusted_external_data"`. Resource reads use the same layout in `contents`, so the data starts at the second item. Errors and job progress messages carry `dataTrust` in their `data`. When a resource read or another request fails with a JSON-RPC error other than a sign-in or permission refusal, its `message` is written by the server and the reason the failure gave is in `data.detail`. Form elicitations whose options come from the catalog carry `dataTrust` in their `_meta`. Read `structuredContent` when your client parses results.

### Review what an agent read

Each tool call and resource read by an authenticated caller writes one record to the audit feed. A platform administrator reads them at `GET /api/v1/admin/observability/audit?resourceType=mcp`, narrowed with `actor=<actor>` to one key or user (`actorAgent` matches calls made with an `agent`-grant key) and with `action=mcp.tool.call` or `action=mcp.resource.read`. A record names the tool or the resource URI without its query, the outcome (`Success`, `Failure` or `Denied`) and, for a tool call, the service, layer, job, style or item identifiers it was given, never query text or results. Refused calls also keep their existing authorization records. Records follow the audit feed's retention.

## What the tools do

### Plan, validate, and run geoprocessing

Start with the safe ones; everything in the planning family is read-only:

- `honua_ground_candidates` / `honua_clarify_intent` — turn a natural-language goal into a drafted intent with candidate datasets and processes.
- Plan steps — the server performs no model inference of its own, so compiling an intent into plan steps is your client agent's job: hand-author them from `honua://catalog/processes` and confirm with `honua_validate_plan`.
- `honua_validate_plan` — static validation: returns `isExecutable`, `requiresApproval`, violations, and warnings.
- `honua_dry_run_plan` — estimates duration, artifacts, and side effects without executing.

Once a plan validates:

- `honua_execute_plan` — files a proposal to run the plan (supports an `idempotencyKey`); nothing runs until one person approves it in Console. Read `honua://proposals/{proposalId}` until `Succeeded` to get `executionOperationId` (the `jobId`), then poll `honua://jobs/{jobId}`.
- `honua_list_jobs` — poll the submitted `jobId` to `Succeeded`, `Failed`, or `Cancelled`; follow `nextCursor` when present. Submission alone does not establish completion.
- `honua_get_job_results` — retrieve the terminal result package by `jobId`, including typed artifact references. Check the artifact content before reporting a successful analysis. Both tools are available in default discovery.
- `honua_cancel_job` — files a proposal to cancel a job by `jobId`; nothing is cancelled until one person approves it in Console. Read `honua://proposals/{proposalId}` until it is resolved, then `honua://jobs/{jobId}`.
- With `Mcp:ServerInitiatedStreamEnabled=true`, a session holding `GET /mcp` also receives job status as `notifications/message` (level `info`, or `error` for a failed job; logger `honua.jobs`, `data` with `jobId`, `uri`, `status`, `phase`, `progress` and `total`) after `honua_execute_plan` returns. These are not `notifications/progress`: the job outlives the tool call, so there is no request progress token to match. Send `logging/setLevel` with `notice` or higher to receive only failures, or `critical` or higher to stop them. With the shared session store (the system database) the level holds on every server instance; with stateless session tokens or in-memory sessions it holds only on the instance that received it.
- `honua_diagnose_job` — read-only diagnosis of a job you can read: `observed` facts (status, timestamps, heartbeat, structured failure, release identity, artifacts) kept apart from `inferred` explanations (canonical phase, liveness verdict, failure classification, recovery, retry disposition), with `evidence.missing` and `evidence.truncated` listed. A returned diagnosis is never proof the job succeeded; read `observed.status`.
- `honua_job_evidence` — the bounded evidence behind a diagnosis: sanitized steps, the most recent events (`events`, maximum 500) and artifact availability, with no inferred layer. Both tools read the same projection as `GET /api/v1/admin/jobs/{jobId}/diagnostics`; see [Diagnose a remote geoprocessing job](../query-analyze/gp-job-diagnostics.md).

A worked example that runs one buffer through OGC API Processes, MCP, and the JavaScript SDK is in [Geoprocessing with AI](../query-analyze/geoprocessing-with-ai.md).

### Read results through resources

`resources/read` serves:

- `honua://catalog/processes` — the process catalog the planner can draw from.
- `honua://jobs/{jobId}` — live job status, phase, and percent complete.
- `honua://jobs/{jobId}/results` — the result package for a terminal job.
- `honua://jobs/{jobId}/report` — a structured analysis report for the same job.
- `honua://workspaces/{workspaceId}` — workspace lifecycle for job outputs.
- `honua://styles/{styleId}` — one style with every available stylesheet encoding inline, the document `honua_get_style` refers to. It needs the same access as that tool and leaves out the same withheld fields.
- The exact rendered-artifact URI returned by `honua_render_map` — normally `/temp/{fileId}`, or the configured temporary-file base URL. The stable discovery alias `honua://temporary-files/{fileId}` addresses the same artifact. Reads preserve the temporary store's owner and expiry checks and return the original bytes as a base64 `blob` with their MIME type.

Postgres-backed deployments also advertise the durable promotion catalog: `honua://published-services` and `honua://deployments` (plus their item resources). Storeless or non-Postgres hosts omit these resources unless they register canonical durable stores. The published-services resource also reads ordinary table publications from the persisted metadata catalog. Use the exact URI returned by the publishing tool or completed operation status. A service can remain readable as metadata while stopped; check `serving` before treating it as available for requests. Catalog reads retain tenant and service/layer access checks.

> `honua://capability/<key>` is **not** one of these. It is an Open Knowledge Format document identity used by the published docs bundle, not an MCP resource; a `resources/read` on one returns `not_found`. Resolve it by opening the matching page under `okf/capabilities/` instead.

### Observe operations and propose changes

Read-only ops tools give an agent the same operational posture a human sees in Console:

- `honua_ops_health` and `honua://ops/health` — current operational posture.
- `honua_ops_findings` and `honua://ops/findings` — deterministic findings and recommended actions where real executors exist.
- `honua_alert_events` — Preview customer GIS alert events and ops notifications. Customer alerting requires explicit opt-in for 2026.1. An ops notification carries its title, body, next step, what it is about, and each channel with its delivery status.
- `honua_operate_events` — fused Operate timeline events.
- `honua_ops_events` — stored cloud operations events, such as alarms and deployments, including ones whose finding is closed.
- `honua_supported_operation_kinds` — the live catalog of operation classes that can actually be routed.

Mutating control-plane requests use schema-closed proposal tools: `honua_propose_finding`, `honua_propose_deploy_operation`, `honua_propose_rollback`, and `honua_propose_platform_release_convergence`. `honua_propose_deploy_plan` is a read-only preview of a deploy plan (it files no proposal and accepts only `targetId`, `desiredRevision`, and optional `currentRevision`). The `operate` view lists `honua_propose_finding`, `honua_propose_rollback` and `honua_propose_platform_release_convergence`. `honua_propose_deploy_plan` and `honua_propose_deploy_operation` are in no workflow view: they appear only in the paginated `full` catalog (`{"method":"tools/list","params":{"view":"full"}}`, following `nextCursor` until it is absent), so an agent that selects only named views does not see them. Each proposal returns its id; one person (who may be the requester unless self-approval is turned off) approves it in Console with an interactive sign-in. MCP does not approve its own proposals and does not accept opaque execution payloads. The full observe → diagnose → propose → approve loop is in [Operating Honua](../operate/README.md).

To upgrade the platform, an agent reads `honua_platform_release_status` and `GET /api/v1/admin/deploy/preflight`, then calls `honua_propose_platform_release_convergence` with an optional `targetVersion` (for example `2026.1-rc.3`; `honua-` and `v` prefixes and a `.0` patch are normalized). If the server's declared release differs, the tool returns `outcome: "rejected"` with `code: "platform_release_version_mismatch"`, `declaredVersion`, `servingArtifactReference` and `isCoVersioned` instead of a proposal; a tenant-bound key still gets `platform_admin_required` first. After a human approves in Console (the requester may approve unless self-approval is turned off), `honua_propose_rollback` is the way back. The server never resolves a version to an image: version-to-digest resolution lives in the signed release lock, which the provisioning executor writes into `ControlPlane__PlatformRelease__*`. See [Agent-driven upgrade over MCP](../deploy/upgrade-and-rollback.md#agent-driven-upgrade-over-mcp).

### Stage a job artifact for publication

Import a completed job artifact in two steps, without touching an existing table.

The target schema must be the configured default operational schema, `public`, or a schema listed in `Database:OperationalSchemas`. Preview and proposal preparation refuse metadata and PostgreSQL system schemas even when listed as operational. Proposal preparation checks the current schema configuration again, so an earlier preview cannot retain permission for a removed destination.

Read `honua_get_job_results` for the completed job. Use its `jobId`, `resultPackageId`, and a supported feature artifact's `artifactId` and `referenceSha256` as the source inputs. The matching `honua://jobs/{jobId}/results` resource returns the same artifact metadata and always includes the full `uri`; the tool omits an inline data URI over 2,048 characters unless you pass `includeUri: true`, and reports its counts in `featureSummary`. `referenceSha256` hashes the exact UTF-8 `uri` string, including any escaping; it is distinct from the preview's content checksum. A checksum alone does not make an artifact importable. Choose your own stable `targetId` replay label and reuse it across preview, import and retries.

1. `honua_op_dataset_stage_preview` (`dataset.stage.preview`) is read-only. It reads the artifact with your own job access, checks it is the server's verified result, and returns:
   - `previewFingerprint`;
   - the content SHA-256, feature count, source CRS and target SRID;
   - the server-owned `stagingTable`.

   You cannot name the table. It is derived from your tenant, your identity and the `intentId`, and a request that supplies `table` is refused.
2. `honua_op_dataset_stage_import` (`dataset.stage.import`) takes the same inputs plus `previewFingerprint`. The server previews the artifact again and refuses the call if anything changed since your preview. Each preview persists a unique, tenant- and requester-scoped identity with an `expiresAt` timestamp 30 minutes after preview creation. A proposal seals that original expiry into the request; proposing later or previewing the same source again cannot renew an older identity. Clients cannot supply the binding.

For an agent the import files a proposal and returns `RequiresApproval`. Nothing is imported until a person approves it. On approval, the import:

- runs with the approving person's request;
- stays bound to the requester's tenant and identity;
- creates a new table and never appends to or overwrites one;
- refuses an expired window, changed artifact content, or a different tenant or requester.

Both tools need admin write (import) authority; the approving person needs it too. OAuth-scoped agent tokens cannot call them yet. Within one approved proposal, a retried execution returns the original receipt; after the approval window, preview and propose again. To remove an unpublished staging table, call `honua_op_dataset_stage_discard` (`dataset.stage.discard`, in the `configure` view), which files a proposal for one human approval.

### Apply a catalog style

`honua_apply_style_preset` applies a catalog style to a layer. It requires admin write access in addition to the published-service publish grant, uses the `style.apply-preset` operation, and honors operator approval and `Operations:Policy` rules (see [Operation policy in Production](#operation-policy-in-production)) before changing the layer. An approval-required result has `approvalRequired: true`; when a durable proposal is created, use its returned `proposalId` and resource URI to track approval. Only a completed application returns `applied: true`. Set `dryRun: true` to validate without changing the layer; a completed preview returns `dryRun: true` and `applied: false`. Approval plans pin the service, layer, preset, publication, resource and storage binding; replay refuses a rebound target and requires a new approval request. If the binding commits but metadata reconciliation fails, the result keeps `applied: true` with a `warning`; re-apply the preset to retry.

Every completed result, including a dry run, carries the `style.apply-preset` operation handle in the same shape as `honua_publish_service`: `status`, `operationId`, `operationInstanceId` (also as `handleId`), `correlationId` and `auditId`, with `createdAt`, `updatedAt`, `authorizationOutcome` and `policyOutcome`. Use these to join the style change to its audit record.

### Render the applied style

`honua_render_map` draws each layer with the style currently applied to it: the primary catalog style that `honua_apply_style_preset` (or the OGC API - Styles surface) bound. A layer with no applied catalog style draws with its stored default style. Each entry in the result's `layers` array reports what was drawn:

| `styleRendering` | Meaning |
| --- | --- |
| `applied` | The applied style was drawn; `styleId` names it. |
| `default` | No catalog style is applied; the layer's stored default style was drawn and `styleId` is `null`. |
| `unsupported-style-construct` | The applied style contains constructs the server rasterizer cannot draw. `unsupportedStyleConstructs` lists them. The drawable parts of the style still render, and the stored default style is never substituted. |

The server rasterizes MapLibre `circle`, `line`, `fill` and `symbol` (with `icon-image`) style layers with `filter`, `minzoom`/`maxzoom` and data-driven expressions. It honours these properties:

- `circle`: `circle-radius`, `circle-color`, `circle-opacity`, `circle-stroke-color`, `circle-stroke-opacity` and `circle-stroke-width`.
- `line`: `line-color`, `line-width`, `line-opacity`, `line-dasharray`, and the layout properties `line-cap` and `line-join`.
- `fill`: `fill-color`, `fill-opacity`, `fill-outline-color` and `fill-antialias`.
- `symbol` (with `icon-image`): `icon-color` and `icon-opacity`, and the layout properties `icon-image`, `icon-size` and `icon-rotate`.
- Every type: the layout property `visibility`.

A `circle` or `symbol` (with `icon-image`) draws point geometry, a `line` draws line or polygon outlines, and a `fill` draws polygons. Anything else is reported as an unsupported construct, and `applied` is reported only when every construct was drawn. That includes:

- any other paint or layout property, such as `fill-pattern`, `line-gradient`, `*-translate` or `circle-blur`;
- an unsupported expression operator or interpolation curve in an honoured paint, layout or `filter` expression (including non-`literal` expressions in `line-dasharray`);
- a `fill`, `line` or `circle` style layer with no paint, which the server draws with its own default symbology;
- `symbol` layers without `icon-image` (such as text labels), and other layer types: `heatmap`, `fill-extrusion`, `raster`, `hillshade` and `background`;
- a style layer whose type does not draw the layer's geometry;
- a vector style bound to a raster coverage.

An applied style with no style layers draws nothing for that layer. The caption repeats each layer's style and any unsupported constructs.

`honua_render_map` refuses two kinds of request with `invalid_argument`. One mixes raster coverage layers with vector layers, because the renderer cannot composite them. The other includes two layers that resolve to the same storage layer through different published resources. Render those layers in separate calls.

### Publish hosted maps

The `honua_publish_map` tool publishes hosted map documents directly through the canonical content publication registry (legacy `honua_studio_*` draft tools were superseded in [ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md)). Pass the document as `contentPayload`; it is stored with the immutable version and returned as a string in `contentPayload` by the published route. Without it, only the publication metadata is registered.

- **Agent publication requires one human approval.** Every MCP caller, administrators included, receives `AwaitingApproval` together with proposal and operation identities (`proposalId`, `proposalUri`). A human approves the proposal in Console before the published route activates, and the agent polls the returned `proposalUri` for the final status and active URL. Do not infer activation from the tool call alone.
- **Registry availability.** `honua_publish_map` is advertised across profiles and requires the canonical content publication registry and system database to persist the approval proposal; if either dependency is absent, calls fail with a structured `unavailable` error.

Build custom maps and applications with the Honua SDK skills described in [ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md), then publish hosted map documents with `honua_publish_map` or `POST /api/v1/console/publications`.

### What is never advertised

No feature-edit tool appears in any profile, by design: an agent does not mutate source GIS records through MCP. Editing stays on the human protocol and API workflows described in [Edit features](../edit/edit-features.md).

## Two MCP surfaces

There are two MCP surfaces in the Honua platform, and it is easy to conflate them.

| | **honua-server `/mcp`** | **honua-devops operator agent** |
|---|---|---|
| Transport | HTTP `POST /mcp` (Streamable HTTP), authenticated | MCP stdio (`honua-devops --mcp`) |
| Roster | The data-access, planning, map-publishing and ops-evidence tools on this page, plus a dynamic `honua_op_*` tool per published operation | Operator-intelligence tools that reason over the evidence and plan diagnosis, tuning, upgrades and remediation |
| What it does | Serves geospatial data-access and publishing workflows and reads bounded operational evidence; at most it *proposes* a control-plane action a human approves | Consumes this server's evidence tools and acts on them through its own day-2 loop |
| Licensing | Fair Core (FCL-1.0-ALv2), included in Community | Fair Core (FCL-1.0-ALv2); built from source or run as a container, not installed from a package registry |

The nine ops-evidence tools on this page (`honua_ops_health`, `honua_ops_findings`, `honua_alert_events`, `honua_operate_events`, `honua_ops_events`, `honua_platform_release_status`, `honua_deploy_operations`, `honua_supported_operation_kinds`, `honua_propose_rollback`) are deliberately public: they expose bounded read-only facts and human-gated proposals, not operator reasoning.

## Workflow views (bounded discovery)

The complete catalog is intentionally broad — it exists for parity and as the expert escape hatch — but handing every descriptor to a model in one turn hurts tool-selection reliability. The server therefore publishes **named, server-authored workflow views**: bounded subsets of the *same* canonical catalog, selected by server-owned stage rules.

Discover the published views with `honua_list_capabilities`; each entry carries the view `name`, `title`, `description`, `address`, `revision`, its `tools` and `toolCount`, and the measured `descriptorBytes` / `estimatedTokens`. Clients must not keep their own list of view names or tool names. The `instructions` of the `initialize` result also name each view, what it is for and its address. The address starts with `Public:BaseUrl` when that is set. When a call is answered with an error and the tool is not in the view of the connection, the answer names the view that lists it, unless the caller was refused for access: another view does not help there. The digests of a view are in the `_meta` of its `tools/list` result.

Select a view four ways, highest precedence first:

1. **Per request** — `{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"view":"configure"}}` (or `params._meta["honua.io/workflow-view"]`).
2. **Per session** — send `_meta: {"honua.io/workflow-view": "configure"}` in `initialize.params`; the negotiated name binds to the issued `Mcp-Session-Id` and applies to every later `tools/list` on that session.
3. **Per HTTP request** — use `/mcp?view=configure` or `X-Honua-Workflow-View: configure`. A nonblank query selector takes precedence over the header. These selectors are fallbacks on each request and do not replace session `_meta`.
4. **Per server profile** — set `Mcp:WorkflowViews:DefaultView`. The default is the server-authored `default` view (`default.v3`, 11 discovery and plan/job tools). The quickstart package and repository Compose forward `HONUA_MCP_DEFAULT_VIEW` to this setting; set `HONUA_MCP_DEFAULT_VIEW=configure` in `.env` and recreate the server containers to change their default.

The curated prompts select the view that owns each stage. Hosted map publication uses `setup` or `configure`. Each view is budget-bounded (at most 48 descriptors, 128 KiB of aggregate canonical descriptor JSON, 16 KiB per descriptor), so the whole view arrives in one page with no `nextCursor`.

| View | What an admin selects it for |
|---|---|
| `configure` | Configure and publish (`configure.v7`, 35 tools): dataset inspection, the closed admin roster (server status, API-key reads, connection/table/service/folder discovery, connection create and test, object and URL import, unpublished imported-table delete, layer publish and access policy), job status and results, inline/job-artifact/staged ingest (`honua_op_dataset_stage_preview`, `honua_op_dataset_stage_import`, `honua_op_dataset_stage_discard`), publish (`honua_publish_service`, `honua_publish_result`, `honua_publish_map`), layer reads, style and render. |
| `exports` | Export a Layer as files (`exports.v1`, 5 tools): `honua_list_layers`, then `honua_admin_exports_list`, `honua_admin_exports_get`, `honua_admin_exports_create` and `honua_admin_exports_delete`. An export or unpublish files a proposal for human approval. |
| `metadata` | Service and layer metadata (`metadata.v2`, 18 tools): layer, service, settings and connection-layer discovery reads, then descriptions, discovery metadata, field aliases and schema, display, popup, time info edits, and enabling or disabling a layer (`honua_admin_layer_set_enabled`). An agent's edits file a proposal for human approval. |
| `access` | API keys, roles, users and effective permissions (`access.v1`, 15 tools), then service access policy, role permissions (`honua_admin_role_permissions_set`), user roles, key restrictions and key revocation. An agent's changes file a proposal for human approval; listing grants no authority. |
| `folders` | Folder and Service discovery (`folders.v1`, 6 tools): `honua_list_folders`, `honua_admin_services_list`, `honua_create_folder`, `honua_update_folder`, `honua_delete_folder` and `honua_move_service`. Select `configure` for publishing and access policy. |
| `operate` | Operations (`operate.v5`, 18 tools): health, findings, events, alerts, platform-release status, deploy operations, supported operation kinds, job investigation (`honua_list_jobs`, `honua_diagnose_job`, `honua_job_evidence`, `honua_cancel_job`), import inspection (`honua_list_imports`, `honua_get_import_report`), waiting approvals (`honua_list_proposals`), `honua_propose_finding`, and upgrade/rollback proposals (`honua_propose_platform_release_convergence`, `honua_propose_rollback`). |
| `analyze` | Grounding and analysis (`analyze.v3`, 13 tools): grounding, geocoding, STAC search (`honua_search_stac`), layer reads, and plan/process/job tools (`honua_validate_plan`, `honua_dry_run_plan`, `honua_execute_plan`, `honua_start_process`, `honua_list_jobs`, `honua_get_job_results`, `honua_cancel_job`). A published-layer buffer is process `analytics.buffer-aggregate` (`layerId`). `geometry.buffer` accepts one WKB and does not read a published layer. |
| `setup` | The bounded terminal path (`setup.v9`, 20 tools): readiness, read-only connection and table discovery, inline ingest and completed job-artifact ingest, publish (`honua_publish_service`, `honua_publish_result`, and `honua_publish_map` with human approval), verify, style and render, and bounded GP. |
| `default` | The 11-tool discovery and plan/job surface (`default.v3`). It does not contain the admin roster. |

Required-input descriptions identify caller-supplied values or their producer tools. Input-validation refusals include source guidance in both JSON channels; missing fields and invalid types also carry field paths.

The `configure` inspection stage exposes import formats and limits, file and URL previews, and connection-table validation through the canonical admin operations. These tools require admin authorization and do not import or edit feature data. For `honua_admin_import_preview`, supply base64-encoded `file` content and `fileName` with its format extension. URL preview requires `sourceUrl`. Table validation requires a connection `id` from `honua_admin_connections_list` and `schema` / `table` from `honua_admin_connection_tables_list`.

The configure view includes `honua_admin_connections_test` for a registered
Connection, `honua_admin_api_key_effective_permissions` to inspect effective
API-key access, and `honua_admin_import_upload_url` to import from a URL. Discover
the installed schemas before calling them; workflow metadata grants no authority.

Use storage layer IDs from `honua_admin_connection_layers_list` with `honua_admin_layer_set_enabled`. Query and render tools use the service-local `serviceLayerIndex` from `honua_list_layers`, paired with that row's `serviceId`. Pass the selected `serviceName` to the connection-layer read; omission selects `default`.

For `honua_render_map`, put the discovered pair inside `layers`. For example,
if discovery selected `city-data` at index zero, these arguments render that
layer over an illustrative extent in EPSG:4326:

```json
{
  "layers": [{ "serviceId": "city-data", "serviceLayerIndex": 0 }],
  "bbox": [-123, 37, -122, 38],
  "bboxSrid": 4326
}
```

Replace the example pair and extent with the selected layer and the requested area.

Layer display and spatial configuration tools are discoverable through the authenticated `full` catalog as
`honua_admin_layer_display_get`, `honua_admin_layer_display_set`,
`honua_admin_layer_spatial_get`, and `honua_admin_layer_spatial_set`.
3D extrusion and symbology use `honua_admin_layer_extrusion_get` and `honua_admin_layer_extrusion_set`;
lifecycle and operational state use `honua_admin_layer_status_get` and `honua_admin_layer_status_set`.
Use the storage layer ID from connection-layer discovery. Read the current configuration
before proposing a change. Set calls preserve omitted fields and require human approval;
clear flags explicitly remove stored CRS, extrusion or symbology metadata. These tools use the canonical
Admin API validation. They do not yet offer revision-bound dry-run previews or guarded undo.

A view is **discovery, not authority**:

- Selecting one can only *narrow* what `tools/list` returns. Membership grants nothing, caches no prior allow decision, and never widens a principal's reach.
- Every `tools/call` is independently reauthenticated and reauthorized against the current actor, tenant, roles/grants, OAuth scope, and policy — whether or not the tool was discovered through a view.
- To discover the complete paginated catalog, authenticate and pass the reserved name `full`, which overrides a session or profile default. The narrowed response advertises this escape hatch in its own `_meta.fullCatalogView`.
- `honua_list_capabilities` returns at most 12 tools and 12 resources by default. Follow `nextToolCursor` and `nextResourceCursor`; `fullExport: true` is admin-only.
- `resources/read` returns at most 64,000 characters by default. A caller may explicitly request `maxChars` up to the hard ceiling of 1,000,000.
- Members carry the **exact** canonical description, annotations, and input/output schemas the full catalog serves; nothing is truncated or re-described.

Membership is derived from the live catalog, so an eligible server operation that appears (or disappears) at runtime joins or leaves the view with no client or SDK source-list edit. Runtime-published members are appended after the static ones so a mid-conversation `notifications/tools/list_changed` refresh does not re-sort the `tools` array and invalidate a host's prompt cache.

## The canonical tool roster

The server publishes its `/mcp` tool roster as a generated file, [`docs/gis/data/mcp-tool-roster.v1.json`](../../gis/data/mcp-tool-roster.v1.json) (schema: [`mcp-tool-roster.v1.schema.json`](../../gis/data/mcp-tool-roster.v1.schema.json)). It lists:

- `static`: the hand-authored `honua_*` tools.
- `projectedAdmin`: the `honua_admin_*` tools that the default composition publishes. These are the audited Admin projection plus the closed operator roster, minus the audited secret and browser-session exclusions.
- `requiresDurableControlPlane`: the projected Admin tools that register only when a durable operation-proposal store is configured.
- `views`: the members of the `default`, `setup`, `configure`, `exports`, `folders`, `metadata`, `access`, `operate` and `analyze` workflow views.
- `retired`: tool names the server no longer advertises, such as `honua_propose_operation`.

`serverSha` records the commit the roster was last regenerated from. To regenerate the file, run `bash scripts/ci/generate-mcp-tool-roster.sh`. The nightly generated-files job also regenerates it. `McpToolRosterDriftTests` fails when the committed file no longer matches the composed server.

The roster is for build-time parity gates, not for runtime discovery. A running agent still discovers tools with `tools/list` and `honua_list_capabilities`. Downstream catalogs gate on the roster at their pinned server commit instead of keeping their own lists. These include sdk-js MCP certification (`roster-parity`), honua-release `e2e/drivers/mcp/expected-tools.json`, and the geospatial-mcp `index.json` reference tool names. A consumer that names a `retired` tool, or a tool missing from the roster, is stale.

## Pagination

The list methods (`tools/list`, `resources/list`, `resources/templates/list`, `prompts/list`) are paginated per MCP 2025-03-26: when more entries remain the result carries an opaque `nextCursor`; pass it back as `params.cursor` to fetch the next page. A single-page result omits `nextCursor`. Treat cursors as opaque and echo them verbatim; an invalid or expired cursor returns JSON-RPC `-32602` invalid-params. Large `resources/read` documents (job results, catalogs) are chunked the same way — concatenate, page by page, the `text` of the items whose `_meta.dataTrust` is `untrusted_external_data` to rebuild the full document; the notice items around them share the `uri` and are not part of it. `nextCursor` points at the next chunk.

Binary artifact reads are atomic: the response contains `blob`, not `text`, and has no `nextCursor`. `maxChars` counts base64 characters and uses the same default and hard ceiling as text reads. If the image exceeds the requested budget, retry with the suggested `maxChars` up to 1,000,000, or render a smaller image. Binary reads reject pagination cursors. Only the canonical temporary-file alias and artifact URIs under the configured temporary-file base are supported; arbitrary URLs and filesystem paths are not fetched.

## OAuth 2.1 bearer tokens and scope mapping

`/mcp` is an OAuth 2.1 resource server: it accepts `Authorization: Bearer` tokens validated against your configured OIDC authorities (Entra, Keycloak, Okta, Auth0, Google, or a generic provider), and can advertise the authorization server through RFC 9728 protected-resource metadata at `/.well-known/oauth-protected-resource/mcp`. It does so only for the providers you list in `Oidc:McpAuthorizationProviders` (`azuread`, `google`, `okta`, `auth0`, or `oidc` for the generic provider; `/mcp` does not accept tokens of a provider added in Console), for example `Oidc__McpAuthorizationProviders__0=oidc`. List a provider once it issues `honua.mcp.*` scopes; with none listed, that address returns 404, `/mcp` sends no OAuth challenge, and agents connect with an API key. Honua is never the authorization server — your IdP mints the tokens; Honua only validates and consumes them.

Authorization is a two-layer intersection. The per-tool **operator grant** model remains the authority for *what a principal may do*. A bearer token's **scopes** then narrow that: a scope can only ever restrict what the principal's grants already permit — it can never widen them. So the effective authority of a bearer caller is `grants ∩ scopes`.

**This applies only to OAuth bearer tokens.** X-API-Key callers, interactive sessions, and the dev-auth bypass are not scope-governed and are unaffected.

### Scope taxonomy

Scopes are defined at operation granularity across every operator resource type (catalog, workspace, process, package, deployment, job, published service). Mint a token whose `scope` claim (space-delimited, per RFC 9068; `scp` is also read) lists the scopes the agent needs:

| Scope | Authorizes |
|---|---|
| `honua.mcp.full` | Every operation — the token is bounded only by its grants (no narrowing). Use for a full-authority agent. |
| `honua.mcp.discover` | Catalog/capability discovery (`Discover`). |
| `honua.mcp.read` | Read resource state and results (`Read`; implies `Discover`). |
| `honua.mcp.create` | Create new resources or artifacts (`Create`). |
| `honua.mcp.execute` | Execute built-in analytic tools and jobs (`Execute`). |
| `honua.mcp.execute.mutating` | Mutating built-in geoprocessing (`ExecuteMutatingProcess`; implies `Execute`). |
| `honua.mcp.execute.customcode` | Operator-supplied custom-code geoprocessing (`ExecuteCustomCode`; implies `Execute`). |
| `honua.mcp.promote` | Promote workspace artifacts (`Promote`). |
| `honua.mcp.publish` | Publish/deploy packages (`Publish`). |

The full vocabulary is advertised in the RFC 9728 metadata's `scopes_supported`.

**Fail-closed default.** A bearer token that presents **no recognized `honua.mcp.*` scope** authorizes nothing — every tool call returns `insufficient_scope` — even when its principal's grants (or `admin` role) would allow the operation. This is deliberate: least-privilege delegation is the reason to issue an agent an OAuth token rather than a shared API key. To restore full grant-bounded authority explicitly, include `honua.mcp.full`.

**Least-privilege example.** Issue an ops-monitoring agent a token scoped `honua.mcp.discover honua.mcp.read`: it can browse the catalog and read job results and ops-evidence, but a `tools/call` that submits a geoprocessing plan is denied with `insufficient_scope` — without ever touching the principal's grants.

**Job tools need an agent API key.** `honua_cancel_job`, `honua_ingest_job_artifact` and `honua_publish_result` act on a job. After a person approves the agent's proposal, Honua checks again that the agent still reads that job, from the grants stored with its API key. A bearer token's grants are not stored, so these tools refuse a bearer-token agent with `failed_precondition` when it proposes, before anyone is asked to approve. Sign the agent in with an agent API key to use them.

## Operation policy in Production

Every typed operation an agent runs, including `honua_apply_style_preset` and the published `honua_admin_*` operation tools, passes through the `Operations:Policy` decision point. Before any other rule, a built-in agent rule requires one human approval for an agent's `admin.services.access-policy.set`, `admin.layer.publish` and `service.publish` ([details](#agent-changes-need-one-human-approval)); it applies on every install, with the policy enabled or not. A Production install ships a fail-closed policy (`Enabled=true`, `DefaultDecision=Deny`) and appends two built-in rules after any rules you configure:

- callers with the `admin` role (the bootstrap admin, and API keys with `admin`, `*`, `admin:*`, `admin:write`, or `admin:manage` grants) execute directly, with reason `built-in: full administrators execute directly`;
- callers with the `scoped-admin-key` role (API keys with narrower administrative grants such as `admin:read` or `admin:approve`) execute directly, with reason `built-in: administrative keys execute directly`.

So a non-agent automation key with `admin:write` can publish without any operator-authored rule (an agent's publish still waits for a person), while a `write:*` layer write key or an ordinary scoped key is denied with `No policy rule matched this caller; Production denies by default.` The policy decision does not widen a key's authority: the operation surface still checks the key's grants against each operation's side effect, so an `admin:read` key cannot run a mutating operation. Your own rules are evaluated first, so you can still deny administrators or require approval for them, and `Operations:Policy:BuiltInProductionRules=false` removes the built-ins for a pure fail-closed policy. See [Operation policy](../../reference/configuration/environment-variables.md#operation-policy) for the settings and an example rule.

## Harden the MCP endpoint (production)

`Mcp:RequireAuthForDiscovery=true` (the production default) refuses anonymous `initialize`, `tools/list` and other discovery calls with `401`. When `Oidc:McpAuthorizationProviders` names a configured provider, the protected-resource metadata at `/.well-known/oauth-protected-resource/mcp` still answers anonymously, because a client reads it to learn where to sign in. Otherwise the route is not served, and agents sign in with an API key.

`POST /mcp` issues a session id on `initialize` (returned on the `Mcp-Session-Id` header) and validates it on every later request. The defaults below bound host memory and bind each session to the caller so a public, anonymous-capable endpoint cannot be abused. Options live under the `Mcp` configuration section.

| Setting | Default | Purpose |
|---|---|---|
| `Mcp:ServerInitiatedStreamEnabled` | `false` | Offer the optional server-initiated `GET /mcp` SSE stream (job status / `*/list_changed`). Off by default: `GET /mcp` returns `405 Method Not Allowed` + `Allow: POST, DELETE` per the Streamable-HTTP spec, so spec-compliant SDK clients skip the stream instead of hanging it at a buffering ingress. `initialize` advertises `tools.listChanged`, `resources.listChanged` and `logging` only when this is on, because that is the only channel that can deliver the notification. `honua_execute_plan` starts its job-store status poll only when this is on, for the same reason. |
| `Mcp:SessionIdleTimeout` | `00:30:00` | Sliding idle TTL. Every request (or an opened GET stream) on a session refreshes the window; an untouched session expires and is swept. Expired ids return `404`, so clients re-initialize cleanly. |
| `Mcp:MaxSessions` | `10000` | Maximum concurrently tracked sessions. Bounds memory on a public endpoint. |
| `Mcp:MaxAnonymousSessions` | `1000` | Maximum concurrently tracked anonymous sessions, counted inside `Mcp:MaxSessions`. An anonymous `initialize` only ever evicts another anonymous session. An authenticated `initialize` evicts anonymous sessions when the global table is full, and never another principal's session. |
| `Mcp:MaxSessionsPerPrincipal` | `32` | Maximum sessions one authenticated principal may hold. The session binding already includes the effective tenant. At this quota the eviction policy drops that principal's own least-recently-used session, or `RejectNew` refuses only that principal. A value at or above `Mcp:MaxSessions` is clamped to one below the global cap. |
| `Mcp:MaxBatchSize` | `50` | Maximum elements in one JSON-RPC batch. A longer batch is answered with a single `invalid_request` error (`id: null`) and none of its elements runs. |
| `Mcp:MaxRequestBodyBytes` | `10485760` | Maximum `POST /mcp` body size (10 MiB). A larger body is refused with `413 Payload Too Large` before it is parsed. |
| `Mcp:SessionEvictionPolicy` | `EvictLeastRecentlyUsed` | What to do when a principal is at `Mcp:MaxSessionsPerPrincipal`, or the anonymous pool or global table is full: evict the least-recently-used session that principal is allowed to displace (its own, or an anonymous session), or `RejectNew` (refuse `initialize` with a retryable `unavailable` error and leave every session untouched). |
| `Mcp:StatelessSessionFallback` | `true` in Development, `false` elsewhere | Development convenience only. Serve a `POST /mcp` that presents a well-formed `Mcp-Session-Id` no instance holds as if it were session-less instead of `404`. Off outside Development because it silently drops what the client negotiated at `initialize`. An explicit setting overrides the environment default. Malformed ids always `404`. |

**Sessions across replicas.** A session is everything the client negotiated at `initialize`: its workflow view (`_meta["honua.io/workflow-view"]`, for example `setup`), its elicitation capability, and the principal it is bound to. The invariant is: a session negotiated on any instance is honoured by every instance, or refused with `404`, never silently downgraded.

- **System database** (the PostgreSQL database every node shares): each session record is also written to the `mcp_sessions` table, with `Mcp:SessionIdleTimeout` as its idle life. Every accepted request on any instance slides that life; the row is rewritten at most once a minute. An instance that receives an id it has not seen reads the record from the table, so `tools/list` returns the same view whichever replica serves the request. `DELETE /mcp` on any instance ends the session on all of them: the record is removed, and an instance holding an open `GET /mcp` stream or running a request for the session ends it on its next poll, within a second. A `notifications/cancelled` sent to any instance stops the request on the instance running it within the same second. If the record cannot be removed, `DELETE` answers `503` rather than `204`. Each instance keeps an in-memory copy as a read-through cache. `Mcp:MaxSessions`, `Mcp:MaxAnonymousSessions`, and `Mcp:MaxSessionsPerPrincipal` bound that per-instance cache. A capacity eviction drops only a local copy the admission is allowed to displace (the same principal, or an anonymous session) and leaves the shared record in place until its idle life ends; another principal's session is not dropped. If the database is briefly unreachable, an instance keeps serving the sessions it already holds and answers any other id with `404`.
- **No system database, single instance**: sessions live only in the memory of the instance that ran `initialize`. That is correct for one ECS task or one container.
- **No system database, several instances** (AWS Lambda, Azure Functions, Cloud Run, or `Deployment:Mode=MultiNode`): sessions are stateless. The `Mcp-Session-Id` issued at `initialize` is a signed token (`hs1.` prefix) that carries the negotiated workflow view, the elicitation capability, a keyed hash of the bound principal, and the time it was minted. Every instance derives the same HMAC key from `Mcp:SessionSigningKey`, or, when that is unset, from `ConnectionStrings:DefaultConnection`, which every instance already shares. So `tools/list` on any execution environment answers the view negotiated on another, with no shared memory. An id that fails the signature, belongs to another principal, or is past its lifetime is refused as before (`404`, or the principal-mismatch error). A stateless session cannot slide an idle window or be revoked across instances, so it ends `Mcp:StatelessSessionLifetime` (default 8 hours) after `initialize`, and `DELETE /mcp` answers `405 Method Not Allowed`, which the spec defines as "this server does not let clients terminate sessions". MCP SDK clients treat that as a completed close. The id grants no authority on its own: every request is authenticated and every `tools/call` is authorized again.
- **AWS Lambda**: concurrent requests from one client are spread across separate execution environments, so a Lambda deployment is always multi-instance. With a system database, sessions are shared. Without one, they are stateless as described above.

Set `Mcp:SessionMode` to `InMemory` or `Stateless` to override the automatic choice; a system database always wins. The `initialize` result reports which mode answered in `_meta["honua.io/session-mode"]`: `shared`, `stateless`, or `in-memory`. A multi-instance host with no system database and no signing secret keeps in-memory sessions and logs a warning at startup, because another instance will then answer its session ids with `404`.

**Stateless session fallback (development only).** With `Mcp:StatelessSessionFallback=true`, a `POST` bearing a well-formed id that no instance holds, including one terminated with `DELETE /mcp` or idle-expired, is served as if it carried no session. Authentication and authorization are unchanged, because every `POST` is checked on its own. The request gets the default view with no elicitation, and the response carries no `Mcp-Session-Id`. The fallback is on by default only in the Development environment, where it lets a hand-written client keep working after a server restart. Do not enable it in production: it hides lost sessions instead of letting the client re-initialize.

**Server-initiated streaming.** Leave `Mcp:ServerInitiatedStreamEnabled=false` behind any ingress that buffers responses — notably serverless gateways (CloudFront → API Gateway HTTP API → Lambda), where the SDK's standalone GET stream would hang at the origin. Enable it only behind ingress that can hold a streaming response open (nginx with `proxy_buffering off`, an ALB, or a direct connection). Regardless of this flag, a `GET /mcp` stream's teardown never invalidates the session — session lifetime is bounded only by `DELETE /mcp` or the idle TTL.

**Principal binding.** A session is bound at `initialize` to the authenticated principal (or to anonymous where the endpoint allows anonymous access). The binding includes the auth scheme and principal identifier, so a bearer principal and an API-key principal cannot silently share the same `Mcp-Session-Id`. A later request that presents the id under a *different* identity is rejected with a structured `permission_denied` / `requiresReauthentication` error, so a leaked `Mcp-Session-Id` cannot be ridden by another caller.

### Rate limiting

Rate limiting stays at the edge by default (nginx/ALB/WAF). Requests with an invalid MCP bearer or API key get 401 and are always throttled per source IP (`RateLimiting:Throttles:InvalidCredentialPerMinute`). The optional general limiter (`RateLimiting:General:Enabled`, off by default) partitions correctly for MCP: by tenant, then the authenticated principal (user/API key), falling back to source IP for anonymous traffic. Opt-in config for the MCP surface:

```jsonc
{
  "RateLimiting": {
    "General": {
      "Enabled": true,
      "GlobalRequestsPerMinute": 600   // per principal / per IP, per node; tune to your load
    }
  }
}
```

Do **not** attempt to partition the limiter by `Mcp-Session-Id`: a hostile client mints a fresh session per request, so a per-session bucket would be trivially bypassable. The principal/IP partition plus the `Mcp:MaxSessions` and `Mcp:MaxSessionsPerPrincipal` caps and idle TTL are the memory- and abuse-control mechanisms for `initialize` bursts; the edge limiter remains the first line of defense.

## Deployment profiles and the resulting surface

The MCP surface is the same set of tools and resources everywhere; one configuration switch changes how progress is delivered. Pick the profile that matches your ingress:

| Profile | Key config | Progress delivery | Notes |
|---|---|---|---|
| **Baseline serverless** (recommended default) | `Mcp:ServerInitiatedStreamEnabled=false` | Poll `honua://jobs/{jobId}` for job state (no server push); `GET /mcp` → `405` | Works behind buffering ingress (CloudFront → API Gateway HTTP API → Lambda); the SDK skips the optional standalone stream. |
| **Streaming-capable** | `Mcp:ServerInitiatedStreamEnabled=true` behind non-buffering ingress | Server-initiated `GET /mcp` SSE pushes job status + `*/list_changed` | Enable only behind nginx (`proxy_buffering off`), an ALB, or a direct connection — never a buffering serverless gateway. |

Both profiles change only *how* the surface behaves, not *which* tools and resources it advertises. The read-only pre-flight tools (`honua_validate_plan`, `honua_dry_run_plan`) report the same execution reality in every profile — including that a job runs a single process, so multi-step or sync-only plans are flagged rather than silently under-executed.

### Which tools and resources appear (capability gating)

A second, independent axis *does* change the advertised roster: several tools and resources are gated on the host having composed the canonical service that backs them, so `tools/list` / `resources/list` never advertise a capability that could only fail at invocation time. The single-node Postgres server profile wires all of the rows below except where a switch is noted; minimal or serverless-function compositions may omit the data provider, the promotion stores, or a geocode/route provider. Ask the running server what it actually exposes with `honua_list_capabilities` — the table is the pre-connection map, that tool is the runtime source of truth.

| Surface | Config / composition gate | Default (Postgres server profile) | When absent |
|---|---|---|---|
| Server-push `GET /mcp` SSE stream | `Mcp:ServerInitiatedStreamEnabled=true` | Off — `GET /mcp` → `405`, clients poll `honua://jobs/{jobId}` | Off by default; see the profile table above |
| Published-operation tools (operations toolset projected as `tools/call`) | Audited Admin projection: `Mcp:PublishOperations:AdminProjection` (default `true`). Full operations catalog: `Mcp:PublishOperations:Enabled=true` | The audited projection, including the closed operator roster in `docs/gis/data/operator-journey-mcp-roster.v1.json`, is advertised as `honua_admin_*`. Those roster tools are on the `configure` view, except the export tools, which are on `exports`. The `default` view does not include them, and the full catalog stays off. Connection create publishes with `secretReference` and `secretType` and does not accept a password. Connection update, draft connection test, one-time secret issuance, and browser-session operations stay off MCP | Omitted when both switches are off or the operations toolset is not composed |
| Promotion resources (`honua://published-services/…`, `honua://deployments/…`, promotion index) | Canonical publishing + deployment persistence composed | Advertised (Postgres persistence is wired) | Omitted in compositions without canonical promotion stores |
| Analysis report resource (`honua://jobs/{jobId}/report`) | `Reporting:Enabled=true` | Advertised | Omitted when reporting is disabled |
| Geocode tools (`honua_geocode_address`, `honua_geocode_addresses`) | A geocode provider is composed (the server profile wires the Nominatim provider by default) | Advertised | Omitted when no geocode provider is composed |
| Route tool (`honua_solve_route`) | A routing provider is selected (`Routing:Provider`; `pgrouting` needs Postgres) | Advertised | Omitted when no routing provider is selected |
| Catalog / query / render / style tools (`honua_list_layers`, `honua_query_features`, `honua_describe_layer`, `honua_render_map`, style tools) | Metadata v2 graph — and, for query/render, a feature reader / raster renderer — composed by the data provider | Advertised | Omitted in compositions without a data provider |
| Dataset ingest (`honua_ingest_dataset`) | Import service composed | Advertised | Omitted without an import-capable provider |
| Job-artifact ingest (`honua_ingest_job_artifact`) | Import service composed | Advertised. `kind` must be `server-job-artifact`. `browser-file` and `local-process-artifact` are recognized and refused. Inline bytes, URLs, and filesystem paths are not sources. `honua_publish_result` loads an inline job result into a new server-owned table itself under one human approval | Omitted without an import-capable provider |
| Platform-ops observability + deploy tools (`honua_ops_health`, `honua_ops_findings`, `honua_deploy_operations`, …) | Ops-observability / platform-ops readers composed | Advertised | Omitted in minimal hosts |

To publish data already present in a database, select `configure`, `setup`, or `full` and call
`honua_admin_connections_list`. Its `data` rows contain only `id`, `name`, `provider`,
and `status` (connection health). Pass the selected `id` as `connectionId` to
`honua_admin_connection_tables_list`; its `tables` rows contain `schema`, `table`,
`geometryColumn`, `geometryType` (geometry family), and `estimatedRows`. Geometry
metadata and row estimates can be null. Use the discovered connection, schema, and
table with `honua_admin_layer_publish`. Both discovery tools require the same admin
read permission as their REST equivalents; a non-admin data or ops key cannot use
them. They expose no credentials, secret references, or connection strings.

**The governed `honua_admin_*` tools advertise on every topology, including hosts without a system database.** Advertisement does not depend on whether the durable control plane is composed; execution does. Approval-gated admin operations persist a proposal, and every typed operation persists a durable operation record, in the system database. On a Production host without one a call therefore refuses with a typed capability-unavailable error (`code: "unavailable"`, `retryable: false`, `missingDependency: "system-database"`) instead of creating a proposal; the proposal tools (`honua_propose_*`) return `outcome: "unavailable"`. **`honua_publish_service` and `honua_apply_style_preset` are the exceptions for direct execution:** publishing a service is configuration and applying a style preset is styling, so when `Operations:Policy` allows the caller (an `admin` or `scoped-admin-key` role, such as an `admin:write` key) each one executes without the system database (an MCP publish is an agent change, so it needs a proposal and therefore the system database) and returns the usual handle (`operationId`, `operationInstanceId`, `correlationId`, `auditId`, `status`, `policyOutcome`, `authorizationOutcome`) with `durable: false`, because the operation instance record is kept only in memory and cannot be polled afterwards; the acceptance and completion are still written to the audit log. `honua_render_map` is a read and renders the applied style on the same host. A caller the policy denies gets `status: "Denied"`, and a publish or style preset whose policy decision requires approval still refuses with the typed `system-database` error. The same changes remain available through the admin REST API and Console. Check before calling: the capability manifest (`GET /api/v1/capabilities/manifest`) reports `operations.proposals` with `available: false` and `reasonCode: "dependency-unavailable"` when the proposal store is not composed. On a Development or Test host without a system database, `honua_publish_map` refuses a publication that needs human approval with the same typed error, carrying `capability: "operations.proposals"`. A host without a system database is a serving, configure and style/render topology; see [Durable administration requires the system database](../deploy/docker-compose.md#durable-administration-requires-the-system-database). A configured system database enables `operations.proposals`.

The `honua_validate_plan`, `honua_dry_run_plan`, `honua_execute_plan`, `honua_cancel_job`, `honua_list_jobs`, grounding, and `honua_list_capabilities` tools, plus the job/workspace/process-catalog/feature-catalog resources, are advertised in **every** composition — they depend only on the job runtime and embedded catalogs that are always present.

Layer discovery, layer descriptions, feature pages, and counts use the shared REST resource-access gate, including service/layer policies and per-operation grants. Discovery and schema descriptions require metadata access; feature queries and descriptions that include a row count additionally require query access. Discovery filters inaccessible layers before calculating pagination totals.

## Troubleshoot

- **Empty anonymous `tools/list`, or `unauthenticated` on `tools/call` or `resources/read`** — obtain a scoped API key from your Honua administrator (on the AWS Launch Stack, created in Console under **Settings** > **API keys**) and attach it in `X-API-Key`, or obtain an OAuth access token from your configured identity provider and attach it in `Authorization: Bearer`. When `Oidc:McpAuthorizationProviders` names a configured provider, discover it through `/.well-known/oauth-protected-resource/mcp`, which answers without signing in. See [troubleshooting](../deploy/troubleshooting.md).
- **`permission_denied`** — the identity authenticates but lacks the operator grant for that tool family; grant the relevant operator permission to the calling identity.
- **`insufficient_scope`** — distinct from `permission_denied`: the identity *is* authorized by grant, but the OAuth bearer token's scopes do not cover the operation (or the token carries no recognized `honua.mcp.*` scope, which is fail-closed). Mint a token whose `scope` claim includes the scope for that operation — see [OAuth scopes](#oauth-21-bearer-tokens-and-scope-mapping). Does not apply to X-API-Key callers.
- **HTTP 202 with an empty body** — not an error: MCP notifications (`notifications/*` without an `id`) are acknowledged with 202 by design.
- **`invalid_request` (-32600)** — malformed JSON-RPC envelope; common causes are a missing `id` on a non-notification method or batching the `initialize` call (it must be sent alone).
- **Agent "succeeds" but reports a tool error** — tool failures are returned inside `result` with `isError: true` and a structured `code` (`invalid_argument`, `not_found`, `failed_precondition`, …) per the MCP error contract; read the embedded message.
- **What to do after a refusal** — every refusal from the shared error mapper (`unauthenticated`, `insufficient_scope`, `permission_denied`, `failed_precondition`, `not_found`, `invalid_argument`, `already_exists`, `unavailable`) carries `data.nextAction`: the grant to ask for, the proposal to wait on, the argument to correct or when to retry. `not_found` reads the same whether the id is missing or belongs to another tenant.
- **A `honua_admin_*` or `honua_propose_*` call returns `unavailable` with `missingDependency: "system-database"`** — the host has no durable control plane, so governed proposals cannot be persisted. The tool is still listed by design. Set `ConnectionStrings__DefaultConnection` to the PostgreSQL system database to enable proposals and approvals; the capability manifest's `operations.proposals` entry reports this before any call.
- **A `honua_publish_map` call returns `unavailable`** — the host has not composed the content publication registry or system database; the tool is still listed so clients can discover it, but calls fail with a structured `unavailable` error.

## Next steps

- [Work with AI coding agents](working-with-ai-agents.md)
- [What an agent can do in each edition](agent-capabilities-and-editions.md)
- [ADR-0081: Supersede Studio with SDK Skills](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md)
- [Geoprocessing with AI](../query-analyze/geoprocessing-with-ai.md)
- [Operating Honua](../operate/README.md)
- [Run geoprocessing](../query-analyze/run-geoprocessing.md)
- [Authentication](../secure/authentication.md)
- [MCP answer provenance envelope v1](../../internal/ci/mcp-answer-provenance.md)
