---
type: reference
title: "ADR-0005: DbUp for Database Migrations"
description: "Uses DbUp embedded SQL scripts for Native AOT-compatible PostgreSQL/PostGIS schema migrations."
---
# ADR-0005: DbUp for Database Migrations

## Status
Accepted

> **Amendment (2026-12-21):** DbUp remains the migration engine on `origin/trunk` (`dbup-postgresql` `7.0.1` in `Directory.Packages.props`, `PostgresDatabaseMigrationRunner.cs`, embedded scripts under `src/Honua.Server/Migrations/`). However, the "forward-only without rollback" mitigation below is **superseded by the 21 Dec 2026 founder rule**: schema changes are two-step expand/contract (additive expand only; no drop, rename, or type narrowing in a single release) and deployments must be revertible. See the separate two-step migration ADR (being added) for the governing rollout and revertibility contract.

## Context
Need a database migration strategy that:
- Works with Native AOT
- Tracks schema versions
- Runs embedded SQL scripts
- Minimal dependencies

Options considered:
- EF Core Migrations
- FluentMigrator
- DbUp
- Raw SQL scripts with manual tracking

## Decision
Use DbUp for database migrations.

**Why DbUp:**
- Lightweight (~10KB)
- Embeds SQL files in assembly
- Tracks versions in `SchemaVersions` table
- AOT compatible (no reflection)
- Simple API

## Consequences

### Positive
- SQL files are explicit and reviewable
- No reflection or code generation
- Works with any SQL (PostGIS functions, etc.)
- Easy to understand migration history

### Negative
- No automatic rollback generation
- Must write forward migrations manually
- No diff-based migration generation

### Mitigation
- Migrations are forward-only. No per-migration rollback scripts or schema downgrade command are shipped.
- Before applying destructive migrations, retain a pre-migration database backup and migration journal. Recover by [restoring that backup](../guides/deploy/backup-and-restore.md), then start a compatible application revision; reverting the application image alone does not undo schema or data changes.
- Prefer additive changes (new columns, tables)
- Use blue-green deployments for major changes
