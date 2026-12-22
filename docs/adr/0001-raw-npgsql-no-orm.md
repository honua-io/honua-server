---
type: reference
title: "ADR-0001: Raw Npgsql over ORM/Dapper"
description: "Uses raw Npgsql (ADO.NET) for PostgreSQL/PostGIS access to preserve Native AOT compatibility and direct SQL control."
---
# ADR-0001: Raw Npgsql over ORM/Dapper

## Status
Accepted

> **Amendment (2026-12-21):** Decision stands on `origin/trunk` (`Directory.Packages.props` pins `Npgsql` and `Npgsql.OpenTelemetry` `10.0.1` targeting `net11.0` per `Directory.Build.props`, with no Entity Framework Core or Dapper references). The "greenfield MVP" framing and "Npgsql v8+" note below reflect the original decision date.

## Context
The greenfield MVP needs a data access strategy for PostgreSQL/PostGIS. Options considered:
- Entity Framework Core
- Dapper
- Raw Npgsql (ADO.NET)

Key constraints:
- Native AOT compatibility required for fast cold starts
- PostGIS spatial operations need direct SQL control
- Minimal dependencies preferred

## Decision
Use raw Npgsql (ADO.NET) for all database access.

**Rejected alternatives:**
- **EF Core**: Heavy (~50 dependencies), reflection-based, poor AOT support, abstracts away PostGIS functions
- **Dapper**: Source generators exist but immature; adds dependency for minimal benefit over raw ADO.NET

## Consequences

### Positive
- Full AOT compatibility (Npgsql v8+ supports AOT)
- Direct control over SQL, critical for PostGIS spatial functions
- Zero ORM abstraction overhead
- Minimal dependency footprint
- Explicit query construction prevents N+1 and other ORM pitfalls

### Negative
- More verbose code (no automatic mapping)
- Manual parameter binding
- No change tracking (must implement if needed)
- Developers must write SQL

### Mitigation
- Use records and helper methods for common mapping patterns
- Centralize query building in dedicated classes
- Parameterized queries via NpgsqlParameter for safety
