---
type: guide
title: "Migrate from GeoServices REST"
description: "Use honua-migrate to discover a GeoServices REST FeatureServer or MapServer, create a reviewable plan, apply it with explicit acknowledgement, and monitor the resulting Honua job."
resource: "honua://capability/import.geoservices"
---
# Migrate from GeoServices REST

Use `honua-migrate` to discover a GeoServices REST FeatureServer or MapServer, create a reviewable plan, apply it with explicit acknowledgement, and monitor the resulting Honua job. The service workflow is deliberately staged so discovery and planning cannot mutate either system.

**Prerequisites:** a running Honua server ([quickstart](../../get-started/quickstart.md)), admin credentials ([authentication](../secure/authentication.md)), the `honua-migrate` CLI version 0.10.1 (below), and a GeoServices REST service root ending in `FeatureServer` or `MapServer`.

Install the CLI from its 0.10.1 release. The package index still serves 0.9.1, whose service command has a different name, so `pipx install honua-migrate` does not give you the commands on this page. pipx keeps the CLI isolated, which avoids the [console-script collision](https://github.com/honua-io/honua-migrate/blob/trunk/docs/console-script-collision.md) with `honua-sdk`'s legacy launcher:

```bash
pipx install https://github.com/honua-io/honua-migrate/releases/download/honua-migrate-v0.10.1/honua_migrate-0.10.1-py3-none-any.whl
honua-migrate services geoservices-rest --help
```

Set the Honua connection once. The CLI reads these values without writing them to artifacts:

```bash
export HONUA_URL=https://honua.example.com
export HONUA_API_KEY=your-admin-api-key
export GEOSERVICES_REST_SERVICE=https://gis.example.com/rest/services/Public/Parcels/FeatureServer
```

## 1. Assess with read-only discovery

```bash
honua-migrate services geoservices-rest discover "$GEOSERVICES_REST_SERVICE" \
  --output geoservices-rest-discovery.json
```

`discover` reads the source and emits a versioned, credential-free artifact. For a secured source, pass a server-side secret reference such as `--token-secret-ref env:GEOSERVICES_REST_TOKEN`; the reference is not retained in the artifact. Honua resolves it, so the variable must be set in the server environment and an operator entry under `Security__RequestSecretReferences__*` must permit it, for example `Security__RequestSecretReferences__AllowedEnvironmentVariables__0=GEOSERVICES_REST_TOKEN` ([References supplied in a request](../deploy/configuration.md#references-supplied-in-a-request)). No reference is permitted by default. Queued imports of a secured source accept only secret references. On an AWS Launch Stack install the stack permits Secrets Manager secrets whose names start with the stack output `ConnectionSecretPrefix` (`honua/<installation-id>/connections/`) and lets the server read them; pass `aws:secretsmanager:` followed by the secret's full name. Store the source token there and pass that reference, or add an entry for the variable you use. The operator must also bind the reference to the source's origin under `Security__RequestSecretReferences__DestinationBindings__*`, on every install.

Review the discovered layers, fields, spatial references, relationships, styles, attachments, and unsupported capabilities before planning. The current command works on one service root at a time; organization-wide Portal content assessment remains a separate inventory workflow.

## 2. Create and verify a plan

Create one plan per source layer:

```bash
honua-migrate services geoservices-rest plan "$GEOSERVICES_REST_SERVICE" \
  --layer-id 0 \
  --table-name parcels \
  --service-name parcels \
  --target-srid 4326 \
  --output parcels-plan.json

honua-migrate plan verify parcels-plan.json
```

Planning is local and does not contact either server. The plan is a shared v1 migration contract with a canonical digest. Review table and service names, the target SRID, overwrite behavior, query filters, output fields, and auto-publish behavior before applying it. Existing output files are rejected unless you intentionally pass `--force`.

The current GeoServices REST service command creates a single-layer plan. A multi-layer batch command is not exposed yet; keep multiple plans under the same change record and apply them in dependency order.

## 3. Apply the reviewed plan

```bash
honua-migrate services geoservices-rest apply parcels-plan.json \
  --yes \
  --output parcels-apply.json
```

`--yes` is required before the CLI resolves credentials, reads the plan, or contacts Honua. For a secured source, repeat the server-side token reference with `--token-secret-ref env:GEOSERVICES_REST_TOKEN`. The command never retries the mutation automatically. Record the returned job ID from `parcels-apply.json`.

## 4. Monitor the job

```bash
export JOB_ID=the-job-id-from-apply

honua-migrate services geoservices-rest status "$JOB_ID" --output parcels-status.json
honua-migrate services geoservices-rest resume "$JOB_ID" \
  --max-wait 600 \
  --output parcels-terminal.json
honua-migrate services geoservices-rest list --output geoservices-rest-jobs.json
```

`status`, `list`, and `resume` are read-only. `resume` only polls the existing job and never requeues it. Cancellation is a separate mutation and requires acknowledgement:

```bash
honua-migrate services geoservices-rest cancel "$JOB_ID" --yes
```

## 5. Reconcile the result

Inspect the published target with the JavaScript SDK's `honua` CLI:

> `honua` here is the JavaScript SDK's CLI, which is the one with `query`. Install it with
> `npm i -g @honua/sdk-js`, or run it ad hoc as `npx -p @honua/sdk-js honua …` — the `-p`
> matters, because npx otherwise looks for a binary named `sdk-js`. The PyPI `honua-sdk`
> distribution installs an executable with the same name and no `query` subcommand, so on a
> machine with both, prefer the `npx -p` form.

```bash
export HONUA_BASE_URL="$HONUA_URL"
honua services
honua layers parcels
LAYER_ID=1  # replace with a layer id from the list above; Honua assigns its own layer ids, so the source layer number does not carry over
honua query "parcels/$LAYER_ID" --count
honua query "parcels/$LAYER_ID" --limit 5 --format geojson
```

Compare those results with the source inventory and another source-native client. Check feature counts, schemas, extents, representative records, relationships, and metadata before cutover.

### Read the fidelity verdict

Every import job carries a `fidelityVerdict` alongside its status. The status says whether the job
finished; the verdict says whether the migrated layer is equivalent to the source. Read the verdict,
not the status, before you cut over:

| Verdict | Meaning | What to do |
|---|---|---|
| `full-fidelity` | Every required check ran and passed. | Safe to proceed to cutover. |
| `unverified` | Nothing blocking was found, but at least one required check did not run. | Treat parity as unproven. Check `fidelityDifferences` for which check was skipped and verify that construct by hand. |
| `incomplete` | A blocking difference was found: dropped records, missing attachments, an omitted relationship, or a schema/metadata mismatch between source and target. | The job reports `needs-review` and is not a successful migration. Fix the cause and re-import. |

`fidelityDifferences` lists the actionable per-resource findings behind the verdict, each with a
stable `code`, the affected `subject`, and the `expected` and `actual` values. Attachments and
relationships are reconciled on their own evidence, so a layer whose feature counts match can still
be `incomplete` because its attachments or relationship classes did not survive the import.

A skipped check is never treated as a passing check. An import run on a deployment without the
catalog read-back seam, for example, completes as `unverified` rather than `full-fidelity`, because
counts can match while the schema is wrong.

A job routed to review keeps its `needs-review` status, `fidelityVerdict` and `fidelityDifferences`
when it finishes, so the evidence is still there when you come back to it.

#### Replacements, retries and live sources

- **Replacing a table keeps the old one until the end.** A job with `overwriteExisting` loads into a
  staging table and swaps it in only after the last page, so the existing table stays readable
  during the transfer. If records fail to load, or the job is cancelled or its worker stops, the
  existing table is left unchanged and the staging table is discarded.
- **Dependent database objects are retained.** Replacement is refused when views, materialized views,
  foreign keys, or other external objects depend on the existing target. Remove or migrate those
  dependencies explicitly before retrying; the import does not delete them.
- **A table stays with the service that publishes it.** A job that publishes into a different service is
  refused with `import.target_published_elsewhere` and changes neither the rows nor the published layer.
- **A layer that cannot be published is not imported.** A job with `autoPublish` is refused with
  `import.publication_refused` when no layer can be published from it: it names no service, or the service
  belongs to another namespace. Both are checked before features are read. A replacement whose rows the service
  cannot serve, or that holds no rows, is refused with the same code before anything is committed, and the
  existing rows are kept.
- **A published layer follows its table, with or without `autoPublish`.** Replacing the rows of a table that a
  layer already publishes is refused with `import.publication_refused` when the layer's key column repeats or is
  empty, the coordinate system changes, or the layer belongs to another tenant. With `autoPublish`, the layer's
  fields and geometry type are then rewritten to match the new table. Without it, the replacement is also refused
  when a field the layer serves is missing or changes type, or the geometry type changes. New columns
  in the source become fields of the layer. Imported attachments follow the new object IDs when the replacement
  comes from the same service URL and layer. Attachments imported from another source, or whose feature is not in
  the replacement, are detached from all features. With
  `autoPublish` that covers only the layer the job publishes, not other layers on the same table, and a job that
  is recovered after a server stop does not update attachment links. The layer
  is refreshed from the new rows; the table already holds them if only that refresh fails. The job then ends with
  `import.published_layer_not_refreshed` without `autoPublish`, or when it is recovered after a server stop, and
  reports a warning otherwise. The refresh also runs when an `autoPublish` job is cancelled after its rows are
  committed, or cannot publish. Layers without geometry follow the same rules.
- **An incomplete read replaces nothing.** When the source returns fewer features than it reports, or returns
  none without reporting a count, a replacement fails with `import.source_incomplete` and the existing rows are
  kept. A first import fails with the same code, and creates no table, when the source repeats a page or returns
  only some of the object IDs in a request.
- **One writer per table.** A second job aimed at a table that another import is writing fails
  immediately and changes nothing. Retry it after the first job finishes.
- **No silent overwrite.** A job without `overwriteExisting` fails when the table already exists.
  That includes a job restarted after its data was committed; the existing table holds the result of
  that earlier run.
- **Source reads are not a snapshot.** The import counts the source, with its `whereClause`
  applied, before the first page and after the last one (object-ID window imports compare the
  object-ID sets). A difference is the blocking `fidelity.source.changed-during-transfer`; a count
  that could not be read is `fidelity.source.snapshot-unverified`. Edits that change attribute
  values without adding or removing records are not detected, so import from a quiescent source
  when you need a point-in-time copy.
- **Filtered imports are reconciled against the filtered source**, not the layer's total count.
  A null or invalid source geometry that is still missing or invalid on the target stays on the
  geometry probe as an inherited source defect. A well-formed target geometry in its place is
  `fidelity.geometry.source-not-repaired` (unverified): not transfer loss and not a successful repair.
  When a layer exceeds the 10,000-page geometry scan cap, the remaining features are not inspected
  and the verdict reports `fidelity.geometry.scan-capped` (unverified) while the count probe still
  compares the full row counts.
- **Batch layers keep one job identity.** Each layer of a batch run gets a job ID derived from the
  run and its position, so advancing a batch again never queues a second import of a layer that is
  already queued or running.

#### Service imports

A batch migration run imports a whole footprint of layers and applies the manifest relationships
after every layer has published. The run carries its own service-level `fidelityVerdict`, and each
child layer carries the verdict its import job reported. The service is `full-fidelity` only when
every layer is `full-fidelity` and every requested relationship reached the target:

| Difference code | Severity | Cause |
|---|---|---|
| `fidelity.service.layer-incomplete` | blocking | A layer failed, was cancelled, never ran, or was routed to review. |
| `fidelity.service.layer-unverified` | unverified | A layer completed without proving parity. Check that layer's own `fidelityDifferences`. |
| `fidelity.relationship.omitted` | blocking | Relationship apply deferred a relationship (composite, many-to-many, or unresolved keys). |
| `fidelity.relationship-apply.not-executed` | blocking | Relationship apply was requested but never ran, for example because the manifest could not be parsed. |

A run with a blocking difference and no failed or cancelled layer reports `needs-review` rather than
`succeeded`, even when every layer imported cleanly.

Every layer in a batch run is published into its target service. When a layer's records import but its
publish does not complete, that layer's job carries the blocking `fidelity.publish.not-completed` and is
routed to review, so the service reports `fidelity.service.layer-incomplete` for it. A nonspatial table
is the common case today: its rows import, but a table without a geometry column cannot yet be
published.

#### Account for every construct before apply

Pass the service's scan manifest as `manifestBody` when you start a batch run. Before any layer is
queued, the run accounts for every construct the scan discovered against the layers you selected, using
the versioned construct matrix (`matrixVersion`, currently `2026.1`). The matrix covers the service
type, every queryable layer and nonspatial table, identities, geometry and CRS, fields and domains,
subtypes, relationships, attachments, renderers and label classes, time metadata, and published edit
behavior. Each construct names the check that verifies it after apply. Label classes are on that
list because the scan records them as diagnostics. Migration does not generate or paint them: a
simple field token is classified `automated`, so accounting can report disposition `migrated`, but
apply does not write a label style or FeatureServer `labelingInfo`. An operator can still store an
author-supplied `drawingInfo`, and FeatureServer returns that document unchanged, including
`labelingInfo`. See
[Feature labeling is not served](../style/style-maps.md#feature-labeling-is-not-served).

The run returns the result as `constructAccounting` as soon as it starts. Each entry maps a source
construct to its target table and gives its disposition:

- `migrated`: the import carries the construct automatically.
- `review`: the construct is captured for an operator to confirm.
- `blocker`: the construct is not supported.
- `unselected`: the scan discovered the construct, but its layer or table is not in the selection.
- `undiscovered`: you selected a layer or table that the scan never saw.

The accounting differences fold into the run's `fidelityVerdict` when it finishes:

| Difference code | Severity | Cause |
|---|---|---|
| `fidelity.service.resource-unselected` | blocking | A layer or table the scan discovered is not in the selection. |
| `fidelity.service.resource-undiscovered` | blocking | A selected layer or table is not in the scan manifest. |
| `fidelity.service.type-unsupported` | blocking | The source is not a FeatureServer or MapServer. |
| `fidelity.construct.unsupported` | blocking | A selected construct is unsupported, for example a multipatch geometry or a VBScript label class. |
| `fidelity.construct.review-required` | unverified | A selected construct needs operator review, for example subtypes, renderers, time metadata, or a composite relationship. |
| `fidelity.construct-accounting.not-executed` | unverified | The run had no readable scan manifest, so nothing was accounted for. |

Set `requireFullFidelity` to refuse a selection that is already known to fall short. The start request
then returns `422 Unprocessable Entity` with the `constructAccounting` that blocked it, and creates no
run. It refuses when any blocking difference is found, or when there is no readable manifest to account
from. Constructs that only need review do not block the start, but the run can finish no better than
`unverified` until an operator confirms them.

The runtime-neutral `honua-migrate reconcile compare` command exists for a durable `MigrationRun` plus portable source and target snapshots. The GeoServices REST service adapter does not yet emit that run/snapshot bundle, so this guide does not present a command that would fail. Automated reconciliation remains deferred until that adapter is wired.

## 6. Repoint clients

Existing clients that support GeoServices REST can retain their workflow and replace only the service URL. Confirm client-specific configuration and authentication behavior before cutover.

## Cutover checklist

Record an explicit state (`pass`, `fail`, `unknown`, or `not-applicable`) and evidence for each item:

| Item | Evidence required |
|---|---|
| Inventory confirmed | Source owner reviewed discovery scope and authentication posture. |
| Plans reviewed | Target names, filters, styles, unsupported items, and overwrite choices were approved. |
| Jobs completed | Every apply job reached a terminal state and its artifact was retained. |
| Parity reviewed | Counts, schemas, extents, samples, relationships, and metadata were compared. |
| Known gaps accepted | Every failed or unknown check has a remediation, waiver, or deferral. |
| Rollback prepared | Database restore point, traffic switchback, cache purge, escalation contact, and decision owner are documented. |

Run a pilot subset first. Move production traffic only when the latest evidence has no unaccepted failures.

## Troubleshoot

- **The service URL is rejected** — use a credential-free HTTPS service root ending in `FeatureServer` or `MapServer`. Plain HTTP, layer URLs, URL userinfo, query strings (including `?f=json`), and fragments are rejected.
- **The source needs a token** — configure the secret in the Honua environment and pass only its `env:VARIABLE_NAME` reference.
- **The secret reference is not permitted or could not be resolved** — the Honua operator must permit the reference under `Security__RequestSecretReferences__*` ([References supplied in a request](../deploy/configuration.md#references-supplied-in-a-request)) with a destination binding for the source's origin, and the variable must be set in the server environment. Nothing is permitted by default.
- **Apply refuses to run** — verify the plan digest, ensure the output path does not already exist, and add `--yes` only after review.
- **A job is still running** — use `resume` with a bounded `--max-wait`; it monitors the existing job without replaying the import.
- **Counts match but a client operation fails** — check the operation in the [GeoServices parity reference](../../reference/compatibility/geoservices-parity.md).

More help: [deployment troubleshooting](../deploy/troubleshooting.md).
