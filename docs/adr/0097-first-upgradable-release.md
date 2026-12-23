---
type: reference
title: "ADR-0097: The first upgradable release"
description: "2026.1-rc.3 is the first release that can be upgraded; the server refuses a database last written by an earlier one."
---
# ADR-0097: The first upgradable release

## Status

Accepted (2026-12-22). Replaces the section "The upgrade from 2026.1-rc.2" in
[ADR-0093](0093-two-step-schema-migrations.md); the rest of that record stands.

## Context

ADR-0093 makes upgrades revertible from its baseline onward. The migrations before the baseline remove
schema that 2026.1-rc.2 uses, so an upgrade from that release could only be undone by restoring a snapshot.
2026.1-rc.2 has no installations to preserve.

## Decision

2026.1-rc.3 is the first release that can be upgraded. An installation of any earlier release is replaced by a
new one.

The server refuses an older database before it changes anything, at startup and in migrate-only mode. The
`upgradeFloor` entry in `eng/schema/released-schemas.v1.json` names the migration such a database lacks: the
newest server migration in the ADR-0093 baseline. A database without any server migration is a new
installation and is not refused.

## Consequences

- No upgrade or snapshot restore from 2026.1-rc.2 is offered or tested.
- A development database older than the floor is refused too.
- Upgrade tests start at 2026.1-rc.3. Until a later release exists they have no earlier release to start from.
- The floor moves only when support for upgrading from a release ends.
