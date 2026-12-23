---
type: reference
title: "ADR-0093: Two-step schema migrations"
description: "Every schema change ships as an additive expand step and, at least one release later, a contract step, so any deployment can be reverted without an operator."
---
# ADR-0093: Two-step schema migrations

## Status

Accepted (2026-12-21). Replaces the forward-only rule of 22 November 2026, which offered no
compatibility between a release and the one before it.

## Context

A deployment that turns out to be bad must revert by itself. Reverting starts the previous server
image, but it cannot undo migrations: the database keeps the new schema. If the previous image cannot
use that schema, the only way back is restoring a backup, which needs an operator and loses the
writes made since. During a rolling deployment both versions also serve the same database at once.

## Decision

Every schema change after the baseline in `eng/schema/expand-contract-baseline.txt` ships in two steps.

1. **Expand** adds the new shape. The previous release keeps reading and writing the changed database.
2. **Contract** removes the old shape. It ships at least one release after its expand step, once the
   previous release no longer reads or writes what it removes.

Three checks hold the rule. None can be waived by an annotation or a review comment. The first two run
inside required checks. The third blocks a merge only once branch protection names it.

| Check | Where | What it proves |
|---|---|---|
| Statement rule | `ExpandContractMigrationTests` | A new migration without a contract marker removes, renames, retypes or narrows nothing. |
| Release rule | `scripts/ci/check-migration-numbers.py`, run from trunk | A contract step names an expand migration that is present in a release listed in `eng/schema/released-schemas.v1.json`. |
| Previous image | `PR Gate / Previous image compatibility` | The previous server image starts on the migrated schema, reads and writes a layer, and reads the write back. |

### What an expand step may not contain

- `DROP` of a table, column, index, constraint, default, view, type, routine, trigger or policy, and `TRUNCATE`.
- `RENAME` of anything, `SET SCHEMA`, or a column type change, including a wider type.
- `SET NOT NULL`, or a new required column without a default.
- A new constraint or unique index on columns that already exist.
- `honua:reader-incompatible` or `honua:reader-compatible-from`, which make earlier servers refuse to start.

Dropping an index is included although it breaks no query: a server refuses to start on a removal it
cannot attribute to a released expand step. The statement rule is the server's own
`MigrationSafetyClassifier`, so a change the build accepts is one the previous server accepts.

A new migration must also run after every migration on trunk, so that new and upgraded databases apply them
in the same order. `scripts/ci/check-migration-numbers.py` checks this.

The statement rule reads SQL, not intent. An `UPDATE` that stores a value the previous release cannot
parse, or a replaced function with different behaviour, passes it and can still break that release.
Check those by hand; the previous-image check covers only the paths it exercises. The rule knows existing
columns from `CREATE TABLE` and `ADD COLUMN` in earlier migrations, not from a rename, `LIKE` or a query.

A contract marker is a claim too. The checks prove that the named migration was released, not that it
replaced everything the contract step removes. The review of a contract step must confirm that.

### The previous image

It is the last entry of `eng/schema/released-schemas.v1.json`. While that list is empty it is
`nightly-aot`, the newest trunk commit whose full CI run passed. If the previous image refuses to
start, the check fails. There is no expected refusal. The check loads the seed of the commit that image was
built from, so a change to the current seed cannot affect it.

Publishing a release adds its entry on trunk:

```json
{
  "release": "2026.1-rc.3",
  "serverRevision": "<40-character commit the image was built from>",
  "serverImage": "ghcr.io/honua-io/honua-server@sha256:<digest>"
}
```

Until the first entry exists, no contract step is accepted. The previous-image check fails while a published
release at or above the upgrade floor is missing from the list, so a forgotten entry cannot leave the check
comparing with the nightly image.

### When a contract step applies

A contract step runs when the release that ships it first starts. Two conditions come before that:

1. The release that shipped its expand step is already installed. On an existing database the server
   refuses to run both in one upgrade and changes nothing, so an installation upgrades through each
   release that carries an expand step. A new, empty database applies both at once.
2. That release has been declared good. The server cannot see this. Whoever drives the upgrade must
   not start the next release while they might still revert the current one.

What can be reverted, with an expand step in release N and its contract step in release N+1:

| Deployment | Reverts to | How |
|---|---|---|
| N-1 to N (expand) | N-1 | Start the N-1 image. |
| N to N+1 (contract) | N | Start the N image. It ships the expand step, so it accepts the removal. |
| N+1, back past N | N-1 | Restore the backup taken before the contract step. The N-1 image refuses the schema. |

`Database:MigrationSafety:ContractApplyPolicy` decides who starts a contract step. `Gate`, the server
default, waits for an operator's one-time approval. `Auto` applies it at start-up; an unattended
installation may use it only if it enforces condition 2.

### The upgrade from 2026.1-rc.2

This upgrade cannot revert by image. Migrations before the baseline already removed schema that the
rc.2 server uses: `260_DropRasterDataPayload.sql` declares itself reader-incompatible, and
`242`, `251`, `252`, `263` and `276` are contract migrations that rc.2 refuses. Its only way back is a
tested restore of the snapshot taken before the upgrade. For that reason no release up to rc.2 is
listed as a previous image, and the rule starts with the next migration after the baseline.

## Writing a pair

Replace `layers.legacy_name` with `layers.title`.

**Release N, expand.** Add the column, copy existing values, and keep both columns current while the
previous release may still write only the old one.

```sql
-- 300_AddLayerTitle.sql
ALTER TABLE honua.layers ADD COLUMN IF NOT EXISTS title text;
UPDATE honua.layers SET title = legacy_name WHERE title IS NULL;

CREATE OR REPLACE FUNCTION honua.sync_layer_title() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.title := COALESCE(NEW.title, NEW.legacy_name);
        NEW.legacy_name := COALESCE(NEW.legacy_name, NEW.title);
    ELSIF NEW.title IS DISTINCT FROM OLD.title THEN
        NEW.legacy_name := NEW.title;
    ELSIF NEW.legacy_name IS DISTINCT FROM OLD.legacy_name THEN
        NEW.title := NEW.legacy_name;
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE TRIGGER sync_layer_title BEFORE INSERT OR UPDATE ON honua.layers
    FOR EACH ROW EXECUTE FUNCTION honua.sync_layer_title();
```

The code in release N reads and writes only `title`. If it still wrote both columns, the contract step
would have to wait for release N+2, because release N could not run without the old column.

**Release N+1 or later, contract.** Name the expand migration, and give the review reason that every
removal already needs.

```sql
-- 340_DropLayerLegacyName.sql
-- honua:contract-completes migration=300_AddLayerTitle.sql
-- honua:compatibility-review reason=release N reads and writes only title
DROP TRIGGER IF EXISTS sync_layer_title ON honua.layers;
DROP FUNCTION IF EXISTS honua.sync_layer_title();
ALTER TABLE honua.layers DROP COLUMN IF EXISTS legacy_name;
```

A server accepts a contract step it does not ship only when it ships the named expand migration, from
the same migration directory. Older servers keep refusing with `schema_reader_incompatible`.

To widen a `CHECK` list or change an index, treat the migration that created it as the expand step once
a listed release contains it. Prefer validating open-ended vocabularies in code, where adding a value
needs no schema change.

## Consequences

- A deployment can revert to the previous release without a restore. Reverting further back is not promised.
- The Compose executor and the approved-rollback restore gate still ask for a restore across any contract step.
- A removal takes at least two releases, and the old shape stays in place in between.
- An installation cannot skip a release that carries an expand step a later release completes.
- Migrations up to the baseline are not judged. Crossing one that removed schema still needs the matching backup.
