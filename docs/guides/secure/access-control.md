---
type: guide
title: "Control access to services and layers"
description: "Decide who can read and who can write each published service and layer, using access policies for coarse rules and roles with per-operation grants for fine-grained RBAC."
resource: "honua://capability/identity.claims-mapping"
---
# Control access to services and layers

Decide who can read and who can write each published service and layer, using access policies for coarse rules and roles with per-operation grants for fine-grained RBAC.

**Prerequisites:** An admin API key ([Authenticate clients](authentication.md)) and a published service. Open the local API explorer at `http://localhost:8080/docs` (enabled by default in Development; set `HONUA_SERVE_API_DOCS=true` in Production) and authorize it with the admin key before running these operations, or send the requests directly with `X-API-Key`.

Two mechanisms compose: a per-resource **access policy** (`allowAnonymous`, `allowAnonymousWrite`, `allowedRoles`, `allowedWriteRoles`) and **RBAC roles** carrying `(service, layer, operation)` permission grants with `*` wildcards. A scoped write key (`write:<service>` or `write:<service>/<layer>`) is authorized by its own grant, independently of `allowedWriteRoles`; revoke the key to stop it. Otherwise an explicit write policy on a resource stays authoritative; when none is set, a matching RBAC write grant (`insert`/`update`/`delete`), a global data-editor role (`Rbac__DataEditorRoles`), or a service-scoped `data-editor:{service}` role authorizes the mutation. Admin endpoints (`/api/v1/admin/*`) and metrics endpoints always require the `admin` role.

## Steps

### 1. Restrict writes on a service

In the [API explorer](../../reference/openapi-and-explorer.md), run `PUT /api/v1/admin/services/{service}/access-policy` with `{service}` set to `parks` and this body:

```json
{
  "allowAnonymous": true,
  "allowAnonymousWrite": false,
  "allowedWriteRoles": ["editors"]
}
```

Reads stay public; writes now require the `editors` role. Administrators always pass `allowedRoles` and `allowedWriteRoles`, so a list naming a role no group carries cannot lock you out of your own service. Omit `allowedRoles`/`allowedWriteRoles` fields you don't want to change — only supplied fields are patched. Per-layer metadata (including layer-level policy) is managed via `PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata`.

### 2. Create a role

Run `POST /api/v1/admin/roles` in the explorer with this body:

```json
{
  "name": "editors",
  "description": "Field data editors"
}
```

Note the returned `data.roleId`. `GET /api/v1/admin/roles` lists all roles; `PUT`/`DELETE /api/v1/admin/roles/{id}` rename or remove one.

### 3. Grant per-operation permissions to the role

Run `PUT /api/v1/admin/roles/{roleId}/permissions`, substituting the role id returned in step 2, with this body:

```json
{
  "permissions": [
    { "service": "parks", "layer": "*", "operation": "update" },
    { "service": "parks", "layer": "*", "operation": "insert" }
  ]
}
```

Operations: `query` (read), `insert`, `update`, `delete`, `export`, `metadata`, `admin`, or `*`. A `query` grant also lets the role read that layer's metadata and draw it on a map, on every protocol: layer and service documents, collections and queryables, capabilities, legends, map images and tiles. What it describes and draws keeps the role's row filters and field masks. It allows nothing else: not edits, not `export` downloads, not `admin`, and nothing on other layers. A `metadata` grant alone lists and describes a layer without querying it. The request is refused with 400 when an operation is not a known operation name or `service` names no published service. `service` and `layer` accept `*`; a service-level grant (`layer:"*"`) implies all its layers. Grants never hard-deny — when none matches, the resource's access policy decides.

### 4. Add a user

People are created in your identity provider and sign in through it; the admin API has no endpoint that creates users. An identity provider configured for SCIM can also provision users through `/scim/v2/Users` ([identity provider compatibility](../../reference/compatibility/idp-conformance-matrix.md)). Add the person there, with the role or group claim your installation maps (`Rbac__RoleClaimType`, default `roles`; `Oidc__AdminRoles` for administrators, default `admin` and `administrator`). On the AWS Launch Stack with its default Amazon Cognito sign-in, create the user in the stack's user pool (the `CognitoUserPoolId` output) and add them to the `admin` group; that pool holds administrators. `GET /api/v1/admin/users` lists the users Honua manages, which are the ones provisioned through SCIM; a person who only signs in through the identity provider gets roles from the token's role claim and is not listed. The Console's Users page lists managed users who hold a role; people who only sign in through the identity provider are managed there.

### 5. Assign roles to users

Run `PUT /api/v1/admin/users/{userId}/roles`, substituting the user's id, with this body:

```json
{
  "roles": ["editors"]
}
```

The list replaces the user's role set. `{userId}` is a user listed by `GET /api/v1/admin/users`. Roles also flow from your IdP's token claims (`Rbac__RoleClaimType`, default `roles`). An API key is not a member of a role you create: giving a key a role's name as a permission does not let it pass `allowedWriteRoles` or use that role's grants.

### 6. Restrict which rows a role can see (row-level security)

RBAC grants control whether a role can query a layer; **row-level security (RLS)** narrows *which features* the query returns. An RLS policy attaches a row-visibility predicate — a layer attribute compared against the caller's claim — to a `(role, service, layer)` scope. Matching policies are AND-ed into the query `WHERE` clause server-side, pushed to PostgreSQL, and applied identically across every query protocol (GeoServices REST, OGC API Features, OData).

Run `POST /api/v1/admin/rls-policies` with this body:

```json
{
  "role": "*",
  "service": "*",
  "layer": "*",
  "attribute": "region",
  "claimType": "region",
  "comparison": "in"
}
```

With this policy in place, a caller whose token carries `region=west` sees only features where `region = 'west'`; a caller with `region=east` sees only `east` features. The claim value is bound as a query parameter, so it can never inject SQL. `comparison` is `in` (default — matches any of the caller's claim values) or `equals`. Use `*` wildcards on `role`/`service`/`layer` to scope broadly, or concrete names to target one layer. The response returns the new policy's id as `data.policyId`. `GET /api/v1/admin/rls-policies` lists policies; `DELETE /api/v1/admin/rls-policies/{policyId}` removes one.

A policy can also include `filterExpression`, a CQL2 text expression of up to 4,096 characters, and `areaGeometry`, a string containing a WGS84 GeoJSON Polygon or MultiPolygon of up to 65,536 characters. For example, `"filterExpression": "status = 'active'"` further limits the caller's rows to active features. An area limits results to features whose primary geometry intersects that area. Features retain their original geometry. Both restrictions are combined with the claim comparison using AND; callers still need a matching claim. Omitted or null fields preserve the claim-only behavior. Invalid configured restrictions reject policy creation, and restrictions that cannot be applied to a queried layer deny that read.

Before configuring these optional fields, apply the policy schema migration and upgrade every server instance that reads the catalog. Verify that all readers understand the fields before activation; older readers cannot enforce them. Supply longitude and latitude coordinate pairs, without a `crs` or `bbox` member, for an area.

RLS is **fail-secure**: if a matching policy exists but the caller carries no value for the referenced claim, the predicate hides every row rather than revealing them. RLS composes with (and is independent of) a layer's always-on metadata permanent filter — both are AND-ed together.

RLS controls which *rows* a role sees. Field-mask policies control which attribute
fields a role can read. Matching field masks remove the named fields, with
case-insensitive matching, even when the client explicitly requests them.

Creating either kind of policy checks its scope against the catalog. A concrete `service`
or `layer` that does not exist, or an `attribute` that no targeted layer has, is rejected
with `400` naming what was not found, so a typo is never saved as a policy that applies
to nothing.

Row-level security and field-mask policies are enforced by the PostgreSQL provider.
Layers served by another provider (DuckDB, MySQL/MariaDB, SQL Server, Oracle,
Redshift, Snowflake, Databricks, GeoServices REST) cannot apply them. Creating a policy
whose scope includes such a layer is rejected with `400`, naming the layer and its
provider, and a read of such a layer by a caller that an existing policy applies to
is refused rather than served unfiltered. In a deployment that mixes providers, scope
policies to concrete PostgreSQL-backed layers instead of `*`.

Feature-stream subscriptions resolve these same row and field policies for the
subscriber. Both live delivery and cursor replay enforce row visibility and remove
masked values from `attributes` and `changedAttributes`. Field masks also apply
across snapshot-to-delta handoff. Snapshot modes reject subscriptions with row-level
security predicates with `400`, as they already do for client value filters: an
update that moves a row out of scope cannot remove it from a baseline without
before-image or removal-transition support. Use delta mode for RLS-filtered events.
Delete events with a before-image
must pass row visibility; when a row policy applies and the event has no before-image,
the delete is withheld because its visibility cannot be established. Stream routes
also require access to the publication in the subscriber's effective tenant.

Streams evaluate row policies on each event in memory, which covers claim values and
attribute filter expressions but not a policy area (`areaGeometry`) or other spatial
or unsupported predicates. A layer whose policy for the subscriber has one is not
streamed to that subscriber. A subscription that names such a layer (`layers=` or a
WebSocket `subscribe` with layer IDs), and has no other readable route for it, is
refused: SSE answers `403` and WebSocket sends an `error` frame, both naming the
layer. This applies to the whole subscription, so `layers=0,1` is refused when
only layer 1 has such a policy; subscribe to the other layers separately. Read those
rows with a feature query (FeatureServer, OGC API Features or OData), which applies
the area. A subscription that names no layers (unscoped, or scoped only to a
service) is still accepted and delivers no events from that layer. A policy change that adds an area to a layer
already being streamed ends the subscription as a revocation.

Offline replica downloads (`synchronizeReplica`, `extractChanges`) judge each update
and delete against the row image the change log recorded before the change, under the
caller's current row policy and the replica scope. A delete is delivered only when the
caller could read the row before it changed, and a row that becomes readable arrives
as an add. Changes recorded before that image was captured, and branch-version edits,
have no before-image, so their deletes stay withheld under a row policy.

## Verify

Run `GET /api/v1/admin/users/{userId}/effective-permissions` in the explorer.

```json
{ "success": true, "data": { "userId": "…", "roles": ["editors"], "permissions": [ { "service": "parks", "layer": "*", "operation": "update" } ] } }
```

Then confirm enforcement: an anonymous `POST .../FeatureServer/{layerIndex}/addFeatures` against the restricted service returns a GeoServices error with code `499` in an HTTP 200 response, a signed-in caller without the grant gets HTTP `403`, and a caller holding `editors` succeeds. API keys can also be inspected at `GET /api/v1/admin/api-keys/{id}/effective-permissions`, which returns `{ id, name, status, kind, permissions, canAuthenticate }` under `data`.

## Troubleshoot

| Symptom | Fix |
|---|---|
| Editor with a write grant still gets `403` | An explicit `allowedWriteRoles` on the resource overrides RBAC grants by design; add the role to the policy or clear the explicit write policy. |
| Anonymous reads broke after setting a policy | `allowAnonymous:false` (or any `allowedRoles` list without anonymous) gates reads too; set `allowAnonymous:true` to keep public reads. |
| Roles from the IdP are ignored | The token's role claim must match `Rbac__RoleClaimType` (default `roles`); adjust the IdP claim mapping or the setting. |
| Write allowed that you expected blocked | Check global `Rbac__DataEditorRoles` and `data-editor:{service}`-prefixed roles — both grant writes when no explicit write policy applies. |
| RLS returns zero rows unexpectedly | The caller carries no value for the policy's `claimType` (RLS is fail-secure). Confirm the IdP emits that claim, or that the policy's `attribute`/`claimType` match the data and token. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Production security checklist](production-checklist.md)
- [Authenticate clients](authentication.md)
- [Edit features](../edit/edit-features.md)
