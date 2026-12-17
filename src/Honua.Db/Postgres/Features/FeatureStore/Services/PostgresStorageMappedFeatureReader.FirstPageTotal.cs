// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A first viewport page that fills needs the exact total as well. Reading the page and then counting
// scans the matching rows twice. One statement can instead collect the matching keys once, count them,
// and join the first page of keys back to the table. On 100,000 points a 100-row page of 7,603 matches
// took 6.0 ms as page plus count and 3.3 ms in one pass, under both generic and custom plans.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    private const string MatchedTotalColumn = "__honua_matched_total";

    // The matching keys are held in memory for the statement. Beyond this many the scan stops and
    // the page falls back to the separate page and count, which never materialize keys.
    internal const int MaxFirstPageTotalMatches = 100_000;

    private static readonly TimeSpan KeyIndexProbeLifetime = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, KeyIndexProbe> KeyIndexProbes = new(StringComparer.Ordinal);

    // The smallest viewport, per source table and filter SRID, whose matches went over the key
    // budget. A viewport at least that large skips the combined statement for a while instead of
    // collecting 100,001 keys only to discard them on every request.
    private static readonly TimeSpan OverBudgetLifetime = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, OverBudgetViewport> OverBudgetViewports = new(StringComparer.Ordinal);

    // Both dictionaries live for the process. Sources come and go, so past this many entries the
    // expired ones are dropped, and everything is dropped if that is not enough: an entry only
    // saves a catalog probe or one over-budget scan.
    internal const int MaxRememberedSources = 4096;

    internal static void DropExpired<T>(
        ConcurrentDictionary<string, T> remembered, Func<T, long> rememberedAt, TimeSpan lifetime)
    {
        if (remembered.Count <= MaxRememberedSources)
        {
            return;
        }

        var now = Environment.TickCount64;
        foreach (var entry in remembered)
        {
            if (now - rememberedAt(entry.Value) >= lifetime.TotalMilliseconds)
            {
                remembered.TryRemove(entry);
            }
        }

        if (remembered.Count > MaxRememberedSources)
        {
            remembered.Clear();
        }
    }

    private readonly record struct OverBudgetViewport
    {
        public required double Area { get; init; }

        public required long SeenAt { get; init; }
    }

    // PostgreSQL costs the materialized keys high enough to compile the statement, which took longer
    // than running it (256 ms against 47 ms for 100,000 matches).
    private static readonly ScopedPlannerStatement FirstPageTotalPlan = new(
        SerialCountPlanWithoutJit.Settings, "SELECT ALL /* honua:first-page-total */");

    private const string UniqueKeyIndexSql = """
        SELECT EXISTS (
            SELECT 1 FROM pg_catalog.pg_index key_index
            JOIN pg_catalog.pg_attribute key_column
              ON key_column.attrelid = key_index.indrelid AND key_column.attnum = key_index.indkey[0]
            WHERE key_index.indrelid = pg_catalog.to_regclass($1)
              AND key_index.indisunique AND key_index.indisvalid AND key_index.indisready
              AND key_index.indnkeyatts = 1 AND key_index.indpred IS NULL AND key_index.indexprs IS NULL
              AND key_column.attname = $2 AND key_column.attnotnull)
        """;

    private readonly record struct KeyIndexProbe
    {
        public required bool HasUniqueKey { get; init; }

        public required long CheckedAt { get; init; }
    }

    private bool CanReadFirstPageWithTotal(FeatureQuery query, NpgsqlConnectionLease connection) =>
        connection.Transaction is null &&
        query.Offset.GetValueOrDefault() == 0 &&
        ShouldUseSerialSpatialPlan(query) &&
        !query.IncludeReadStateToken &&
        query.SpatialFilter is { ReturnDistance: false } viewport &&
        TryGetSmallintComparison(query) is null &&
        !IsKnownOverBudget(viewport);

    private string OverBudgetKey(SpatialFilter viewport) => string.Create(
        CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}|{viewport.Srid}");

    private static double ViewportArea(SpatialFilter viewport) =>
        (viewport.EnvelopeMaxX.GetValueOrDefault() - viewport.EnvelopeMinX.GetValueOrDefault()) *
        (viewport.EnvelopeMaxY.GetValueOrDefault() - viewport.EnvelopeMinY.GetValueOrDefault());

    private bool IsKnownOverBudget(SpatialFilter viewport) =>
        OverBudgetViewports.TryGetValue(OverBudgetKey(viewport), out var known) &&
        Environment.TickCount64 - known.SeenAt < OverBudgetLifetime.TotalMilliseconds &&
        ViewportArea(viewport) >= known.Area;

    // Density varies across a table, so this only ever lowers the remembered area within its lifetime.
    private void RememberOverBudget(SpatialFilter viewport)
    {
        var now = Environment.TickCount64;
        var seen = new OverBudgetViewport { Area = ViewportArea(viewport), SeenAt = now };
        OverBudgetViewports.AddOrUpdate(
            OverBudgetKey(viewport),
            seen,
            (_, known) => now - known.SeenAt < OverBudgetLifetime.TotalMilliseconds && known.Area < seen.Area
                ? known with { SeenAt = now }
                : seen);
        DropExpired(OverBudgetViewports, static known => known.SeenAt, OverBudgetLifetime);
    }

    // Returns null when the caller must read the page and count separately.
    private async Task<QueryResult<Feature>?> TryReadFirstPageWithTotalAsync(
        FeatureQuery query, NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        if (!await HasUniqueKeyIndexAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var options = new FeatureReadOpenOptions(
                FeatureReadPagingMode.FirstPageWithTotal, FeatureReadPlanMode.AllowSerial, connection);
            await using var session = await OpenFeatureReadSessionAsync(query, options, cancellationToken).ConfigureAwait(false);
            using var rows = await ReadFeatureRowsAsync(session, maxServedRows: null, cancellationToken).ConfigureAwait(false);
            var total = session.MatchedTotal.GetValueOrDefault();
            if (!IsExactFirstPage(query, rows.Count, total))
            {
                return null;
            }

            ReportOmittedGeometries(session.OmittedGeometryCount, query);
            return rows.Count == 0
                ? QueryResult<Feature>.Empty()
                : QueryResult<Feature>.Create(total, rows.ToImmutable(rows.Count), rows.Count < total);
        }
        catch (PostgresException exception) when (
            !cancellationToken.IsCancellationRequested && IsNativeCachedResultTypeChange(exception))
        {
            // Source DDL left a stale prepared statement on this connection. Clear it here, or every
            // later first page on the connection would fail once before falling back.
            Honua.Db.Postgres.Features.Infrastructure.Caching.PostgresCachedPlanHealer.HealConnection(
                connection.Connection, _planHealContext, "storage_mapped_select");
            return null;
        }
    }

    // The key index can be dropped or replaced inside the probe lifetime. A page that is not
    // exactly the first rows of the counted matches is discarded instead of being trusted.
    private bool IsExactFirstPage(FeatureQuery query, int rowCount, long total)
    {
        if (total > MaxFirstPageTotalMatches)
        {
            RememberOverBudget(query.SpatialFilter.GetValueOrDefault());
            return false;
        }

        return rowCount == Math.Min(total, query.Limit.GetValueOrDefault());
    }

    // Joining keys back is only exact, and only cheap, through a unique index on a non-null key.
    // Views and tables without one keep the separate page and count.
    private async Task<bool> HasUniqueKeyIndexAsync(NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}|{_mapping.PrimaryKeyColumn}");
        var now = Environment.TickCount64;
        if (KeyIndexProbes.TryGetValue(key, out var probe) && now - probe.CheckedAt < KeyIndexProbeLifetime.TotalMilliseconds)
        {
            return probe.HasUniqueKey;
        }

        await using var command = new NpgsqlCommand(UniqueKeyIndexSql, connection.Connection);
        command.Parameters.AddWithValue(_qualifiedTableName);
        command.Parameters.AddWithValue(_mapping.PrimaryKeyColumn);
        var hasUniqueKey = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        KeyIndexProbes[key] = new KeyIndexProbe { HasUniqueKey = hasUniqueKey, CheckedAt = now };
        DropExpired(KeyIndexProbes, static known => known.CheckedAt, KeyIndexProbeLifetime);
        return hasUniqueKey;
    }

    private SqlBuilder BuildSessionSelect(FeatureQuery query, FeatureReadPagingMode paging) =>
        paging == FeatureReadPagingMode.FirstPageWithTotal
            ? BuildFeatureSelectCore(query, (FeatureSelectProjection.FirstPageWithTotal, ProbeLimit: false), comparison: null)
            : BuildFeatureSelect(query, paging == FeatureReadPagingMode.ProbeNextPage);

    private readonly record struct PagedSourceColumns(IReadOnlyList<string> Columns, IReadOnlyList<string> OuterOrder);

    // Every filter runs inside the key scan, exactly as it does for the separate page and count.
    private void AppendFirstPageWithTotalSource(SqlBuilder sql, FeatureQuery query, PagedSourceColumns page)
    {
        var source = BuildFeatureSource(query, sql);
        sql.Append(CultureInfo.InvariantCulture,
            $" FROM (WITH matched AS MATERIALIZED (SELECT {_primaryKeyColumn} FROM {source}");
        AppendFilter(sql, query);
        sql.Append(CultureInfo.InvariantCulture, $"""
             LIMIT {MaxFirstPageTotalMatches + 1})
            SELECT {string.Join(", ", page.Columns)}, (SELECT COUNT(*) FROM matched) AS {MatchedTotalColumn}
            FROM {source} JOIN (SELECT {_primaryKeyColumn} FROM matched ORDER BY {_primaryKeyColumn} ASC
            """);
        AppendPagination(sql, query);
        sql.Append(CultureInfo.InvariantCulture,
            $") AS page_keys USING ({_primaryKeyColumn})) AS page_source ORDER BY {string.Join(", ", page.OuterOrder)}");
    }

    private static void ReadMatchedTotal(FeatureReadSession session, NpgsqlDataReader reader)
    {
        if (session.MatchedTotal is 0)
        {
            session.MatchedTotal = reader.GetInt64(reader.GetOrdinal(MatchedTotalColumn));
        }
    }
}
