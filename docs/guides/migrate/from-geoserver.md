---
type: guide
title: "Migrate from GeoServer"
description: "Use honua-migrate to scan a GeoServer catalog, complete a server-validated dry-run plan, apply the reviewed catalog with explicit acknowledgement, and monitor the resulting Honua job."
resource: "honua://capability/import.geoserver"
---
# Migrate from GeoServer

GeoServer import is a Preview capability in Honua 2026.1.

Use `honua-migrate` to scan a GeoServer catalog, complete a server-validated dry-run plan, apply the reviewed catalog with explicit acknowledgement, and monitor the resulting Honua job.

**Prerequisites:** a running Honua server ([quickstart](../../get-started/quickstart.md)), admin credentials ([authentication](../secure/authentication.md)), the `import.geoserver` entitlement (an Enterprise license, or `Licensing__Mode=Disabled`), the `honua-migrate` CLI version 0.10.1 (below), durable jobs, and GeoServer REST credentials.

Install the CLI from its 0.10.1 release; the package index still serves 0.9.1. pipx keeps the CLI isolated, which avoids the [console-script collision](https://github.com/honua-io/honua-migrate/blob/trunk/docs/console-script-collision.md) with `honua-sdk`'s legacy launcher:

```bash
pipx install https://github.com/honua-io/honua-migrate/releases/download/honua-migrate-v0.10.1/honua_migrate-0.10.1-py3-none-any.whl
honua-migrate services geoserver --help
```

Set the local Honua credential and source details:

```bash
export HONUA_URL=https://honua.example.com
export HONUA_API_KEY=your-admin-api-key
export GEOSERVER_URL=https://geoserver.example.com/geoserver/rest
```

The CLI resolves `env:HONUA_API_KEY` locally for Honua authentication. The GeoServer password reference is interpreted by Honua, so its environment must contain the referenced variable and the operator must permit it under `Security__RequestSecretReferences__*`, for example `Security__RequestSecretReferences__AllowedEnvironmentVariables__0=GEOSERVER_PASSWORD` ([References supplied in a request](../deploy/configuration.md#references-supplied-in-a-request)). Nothing is permitted by default. On an AWS Launch Stack install the stack permits Secrets Manager secrets whose names start with the stack output `ConnectionSecretPrefix` (`honua/<installation-id>/connections/`) and lets the server read them; pass `aws:secretsmanager:` followed by the secret's full name. Store the password there and pass that reference, or add an entry for the variable you use. The operator must also bind the reference to the GeoServer's origin under `Security__RequestSecretReferences__DestinationBindings__*`, on every install. `plan` and `apply` require the reference.

## 1. Assess with a read-only catalog scan

```bash
honua-migrate services geoserver scan \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  --geoserver-url "$GEOSERVER_URL" \
  --username admin \
  --geoserver-password-ref env:GEOSERVER_PASSWORD \
  --include-styles \
  --output geoserver-inventory.json
```

`scan` discovers workspaces, datastores, layers, styles, endpoints, and CRS information without mutating the source or target. Review unsupported stores, disabled layers, external graphics, and lossy style conversions before planning.

## 2. Complete a dry-run plan

```bash
honua-migrate services geoserver plan \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  --geoserver-url "$GEOSERVER_URL" \
  --username admin \
  --geoserver-password-ref env:GEOSERVER_PASSWORD \
  --import-styles \
  --auto-publish \
  --unsupported-datastore log-warning \
  --unsupported-layer log-warning \
  --unsupported-style log-warning \
  --output geoserver-plan.json

honua-migrate plan verify geoserver-plan.json
```

`plan` starts a dry run, waits for its successful completion, and records the server evidence in a shared v1 plan contract. It does not apply catalog changes. Bound the scope with repeatable `--workspace`, `--datastore`, and `--layer` options; use `--workspace-map old=new` for renamed workspaces.

Review the classifications (`applied`, `already-applied`, `manual-review`, and `unsupported`), mappings, style diagnostics, overwrite policy, target SRID, auto-publish choice, batch size, and default workspace. Existing output files are rejected unless you intentionally pass `--force`.

Before the plan, use your approved data-transfer process to load any required tables from external PostGIS databases into Honua’s PostGIS database. During apply, Honua can copy eligible tables already present in its database into the `honua_data` schema before publishing. Each GeoServer layer gets its own copy, so two layers over one table become two Layers. When a table is published without a copy, only its first layer is created and the others are manual-review items. Missing source tables remain manual-review items.

Honua finds each layer's table by schema and name in its own database; it does not connect to the source database. It leaves a layer for manual review, without copying or publishing anything, when that table may not hold what the layer serves. The dry run reports these layers too, so load the tables before you plan:

- Layers whose datastores have different connection addresses use the same schema and table name. If both addresses reach one database, give the datastores the same address.
- The layer is not a plain table in GeoServer, or GeoServer did not return its feature type. The review entry says which.
- The table's columns differ from the attributes the layer lists. The primary key may be extra, and a single geometry column may have another name.
- An earlier import copied the table, and the copy's columns differ from the table's.

A repeated import does not refresh rows that an earlier import copied. To import a reloaded table, unpublish the layer and drop its `honua_data` copy first; the step's message names the copy.

To bring a held layer over, create a table or view in Honua's database that holds exactly what the layer serves, and publish it.

When GeoServer does not return its access rules, the scan is partial and layers are held as manual-review items; give the import an account that can read the rules and run it again. A layer that already exists keeps its access policy and enabled state: when either differs from what the import would set, the layer is a manual-review item that names the difference. A layer that is already published by another service is held for review. When a copied table cannot be published, a copy made by that run is removed, and a copy from an earlier run is kept.

## 3. Apply the reviewed plan

```bash
honua-migrate services geoserver apply \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  --plan geoserver-plan.json \
  --geoserver-password-ref env:GEOSERVER_PASSWORD \
  --acknowledge-apply \
  --output geoserver-apply.json
```

Before mutation, the CLI verifies the plan digest and confirms that the recorded dry-run job still matches Honua. The secret reference is supplied again at apply time and is not stored in the plan. The mutating start request is never automatically retried. Record the returned job ID.

## 4. Monitor the job

```bash
export JOB_ID=the-job-id-from-apply

honua-migrate services geoserver status \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  "$JOB_ID" \
  --output geoserver-status.json

honua-migrate services geoserver resume \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  "$JOB_ID" \
  --wait-timeout 600 \
  --output geoserver-terminal.json
```

`status`, `list`, and `resume` are read-only. `resume` polls only the existing job and never creates a replacement. List active jobs with `honua-migrate services geoserver list --honua-url "$HONUA_URL" --honua-api-key-ref env:HONUA_API_KEY`, and cancel only with `honua-migrate services geoserver cancel` and the explicit `--acknowledge-cancel` flag.

## 5. Reconcile and repoint clients

Verify the published target with the JavaScript SDK's `honua` CLI:

> `honua` here is the JavaScript SDK's CLI, which is the one with `query`. Install it with
> `npm i -g @honua/sdk-js`, or run it ad hoc as `npx -p @honua/sdk-js honua …` — the `-p`
> matters, because npx otherwise looks for a binary named `sdk-js`. The PyPI `honua-sdk`
> distribution installs an executable with the same name and no `query` subcommand, so on a
> machine with both, prefer the `npx -p` form.

```bash
export HONUA_BASE_URL="$HONUA_URL"
honua services
honua layers my-service
LAYER_ID=1  # replace with a layer id from the list above; do not assume 0
honua query "my-service/$LAYER_ID" --count
honua query "my-service/$LAYER_ID" --limit 5 --format geojson
```

Compare counts, schemas, extents, representative records, relationships, and metadata with GeoServer or a source-native desktop client. Repoint WFS clients to `$HONUA_URL/wfs`, WMS clients to `$HONUA_URL/ogc/services/my-service/wms`, and WMTS clients to `$HONUA_URL/ogc/services/my-service/wmts` after validation.

`honua-migrate reconcile compare` checks counts, schemas, extents, and metadata end to end from three inputs: a `MigrationRun` file and source and target snapshots. CLI 0.10.1 cannot write these for a GeoServer import: the `apply` options that do (`--run-out`, `--source-snapshot` and `--target-snapshot`) are in the CLI's source but in no release yet. Once a release includes them, add the three options to the step 3 command, all together and each to a new path:

<!-- migrate-cli:unreleased -->
```bash
honua-migrate services geoserver apply \
  --honua-url "$HONUA_URL" \
  --honua-api-key-ref env:HONUA_API_KEY \
  --plan geoserver-plan.json \
  --geoserver-password-ref env:GEOSERVER_PASSWORD \
  --acknowledge-apply \
  --output geoserver-apply.json \
  --run-out geoserver-run.json \
  --source-snapshot geoserver-source-snapshot.json \
  --target-snapshot geoserver-target-snapshot.json
```

Then pass the run file as the first argument, not as an option:

```bash
honua-migrate reconcile compare geoserver-run.json \
  --source geoserver-source-snapshot.json \
  --target geoserver-target-snapshot.json \
  --output geoserver-reconciliation.json
```

With 0.10.1, reconcile by hand as described above.

## Troubleshoot

- **A secret reference is rejected** — local Honua authentication requires `env:VARIABLE_NAME`; the GeoServer reference must be a whole `provider:identifier` value that the Honua operator has permitted under `Security__RequestSecretReferences__*`, with a destination binding for the GeoServer origin.
- **The dry run does not complete** — inspect the existing job with `status` or bounded `resume`; do not start another plan until its outcome is understood.
- **Apply refuses the plan** — the plan must contain completed dry-run evidence and an intact canonical digest.
- **Apply reports `manual-review` for a layer** — read the step's message. If the table is missing, copy it into target PostGIS, then create and review a new dry-run plan. For the other reasons, see [step 2](#2-complete-a-dry-run-plan).
- **A style is lossy** — review the diagnostics and the [SLD migration reference](../style/import-sld-styles.md) before accepting the converted style.

More help: [deployment troubleshooting](../deploy/troubleshooting.md).
