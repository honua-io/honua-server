# ADR-0089: One operation definition feeds the route, MCP tool, approval, audit and undo

## Status
Proposed (2026-11-15). Design note for honua-server#7856, from the 15 November architecture audit.
Counts are from trunk `c06ce1031a`. Builds on
[ADR-0056](0056-mcp-redesign-unified-governed-surface.md) (one governed MCP surface),
[ADR-0058](0058-unified-capability-registry-single-source-of-truth.md) (one capability registry as
the single source of truth) and [ADR-0062](0062-graduated-ops-autonomy-policy.md) (graduated
autonomy). Related: honua-server#7852 (an agent's change is a proposal unless approved for agents).

## Context
An administrative change can reach the server three ways: a REST call, an MCP tool, or a typed
operation submitted to the operation dispatcher. Each is defined separately, and the rules that keep
agents safe are declared again on each.

What exists on trunk:

- **REST.** `docs/developer/api-specs/admin-api.json` lists 429 admin REST operations; 219 are
  mutating (POST, PUT, PATCH, DELETE). The routes are Minimal API `Map*` calls, one file per feature.
  Admin routes run their handlers directly; the dispatcher is reached through the separate operations
  API (`/api/v1/operations`).
- **Operations.** Five descriptor providers (`AdminApiOperationCatalog`, `AdminAccessOperationCatalog`,
  `AdminConnectImportOperationCatalog`, `ServerOperationDescriptorProvider`,
  `StagedImportOperationDescriptorProvider`) register about 135 descriptors; the exact total depends
  on legacy compatibility descriptors added at runtime. 47 of the 219 mutating REST operations have
  an equivalent descriptor, so the same change can also be submitted as an operation. A descriptor
  records side effect, blast radius and approval model; it has no route, MCP tool name, audit action
  or inverse.
- **MCP.** The roster (`docs/gis/data/mcp-tool-roster.v1.json`) has 66 hand-written tools and 84 tools
  generated from descriptors. Which descriptors become tools is decided by two projection classes
  (`AdminAuditedMcpProjection`, `OperatorJourneyMcpProjection`), an exclusion list in
  `PublishedOperationToolSource` and `AdminMcpOperationExclusions`.
- **Agent safety** is declared in seven separate mechanisms:
  1. `AgentApprovalFilter`, attached by hand to 47 routes (a different set from the 47 above);
  2. `AgentApprovalRule`, which after #7852 makes any state-changing operation a proposal for an
     agent unless explicitly approved for agents;
  3. `OperatorJourneyApproval.IsDirectExecute`, a list of three operation ids;
  4. 44 `OperatorApprovalGate` calls in 10 files: REST endpoints, job services and MCP tools;
  5. 8 `AgentPrincipal.IsAgent` checks in tools and authorization helpers;
  6. the guardrail ladder (`GuardrailTier`, `OperationClass`);
  7. edition guardrail levels over a second descriptor type, `AgentOperationDescriptor`.
- **Audit.** The dispatcher writes `operation_instance` rows with the operation id. REST requests are
  audited by `AuditLogMiddleware`; outside about 20 named routes, a mutating admin route gets a
  generic `admin.{method}` action and no operation id. A change that passes through both is audited
  twice with different shapes.
- **Undo.** There is no general model. Inverses exist only for metadata release scripts, two workflow
  rollbacks, `studio.content.rollback` and deploy recovery compensations; nothing links an operation
  to its inverse.

The result is drift: whether an agent may make a given change depends on which route or tool it
reaches and on whether that route's author added a control. #7852 made the operation pipeline
decide in one place, but most REST changes never enter that pipeline. Coverage of individual routes
is tracked in the private security tracker, not here.

## Decision

1. **Every administrative change is an operation.** Each mutating admin capability has exactly one
   operation definition: id, title, input and output schema, side effect, blast radius, approval
   model, audit action, and inverse (or an explicit "no inverse" with a reason). The definition lives
   next to the feature that executes it and is registered in the operation catalog, the single
   registry from ADR-0058. `AgentOperationDescriptor` is folded into it, so there is one descriptor
   type.

2. **Routes, tools and documents are derived, not declared.** The REST route for a mutating admin
   operation is mapped from its definition (method, path, binding) and executes through the operation
   dispatcher. Every MCP tool that changes state executes a named operation. Tools are generated from
   definitions by default; a hand-written tool is kept only where it adds guidance or output shaping
   the definition cannot carry, and it still names its operation. OpenAPI entries, the MCP roster and
   the REST-to-operation mapping file are generated from the catalog.

3. **One approval decision.** The dispatcher's policy decision point is the only place that decides
   whether a change runs, needs one human approval, or is refused, using the definition and the
   caller. `AgentApprovalRule` is that decision for agents: its "approved for agents" list becomes a
   field on the definition, and `OperatorJourneyApproval.IsDirectExecute` becomes the same field.
   `AgentApprovalFilter`, the `OperatorApprovalGate` calls on derived routes and the ad hoc `IsAgent`
   checks are removed once their callers execute through the dispatcher. The guardrail ladder and
   edition levels become inputs to that one decision, configured so that a human caller's outcome is
   unchanged; tests compare human outcomes before and after each move.

4. **One audit record.** The dispatcher writes the audit record for every change, with the operation
   id, the human or agent actor, the decision and the outcome. `AuditLogMiddleware` skips routes that
   execute through the dispatcher and keeps authentication, read and non-admin events, so each change
   is audited once.

5. **Undo is part of the definition.** An operation that can be reversed names its inverse operation
   and how to build the inverse request from the recorded result. The approval and audit records
   carry it, so Console and agents can offer "undo" without per-feature code. Operations without an
   inverse say so, and that is shown before approval.

6. **The catalog is the inventory, and CI holds it.** Architecture tests fail when a descriptor lacks
   an audit action or an inverse decision, when an MCP tool changes state without naming an
   operation, and when a mutating admin route is mapped outside the catalog. The catalog walk added
   with #7852 fails if an agent could run any state-changing operation without approval.

## Migration
Each step lands on its own and leaves trunk working. No control is removed before its replacement
executes the same calls.

0. **Interim agent control on REST.** One filter on the admin route group gives an agent caller a
   proposal (where the route has an operation) or a refusal with Console guidance (where it does not)
   on every mutating admin route that is not yet derived. Routes that today accept an agent and replay
   a server-minted approval keep working. This closes the gap in one change instead of waiting for
   every family.
1. **Inventory.** Generate the list of mutating admin routes that are not derived from a definition
   (219 at the start) and commit it. A test fails if a route is added to the list; the list may only
   shrink. This stands in for the "mapped outside the catalog" test until step 3 finishes.
2. **Definition fields.** Add audit action, inverse (or reason for none) and "approved for agents" to
   the descriptor, fill them for the existing descriptors, and move `IsDirectExecute` and the
   `AgentApprovalRule` list onto them. The missing-audit-action and missing-inverse tests become hard
   gates here.
3. **Routes by family.** For each feature family (access; connections and import; layers and
   publishing; services; the operate family; Studio), add definitions for its remaining routes and
   map those routes from them through the dispatcher. In the same change remove the family's
   `AgentApprovalFilter` uses and the `OperatorApprovalGate` calls on those routes, and drop the
   routes from the inventory. Gate calls in job services and MCP tools stay until their callers
   execute through the dispatcher. When the inventory is empty, the "mapped outside the catalog" test
   becomes a hard gate and the interim filter from step 0 is removed.
4. **Tools.** Generate the administrative MCP tools from definitions; keep a hand-written tool only
   under the rule in Decision 2. Fold `AgentOperationDescriptor` and the edition levels into the
   descriptor. Regenerate the roster.
5. **Undo surface.** Show inverses in Console Approvals and the MCP proposal result, and remove the
   generic `admin.{method}` audit fallback.

## Consequences
- What an agent may do becomes a property of the catalog that tests can list and walk, instead of a
  property of whichever route or tool it reaches.
- Adding an administrative change means writing one definition; the route, tool, policy, audit and
  generated documents follow. Once the step 3 test is a hard gate, a mutating route without a
  definition cannot merge.
- REST behaviour for agents tightens from step 0: a change that ran directly for an agent key becomes
  a proposal or a refusal. Human callers' outcomes are held unchanged by the comparison tests.
- The dispatcher is on the path of every admin change, so its latency and availability matter more.
  Read routes stay outside it.
- The migration touches most admin feature folders. Moving one family at a time keeps each change
  reviewable and leaves the other families untouched while it is in progress.
