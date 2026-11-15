# ADR-0089: One operation definition feeds the route, MCP tool, approval, audit and undo

## Status
Proposed (2026-11-15). Design note for honua-server#7856, from the 15 November architecture audit.
Builds on [ADR-0056](0056-mcp-redesign-unified-governed-surface.md) (one governed MCP surface),
[ADR-0058](0058-unified-capability-registry-single-source-of-truth.md) (one capability registry),
[ADR-0062](0062-graduated-ops-autonomy-policy.md) (graduated autonomy) and
[ADR-0086](0086-one-generation-for-configuration-and-caches.md) (one source of truth). Related:
honua-server#7852 (an agent's change is a proposal unless approved for agents).

## Context
An administrative change can reach the server three ways: a REST call, an MCP tool, or a typed
operation submitted to the operation dispatcher. Each is defined separately, and the rules that keep
agents safe are declared again on each.

What exists on trunk (15 November):

- `docs/developer/api-specs/admin-api.json` lists 429 admin REST operations, 219 of them mutating
  (POST, PUT, PATCH, DELETE). The routes are Minimal API `Map*` calls, one file per feature, with no
  reference to an operation definition.
- About 135 operation descriptors come from five providers (`AdminApiOperationCatalog`,
  `AdminAccessOperationCatalog`, `AdminConnectImportOperationCatalog`, `ServerOperationDescriptorProvider`
  and staged import). `docs/gis/data/admin-openapi-operation-ids.json` maps only 47 of the 219
  mutating REST operations to a descriptor.
- The MCP roster (`docs/gis/data/mcp-tool-roster.v1.json`) has 66 hand-written tools and 84 tools
  generated from descriptors. Which descriptors become tools is decided by two projections, a
  hard-coded exclusion list and `AdminMcpOperationExclusions`.
- Agent safety is declared in at least seven places: `AgentApprovalFilter` attached by hand to 47
  routes, `AgentApprovalRule` (a gated-id list, now a descriptor rule after #7852),
  `OperatorJourneyApproval.IsDirectExecute`, about 42 `OperatorApprovalGate` calls, scattered
  `AgentPrincipal.IsAgent` checks, the guardrail ladder (`GuardrailTier`, `OperationClass`), and
  edition levels over a second descriptor type (`AgentOperationDescriptor`).
- Audit is written twice with different shapes. The dispatcher records `operation_instance` rows with
  the operation id. REST requests go through `AuditLogMiddleware`, which gives most mutating admin
  routes a generic `admin.{method}` action and no operation id. An MCP call that ends in a REST
  service is audited under both.
- There is no general undo. Inverses exist only for metadata release scripts, two workflow
  rollbacks, `studio.content.rollback` and deploy recovery compensations; nothing links an operation
  to its inverse.

The result is drift. A new mutating route is reachable by an agent API key unless its author
remembered a filter; a new MCP tool chooses its own approval behaviour; the audit trail cannot say
which operation a REST change was; and nobody can list what an agent may do. #7852 fixed the default
inside the operation pipeline, but 172 mutating REST operations never enter that pipeline.

## Decision

1. **Every administrative change is an operation.** Each mutating admin capability has exactly one
   operation definition: id, title, input and output schema, side effect, blast radius, approval
   model, audit action, and inverse (or an explicit "no inverse" with a reason). The definition lives
   next to the feature that executes it and is registered in the operation catalog, which stays the
   single registry from ADR-0058.

2. **Routes, tools and documents are derived, not declared.** The REST route for a mutating admin
   operation is mapped from its definition (method, path, binding) and executes through the operation
   dispatcher. MCP tools for administrative changes are generated from the same definitions; a
   hand-written tool may add guidance or output shaping but must name the operation it executes. The
   OpenAPI entries, the MCP roster and the parity exports are generated from the catalog.

3. **One approval decision.** The dispatcher's policy decision point is the only place that decides
   whether a change runs, needs one human approval, or is refused, using the definition and the
   caller. For an agent, a state-changing operation is a proposal unless the definition is explicitly
   approved for agents (#7852). `AgentApprovalFilter`, per-route `OperatorApprovalGate` calls and
   ad hoc `IsAgent` checks are removed once their routes are derived. The guardrail ladder and edition
   levels become inputs to that one decision, not separate gates.

4. **One audit record.** The dispatcher writes the audit record for every change, with the operation
   id, the human or Agent actor, the decision and the outcome. `AuditLogMiddleware` keeps
   authentication, read and non-admin events only, so a change is audited once.

5. **Undo is part of the definition.** An operation that can be reversed names its inverse operation
   and how to build the inverse request from the recorded result. The approval and audit records
   carry it, so Console and agents can offer "undo" without per-feature code. Operations without an
   inverse say so, and that is shown before approval.

6. **The catalog is the inventory, and CI holds it.** An architecture test fails when a mutating
   admin route is mapped outside the operation catalog, when a descriptor lacks an audit action or an
   inverse decision, or when an MCP tool changes state without naming an operation. The catalog walk
   added with #7852 fails if an agent could run any state-changing operation without approval.

## Migration
The change is incremental; each step lands on its own and leaves trunk working.

1. **Inventory gate (no behaviour change).** Generate the list of mutating admin routes from the
   endpoint data source and the 47 mapped operations; commit it as a ratchet that may only shrink.
2. **Definition fields.** Add audit action and inverse (or reason for none) to `OperationDescriptor`;
   fill them for the existing ~135 descriptors.
3. **Route by family.** For each feature family (access, connections and import, layers and
   publishing, services, operate, Studio), add definitions for its unmapped routes and map the routes
   from them through the dispatcher. Remove the family's `AgentApprovalFilter` and gate calls in the
   same change. The ratchet shrinks with each family.
4. **Tools.** Replace hand-written administrative MCP tools with generated ones, keeping their guidance
   text as definition metadata; regenerate the roster.
5. **Audit and undo.** Drop the generic `admin.{method}` fallback once every mutating admin route is
   derived; surface inverses in Console Approvals and the MCP proposal result.

Until step 3 finishes for a family, its REST routes keep their current filters; nothing is removed
before its replacement is in place.

## Consequences
- What an agent may do becomes a property of the catalog that tests can list and walk, instead of a
  property of whichever route or tool it reaches.
- Adding an administrative change means writing one definition; the route, tool, policy, audit and
  docs follow. Forgetting a filter stops being possible.
- REST behaviour for agents tightens: a change that today runs directly for an agent key on an
  unfiltered route becomes a proposal. Human administrators are unaffected.
- The dispatcher is on the path of every admin change, so its latency and availability matter more;
  read routes stay outside it.
- The migration touches most admin feature folders. Doing it family by family keeps each PR reviewable
  and lets other lanes keep working in the families not yet moved.
- `AgentOperationDescriptor` and the edition levels are folded into the one descriptor; the second
  descriptor type is removed.
