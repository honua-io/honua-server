---
type: guide
title: "Serve existing databases"
description: "You'll have tables you already own served as live layers, without copying data, in about 10 minutes."
---
# Serve existing databases

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have tables you already own served as live layers, without copying data, in about 10 minutes.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)) and admin credentials ([authentication](../secure/authentication.md)).

Honua connects in place to existing databases. PostGIS is the full read/write backend managed through the admin API; the other providers are read/query-only and are configured in server settings.

## Choose a provider

| Provider | Access | How you register it | Notes |
| --- | --- | --- | --- |
| PostGIS | Read/write, full feature set (edits, statistics, native MVT, analytics) | Admin connections API (this guide) | Primary backend. |
| DuckDB | Read/query only | `DataSource:Provider=duckdb` + `DuckDB` config section | Set `DuckDB:Enabled=true` on a PostGIS host for managed S3 GeoParquet. Development and Test also support DuckDB as the primary provider with layers declared in configuration. See [DuckDB](../../reference/configuration/data-sources/duckdb.md). |
| SQL Server | Read/query only | `SqlServer` config section alongside the primary backend | `geometry`/`geography` tables, SQL Server 2016+/Azure SQL. No edits, statistics, or native MVT. See [SQL Server](../../reference/configuration/data-sources/sql-server.md). |
| Oracle | Read/query only | Oracle provider config alongside the primary backend | Standard `SDO_GEOMETRY` tables (12c+). enterprise geodatabase `ST_Geometry` and versioned tables are detected and refused. See [Oracle](../../reference/configuration/data-sources/oracle.md). |
| MySQL / MariaDB | Read/query only | MySQL provider config alongside the primary backend | MySQL 8.0.12+ / MariaDB 10.6+. No edits, statistics, temporal filters, KNN, or cross-SRID transforms. See [MySQL/MariaDB](../../reference/configuration/data-sources/mysql-mariadb.md). |

> **Image boundary:** the default Honua image includes only the PostGIS store and refuses to start when another provider is the primary data source, when another provider's section carries settings and is not marked `Enabled=false`, when an experimental warehouse provider is switched on, or when a registered data-store connection uses another provider. To serve from DuckDB, SQL Server or MySQL/MariaDB, run the JIT full variant (`nightly-jit-full`, `nightly-jit-<sha7>-full` or a release's `-ecs-jit-full` tag) or build with `HONUA_STORE_PROFILE=full`. Oracle is in no published image: it needs a custom JIT build (see [Oracle](../../reference/configuration/data-sources/oracle.md)). On a container platform, switching an existing service to an extra provider without changing the image leaves the new tasks unable to start. See [data-store variants](../operate/nightly-images.md#data-store-variants).

For the read-only providers, run an image that includes the provider, follow the linked reference page to configure the provider section, and restart the server. The rest of this guide covers the PostGIS admin-API path.

## Steps

### 1. Register a connection to your PostGIS database

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/connections` with this body:

```json
{
  "name": "city-gis",
  "host": "db.example.internal",
  "port": 5432,
  "databaseName": "citygis",
  "username": "honua_publisher",
  "password": "db-password",
  "sslMode": "Require"
}
```

The login needs only `USAGE` on the schema and `SELECT` on the tables you publish. Honua keeps everything it records about a published layer (the layer, its fields, its service and its extents) in its own metadata database and never writes to yours, so a read-only login can publish. A table that mixes geometry types is the one exception: publishing one type of it needs a view in your database, so create a view for each geometry type there and publish the views.

Credentials are encrypted at rest and never returned by the API. To pull credentials from a secret manager instead, use `secretReference` + `secretType` in place of `password`. The reference must be a whole `provider:identifier` value (for example `aws:secretsmanager:honua/connections/warehouse`); a literal connection string is not accepted in `secretReference`. The secret may hold a connection string or AWS's JSON form for database credentials (`username`, `password`, `host`, `port`, optional `dbname` and `sslmode`); without `dbname` the database is `postgres`. When the connection's `sslMode` is `Require` or stricter, the session uses the stricter of that mode and any SSL mode the secret names, so a secret without one still meets an SSL-required connection. Create resolves the reference and checks it as a test does, so a reference that cannot be read, or that resolves to a string the connection security policy refuses, is rejected with `400 Bad Request`.

Secret references are refused until the operator permits them: with no `Security__RequestSecretReferences__*` entry configured, the server rejects every reference. Before using `secretReference`, add an entry that covers it, for example `Security__RequestSecretReferences__AllowedSecretReferencePrefixes__0=aws:secretsmanager:honua/connections/` ([References supplied in a request](../deploy/configuration.md#references-supplied-in-a-request)). On an AWS Launch Stack install the stack permits Secrets Manager secrets whose names start with the stack output `ConnectionSecretPrefix` (`honua/<installation-id>/connections/`) and lets the server read them; pass `aws:secretsmanager:` followed by the secret's full name. Store the connection secret under that prefix, for example `aws:secretsmanager:honua/<installation-id>/connections/warehouse`, or use `password`.

### 2. Test the connection

Run `POST /api/v1/admin/connections/{connectionId}/test`, substituting the id returned in step 1.

`POST /api/v1/admin/connections/test` tests a draft payload before saving it.

A test opens the database and checks that PostGIS is installed. A failed test returns `isHealthy: false` with a reason in `message` and a stable `failureCode`: `host-not-found`, `connection-refused`, `timeout`, `authentication-failed`, `tls-required`, `tls-failed`, `database-not-found`, `postgis-missing`, `insufficient-privilege`, `inactive`, `credentials-unreadable`, `security-policy` or `unknown`. On AWS, `timeout` usually means the database's security group does not allow inbound traffic from the server task's security group.

### 3. Discover tables

Run `GET /api/v1/admin/connections/{connectionId}/tables`.

Lists spatial tables with schema, geometry column, geometry type, and SRID. The `{id}` segment accepts the connection GUID or its name.

Discovery and publishing cover `public`, the default operational schema (`honua_data`, set by `Database__DefaultOperationalSchema`), the schemas listed in `Database__OperationalSchemas__0`, `Database__OperationalSchemas__1`, and so on, and the schema of the request's active schema context. Discovery lists the spatial tables in those schemas that the connection's login can see. Spatial tables in other schemas are not listed; the response names those schemas in `hiddenSchemas`, with the reason, when it can detect them. Add a schema to `Database__OperationalSchemas` and restart to cover it.

### 4. Publish a table as a layer

Run `POST /api/v1/admin/connections/{connectionId}/layers` with this body:

```json
{
  "schema": "public",
  "table": "parcels",
  "layerName": "city-parcels",
  "geometryColumn": "geom",
  "srid": 4326
}
```

Immediate publication returns `201 Created` with the layer in `data` and its persistent ID in `data.storageLayerId`. Background publication returns `202 Accepted` with `data.jobId` and `data.statusUrl`; poll that status URL until a terminal state. A `Completed` job includes `data.storageLayerId`; a failed or cancelled job has no completed layer result. See [Publish layers](publish-layers.md) for the full workflow, request options, and protocol checks.

## Verify

Newly published layers default to authenticated access. Query `GET /ogc/features/collections` in the authorized [API explorer](../../reference/openapi-and-explorer.md) (or with your API key, or after granting anonymous read on the service) and confirm the collection is present:

```json
{"collections": [{"id": "…", "title": "city-parcels", …}], …}
```

## Troubleshoot

- **Connection test fails** — verify host/port reachability from the server container and that `sslMode` matches the database TLS setup (`Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`). When `sslRequired` is `true` (the default in Production), `sslMode` must require encrypted transport (`Require`, `VerifyCA`, or `VerifyFull`) or the request returns `400 Bad Request` (`SSL mode must require encrypted transport when SSL is required`).
- **`Cannot specify both Password and SecretReference` (400)** — supply exactly one credential mechanism.
- **`secretReference` rejected (400)** — the value is not a whole `provider:identifier` reference, or no `Security__RequestSecretReferences__*` entry permits it (none is configured by default).
- **Discovery returns `422`** — PostGIS is not installed in the database (run `CREATE EXTENSION postgis;` in it), or the connection's resolved credentials do not meet its SSL and host settings. **`503`** — the database cannot be reached, the connection is inactive, or its stored credentials or secret reference cannot be read. Test the connection for the specific reason.
- **A published layer answers `503` "data connection inactive"** — its connection was set inactive. OGC API Features and Tiles, FeatureServer, WFS, WMS, WMTS and OData refuse the layer until an administrator reactivates the connection: in the authorized [API explorer](../../reference/openapi-and-explorer.md), update the connection with `isActive` set to `true`. FeatureServer returns the refusal as error code 503 in its JSON error body. A managed copy keeps serving, because its rows live in Honua's own store.
- **Table missing from discovery** — discovery lists tables with a registered geometry column in `public`, the default operational schema and the schemas in `Database__OperationalSchemas`. Check `hiddenSchemas` in the response, confirm the table has a typed geometry column, and confirm the connection user has SELECT on it.
- **Publish returns `409 Conflict`** — inspect the error and check the connection’s published layers. A source-backed table may already be published under a different display name; reuse that publication. Changing `layerName` does not bypass the one-layer-per-source-table rule.
- **Read-only provider table cannot be edited** — DuckDB, SQL Server, Oracle, and MySQL providers reject edits by design; copy data into PostGIS for editable layers.

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Publish layers](publish-layers.md) — the full publish workflow and verification across protocols.
- [Database support matrix](../../reference/configuration/data-sources/README.md) — tested engine versions and managed-Postgres setup.
- [Publish tiles](publish-tiles.md) — vector tiles and cache operations for published layers.
