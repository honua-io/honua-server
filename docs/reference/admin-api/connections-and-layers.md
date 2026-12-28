---
type: reference
title: "Connections and layers"
description: "Reference for the connection registry, table discovery, layer publishing, and service/layer settings endpoints."
resource: "honua://capability/admin.control-plane"
---
# Connections and layers

Reference for the connection registry, table discovery, layer publishing, and service/layer settings endpoints. A connection stores encrypted database credentials; layers are published from tables on a connection and served through every enabled protocol.

All endpoints require admin authentication — see [Authentication](../../guides/secure/authentication.md).

## Connection registry

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/connections` | List connections (credential material is never returned) |
| POST | `/api/v1/admin/connections` | Create a connection |
| GET | `/api/v1/admin/connections/{id}` | Get connection details |
| PUT | `/api/v1/admin/connections/{id}` | Update a connection |
| DELETE | `/api/v1/admin/connections/{id}` | Delete a connection |
| POST | `/api/v1/admin/connections/test` | Test a draft connection before saving |
| POST | `/api/v1/admin/connections/{id}/test` | Test health of a saved connection |
| POST | `/api/v1/admin/connections/encryption/validate` | Validate encryption service status |
| POST | `/api/v1/admin/connections/encryption/rotate-key` | Trigger credential key rotation (may be rejected by policy) |

Validation rules: supply either `password` or `secretReference` (+ `secretType`), not both. `secretReference` must be a whole `provider:identifier` value permitted by the operator's `Security__RequestSecretReferences__*` allowlist ([References supplied in a request](../../guides/deploy/configuration.md#references-supplied-in-a-request)); placeholders and literal connection strings are rejected, and no reference is permitted while the allowlist is empty. `sslMode` accepts `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`; `sslMode=Disable` is rejected when `sslRequired=true`.

For create and draft-test requests, an omitted or null `port` defaults to 5432
with inline credentials. With a full `secretReference`, it leaves the port
undeclared and uses the resolved connection string instead; stored metadata
uses `0` for that undeclared port. An explicit port must be between 1 and 65535
and, for PostgreSQL-family providers (PostGIS, PostgreSQL, Redshift), must match
the resolved secret. Other providers retain their existing connection-string
policies and do not enforce this explicit-port comparison. Explicit `0` is invalid
in requests.
Existing connections and explicitly supplied ports retain their behavior.

When a PostgreSQL connection is used, its stored or secret-referenced connection string may carry only the endpoint and credential keywords (`Host`, `Port`, `Database`, `Username`, `Password`), `SSL Mode`, `SSL Negotiation`, `Channel Binding`, `Require Auth`, and connection, pool, keepalive, multi-host and session tuning keywords (for example `Timeout`, `Command Timeout`, `Maximum Pool Size`, `Keepalive`, `Target Session Attributes`, `Application Name`, `Search Path`). Any other keyword — including `Options`, `Passfile`, `Root Certificate`, `SSL Certificate`, `SSL Key` and `Trust Server Certificate=true` — makes the connection fail to resolve. `Trust Server Certificate=false` is accepted. To verify a server against a private CA, add the CA to the server host's trust store and use `SSL Mode=VerifyFull`. While a connection host policy (`Security__ConnectionAllowlist__*`) is enforced, every host the resolved string names must satisfy it.

`Search Path` is restricted to literal schemas configured through
`Database:DefaultOperationalSchema`, `Database:OperationalSchemas`, and `public`.
The built-in `honua` schema, the configured metadata schema, `information_schema`,
all `pg_*` schemas, unlisted schemas, and dynamic entries such as `$user` are
refused even if listed in configuration. PostgreSQL identifier rules apply:
unquoted names fold to lowercase; double-quoted names must match the configured
spelling exactly. An omitted `Search Path` retains the database default.

Table discovery and publishing use the same operational schema restriction,
including attribute-only tables. A schema outside the policy produces the
existing table-not-found result. Tenant schema context remains available to
discovery and publishing, but does not extend a registered connection's search
path policy.

Resolved SQL Server, MySQL/MariaDB, Oracle, Snowflake, and Redshift connections
also enforce provider-specific endpoint, credential, TLS, timeout, and pooling
keyword allowlists before use. Every destination must satisfy the connection
host policy. Keywords that read local credential/certificate files, disable
certificate validation, attach local databases, or set server startup options
are refused. SQL Server requires a network hostname or IP address and refuses
LocalDB and local-instance aliases. SQL Server connections cannot set `TrustServerCertificate=true`;
Oracle TLS descriptors require `SSL_SERVER_DN_MATCH=YES`. Install private CAs
in the server host's trust store. Oracle accepts an explicit host/service Easy
Connect address or the single-address descriptor generated by the admin API;
TNS aliases and other descriptor forms are refused. Snowflake accepts HTTPS with password
or OAuth credentials with an explicit account/host, without browser or external
authenticator redirects. Provider extensions must supply a secure connection
string policy to resolve registered connections.

Encrypted Oracle secret references must use an explicit single-address descriptor with `SSL_SERVER_DN_MATCH=YES`; bare `tcps://` Easy Connect strings are refused because they do not explicitly establish server identity validation. For local development, use a trusted development certificate. SQL Server provider connections always require encrypted transport and Snowflake requires HTTPS; other providers permit disabling TLS only when the configured connection policy allows it.

These restrictions also apply to previously registered connections and secret
references. Before upgrading, register any source schema in the operational
schema configuration, remove unsupported connection settings, and replace
self-signed certificate bypasses with trusted certificates. Discovery no longer
lists every schema visible to the database login.

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/connections` with this body:

```json
{
  "name": "primary-db",
  "host": "db.internal",
  "port": 5432,
  "databaseName": "honua",
  "username": "postgres",
  "password": "secure-password",
  "sslMode": "Require"
}
```

## Table discovery

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/connections/{id}/tables` | Discover PostGIS tables on a connection (`id` is GUID or name) |
| POST | `/api/v1/admin/connections/{id}/tables/validate` | Validate a table before publishing |

Run `GET /api/v1/admin/connections/primary-db/tables` in the explorer. Table discovery requires a connection GUID or name. To inspect several connections, list them with `GET /api/v1/admin/connections`, then discover tables on each connection. `GET /api/v1/admin/connections/tables` returns `400` because the connection ID is missing.

## Layer publishing

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/connections/{id}/layers` | List one page of published layers (`page`, `pageSize` up to 100, `q`). The page includes `total`. |
| POST | `/api/v1/admin/connections/{id}/layers` | Publish a layer from a table |
| PUT | `/api/v1/admin/connections/{id}/layers/{layerId}/enabled` | Enable or disable one published layer |
| PUT | `/api/v1/admin/connections/{id}/layers/enabled` | Enable or disable all layers for a service on a connection (`serviceName`, defaults to `default`) |
| GET, PUT | `/api/v1/admin/metadata/layers/{storageLayerId}/status` | Read or set a layer's lifecycle and operational state |
| GET, PUT | `/api/v1/admin/metadata/layers/{storageLayerId}/extrusion` | Read or set a layer's 3D extrusion and 3D symbology |
| POST | `/api/v1/admin/connections/{id}/layers/extents/refresh` | Recompute published layer extents from current data |
| DELETE | `/api/v1/admin/connections/{id}/layers/{layerId}` | Delete a published layer |
| DELETE | `/api/v1/admin/connections/{id}/services/{serviceName}` | Delete a service and the layers only it publishes |

Run `POST /api/v1/admin/connections/primary-db/layers` with `{"schema":"public","table":"parcels","layerName":"city-parcels","geometryColumn":"geom","srid":4326}`.

### Set a layer's lifecycle

`PUT /api/v1/admin/metadata/layers/{storageLayerId}/status` takes `lifecycle`, `state` or both.

| `lifecycle` | Served |
|---|---|
| `active`, `deprecated` | Yes |
| `draft`, `retired`, `archived` | No. Every protocol answers as if the layer did not exist. |

The lifecycle applies in every service that publishes the layer, except a service where the layer was disabled on its own: that service stays disabled when the layer goes from `draft` back to `active`. Retiring a layer disables it in every service, so setting a retired layer to `active` enables it in all of them. Enabling a layer in one service, or linking it into another, makes it `active` there whatever its lifecycle was.

Relationship ids are shared by all layers of a service. Enabling a layer, or setting it to `active`, is refused with `400` when one of its relationships uses an id that a different relationship in the service already has. The message names a free id. Change the id with the relationships route of a layer that declares it, and the other layer of that relationship follows; the route also works while a layer is not served. An import that cannot link an existing layer for this reason marks its step `manual-review` and gives the same message.

`state` (`unknown`, `ready`, `pending`, `degraded` or `failed`) describes the layer and does not change whether it is served. Enabling or disabling the layer resets it to `ready`.

While a layer is not served, its layer configuration routes answer `404`, except the status and relationships routes. The status route answers `409`, and changes nothing, when more than one resource is bound to the same storage layer, served or not. An agent's change needs a person's approval.

### Delete a layer or a service

Deleting a layer removes it from every service that publishes it. Honua removes its catalog entries, the feature rows it serves, its replicas and scheduled exports, and its cached responses. Its Exports are unpublished: their files stop being served and their Versions are kept. Deleting a service does the same for each layer only that service publishes. A layer it shares with another service is unlinked and keeps serving there. The service name becomes free to reuse, unless a Folder path reservation still holds it. Honua never drops the source table or changes the connection. Once no published layer is bound to the connection, the connection can be deleted.

A delete is refused with `409` while a map, an app or another Studio item, or a relationship from a remaining layer, still references what would be deleted. `data.references` lists each one by `kind`, `id` and `name`. Remove those references first. Agents cannot delete layers or services; a person deletes them through the Admin API. Each delete is audit-logged.

The publish request accepts these optional source-governance fields:

| Field | Limit and validation | Canonical/protocol projection |
|---|---|---|
| `license` | 256 characters; SPDX expression syntax or literal `proprietary` | Metadata v2 license; GeoServices license metadata |
| `attribution` | 512 characters; no control characters | GeoServices `copyrightText`; OGC collection `attribution` |
| `publisher` | 256 characters; no control characters | Metadata v2 publisher; additive GeoServices publisher metadata |
| `licenseUrl` | 2,048 characters; absolute HTTP(S), no embedded credentials | Optional override for the Metadata v2 and protocol link with `rel=license` |
| `sourceUrl` | 2,048 characters; absolute HTTP(S), no embedded credentials | Metadata v2 and protocol link with `rel=describedby` |

All fields are optional and absent by default. Honua does not infer license rights, attribution, or publisher identity. When `license` is one standalone SPDX identifier and `licenseUrl` is omitted, Honua derives its canonical `https://spdx.org/licenses/{identifier}.html` documentation link. Explicit `licenseUrl` values override the derived URL; compound SPDX expressions and `proprietary` do not produce a derived link.

### Source requirements

- **Rights.** A source layer reads its table in place. Honua keeps the layer, its fields, its service and its extents in its own metadata database, so the connection's login needs only `USAGE` on the schema and `SELECT` on the source table. Publishing, refreshing, enabling, disabling and deleting never write to the connected database.
- **Mixed geometry types.** A table in another database that mixes geometry types cannot be published one type at a time, because that needs a view Honua would have to create there. Create a view for each geometry type in that database and publish the views.
- **Object ids.** The key column (`primaryKey`, else the table's primary key, else a column named `id`, `objectid` or `fid`) must be an integer that is unique and never null. A single-column primary key or unique index proves it; for a view or a table without one, publish validation checks the rows within `LayerPublishing:ValidationTimeoutSeconds`. A column that repeats, is null, or cannot be checked in time is refused with check `primary-key-unique`, naming the column. Name another column in `primaryKey`, add a unique index, or publish with `storageMode` `managed`. Refreshing a layer's features repeats the check.
- **Geometry column.** On a table with more than one geometry column, set `geometryColumn` to publish a column other than the first.
- **SRID.** A column with no declared SRID (SRID 0, as for a view over `ST_Transform` or a `CREATE TABLE AS` result) uses the single SRID its rows carry, else the request's `srid`. Without either the publish is refused with check `source-srid`.
- **Service SRID.** Every layer of a service is served in the service's SRID, set by its first layer. A later layer in another SRID is transformed into it: a `managed` copy when it is made, a source layer when it is read. When the source extent lies outside the area of use PostGIS records for the service SRID, the publish is refused with 422, because the transformed coordinates would be distorted. Publish such data to a service in a CRS that covers it.
- **Large tables.** Validation checks geometry validity, types and SRIDs on at most `LayerPublishing:ValidationSampleRows` rows and under `LayerPublishing:ValidationTimeoutSeconds`. A larger table reports a `sampled-scan` warning and a scan that runs out of time reports a `geometry-scan` warning; neither blocks the publish.

### Editable layers

A published layer reads its source table by default, and the server cannot write through a source table. To publish a layer that accepts OGC API Features and FeatureServer edits, publish it into the managed feature store and declare the edit capabilities:

| Field | Values | Effect |
|---|---|---|
| `storageMode` | `source` (default), `managed` | `managed` copies the source rows into the managed feature store at publish time. The managed store is then authoritative for the layer: reads and edits both use it, object ids are assigned by the managed store (the source key is kept as an ordinary attribute), and the layer no longer tracks the source table. Refreshing its features from the source is refused. |
| `capabilities` | `Query`, `Extract`, `Create`, `Update`, `Delete`, `Editing` | Tokens declared on the feature publication. Omitted means `["Query","Extract"]`. The set must include `Query`. Edit tokens require `storageMode` `managed`; a source-backed request that declares them is rejected with 400. |

For example, publish `{"schema":"public","table":"parcels","layerName":"parcels-edit","serviceName":"parcels-edit","srid":4326,"storageMode":"managed","capabilities":["Query","Create","Update","Delete"]}` to the same route. The response echoes `storageMode` and `capabilities`, and reports the managed `features` table as the layer's storage. Create, update and delete requests to `/ogc/features/collections/{layerId}/items` and FeatureServer `applyEdits` then read back through every serving protocol.

### Exact field types

By default a `numeric`/`decimal` column publishes as `Double` and a `timestamp with time zone` column as `DateTime`. Set `exactTypes: true` on the publish request to publish them as `Decimal` and `TimestampOffset` instead, so the gRPC feature API returns their exact digits and original offsets. The primary key and the `temporalColumn` keep their default types. The flag is off by default and does not change existing layers. Exactness is not stored as a separate setting: a republish infers it from the layer's existing `Decimal` or `TimestampOffset` fields, so a layer that already has them stays exact even when the request omits the flag. `POST /api/v1/admin/connections/{id}/tables/validate` accepts the same flag to preview the field types; it has no temporal column, so the preview reports every `timestamp with time zone` column as `TimestampOffset`.

Edits through FeatureServer `applyEdits` and OGC API Features may send a decimal as a JSON number and an offset timestamp as epoch milliseconds; the server stores the canonical exact text (a timestamp in UTC). gRPC edits must send the exact text. FeatureServer statistics and class breaks treat decimals as numbers (double results) and offset timestamps as dates.

Other protocols and exports keep working on such a layer: GeoServices, PBF, GeoArrow, FlatGeobuf, GeoParquet, Shapefile and GeoPackage write decimals as doubles and offset timestamps as UTC date-times; GeoJSON (OGC API Features) writes decimals as JSON numbers with every digit and offset timestamps as RFC 3339 UTC date-times.

## Service and layer settings

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/services` | List one page of services (`page`, `pageSize` up to 100, `q`). The page includes `total` and `layerTotal`. |
| GET | `/api/v1/admin/services/{serviceName}/settings` | Get protocol and MapServer settings for a service |
| PUT | `/api/v1/admin/services/{serviceName}/protocols` | Update enabled protocols |
| GET, PUT | `/api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols` | Read or set protocols disabled for one published layer without changing service defaults |
| PUT | `/api/v1/admin/services/{serviceName}/mapserver` | Update MapServer defaults and limits |
| PUT | `/api/v1/admin/services/{serviceName}/access-policy` | Update service access policy (read/write roles, anonymous access) |
| PUT | `/api/v1/admin/services/{serviceName}/timeinfo` | Not supported; always returns `501`. Set `timeInfo` with the per-layer `metadata` route |
| PUT | `/api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata` | Patch layer-level governance, editing bindings, access policy, and time info |
| GET, PUT | `/api/v1/admin/metadata/layers/{storageLayerId}/filter` | Read or set a dataset-wide permanent filter |
| GET, PUT | `/api/v1/admin/metadata/published-layers/{layerId}/filter` | Read or set a per-layer permanent filter (definition query) |

Sending a non-null `rasterMosaic` payload on `PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata` currently returns `501 Not Implemented` (`Raster mosaic settings have no Metadata v2 representation yet.`), refusing the entire request so no unpersisted merge strategy is echoed; omit `rasterMosaic` (or pass `null`) when patching other fields.

The layer metadata update accepts the same `license`, `attribution`, `publisher`, `licenseUrl`, and `sourceUrl` fields and limits as publish. It is a patch: an omitted or `null` governance field preserves its current value, while an empty string clears that field (or removes the corresponding link). A license-only patch derives or refreshes the canonical link for a standalone SPDX identifier unless an explicit custom license URL already exists. Malformed SPDX expressions, over-limit text, non-HTTP(S)/relative URLs, embedded URL credentials, and control characters return `400`; rejected values are not copied into canonical metadata.

Run `PUT /api/v1/admin/services/city/access-policy` with `{"allowAnonymous":true,"allowAnonymousWrite":false,"allowedWriteRoles":["editor"]}`. Omitted fields keep their current value.

### Disable a protocol for one layer

`GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols` returns the service default `serviceProtocols`, the layer's `disabledProtocols` overrides, and the resulting `effectiveProtocols`. `PUT` replaces `disabledProtocols` for that layer index without changing the service default or other layers in the same service.

Disabling a protocol on a layer removes that layer from capabilities, collection listings, and cross-protocol links for the disabled protocol and refuses direct data requests for that protocol while keeping other enabled protocols serving normally. Unknown protocol names return `400`; unknown services or layers return `404`.

### Dataset and per-layer permanent filters

A dataset-wide permanent filter (`PUT /api/v1/admin/metadata/layers/{storageLayerId}/filter`) applies to every published layer backed by that dataset. A per-layer permanent filter (`PUT /api/v1/admin/metadata/published-layers/{layerId}/filter`) narrows only that published layer, allowing two published layers over the same dataset to expose different row subsets.

When both filters or row-level security policies apply, every read path combines them with `AND`:

```text
effective filter = dataset permanent filter AND published-layer permanent filter AND row-level security
```

Send `{"permanentFilter": {"expression": "status = 'active'", "language": "geoservices-sql"}}` to set a filter (`geoservices-sql`, `cql2-text`, and `cql2-json` are supported) or `{"permanentFilter": null}` to clear it. Filters are parsed and validated against the dataset's declared fields before persistence; invalid expressions or unknown fields return `400` without modifying metadata.

Layers with an active dataset or per-layer permanent filter bypass shared MVT tile caching and are ineligible for unauthenticated public CDN export promotion. Direct agent writes to permanent filter endpoints are refused so a human operator controls row-visibility changes. See [Per-layer permanent filters](../layer-permanent-filters.md) for the full composition, caching, and approval contract.

### Repair imported editing metadata

Use the layer metadata endpoint's `editing` object to repair a cached import:

```json
{
  "editing": {
    "globalIdField": "globalid",
    "supportsAttachments": true
  }
}
```

The GlobalID must name a declared UUID field; comparison is case-insensitive and
the stored binding uses the field's declared spelling. An empty string clears
the binding. Omitted or null fields preserve existing values. Attachment support
is a declaration: independently verify the imported attachment inventory and
bytes before treating the migration as complete.

This operation changes canonical metadata, preserving stored rows, attachment
parent IDs, storage bindings, filters and access policies. The response includes
the persisted `editing` object. The update uses the current graph revision and
revalidates the service/layer binding on concurrency retries. Invalid repairs
return `400` without persisting other fields in the same patch. Declaring a
GlobalID over stored values that repeat a UUID or are not UUIDs returns `409`
and changes nothing; repair those values and retry. Publishing a managed layer
with `globalIdField` applies the same check to the source rows and returns `400`.

To change edit policy explicitly, include nullable `create`, `update` and `delete`
booleans in `editing`. These affect only the selected service's FeatureServer
publication, preserve unrelated capability tokens and publications, and do not
grant a user write permission. Resource attachment and GlobalID bindings are
shared by its publications. Enabling writes requires the selected storage binding
to declare edit support; Query-only imported table bindings currently do not.
Repairing metadata alone does not make their writer available. Composite
relationships remain read-only even when the underlying storage supports edits.

To turn on editor tracking, name the fields in `editing`: `creatorField` and
`editorField` must be declared String fields, and `createdAtField` and
`updatedAtField` must be declared Date, DateTime, TimestampOffset, String,
BigInteger or Double fields. Omitted or null fields keep their value and an
empty string clears one. GeoServices FeatureServer, OGC API Features and gRPC
edits then stamp these fields from the caller and the server clock; they appear
in GeoServices `editFieldsInfo` and in gRPC `DescribeLayer`.
A field of another type, or an unknown property in `editing`, returns `400` and
changes nothing.

## Publish an editable managed copy

`POST /api/v1/admin/connections/{id}/layers` accepts `createEditableCopy: true`.
Use this after importing a source into the server's database when the target
should own its data and support editing:

```json
{
  "schema": "honua_data",
  "table": "imported_points",
  "layerName": "Editable points",
  "serviceName": "editable-points",
  "primaryKey": "id",
  "geometryColumn": "geom",
  "geometryType": "Point",
  "srid": 4326,
  "createEditableCopy": true
}
```

The copy reads and writes the managed feature store and declares Create, Update
and Delete on its FeatureServer publication. Normal authentication and edit
authorization still apply. The source table and its existing publications are
unchanged. Omitting this option retains ordinary source-backed publication.

The copy receives new object IDs. Its read-only `honua_source_id` field records
each imported source ID, so migration can map attachments and relationships to
the corresponding new target ID. New features have no source ID. This reserved
field cannot already be part of the selected source schema. The option does not
copy attachments or establish relationships; those migration steps must use the
mapping and be independently verified. It does not repair an existing layer in
place or preserve its numeric object IDs.

The connection must use the managed writer's configured database host, port,
database and feature table search path; a mismatched destination is rejected.
Managed copies are excluded from source snapshot refresh, so that operation
cannot overwrite edits. The per-layer refresh endpoint returns 404 for a
managed copy, which has no source snapshot to refresh.

## Related guides

- [Serve existing databases](../../guides/publish/serve-existing-databases.md)
- [Publish layers](../../guides/publish/publish-layers.md)
- [Access control](../../guides/secure/access-control.md)
