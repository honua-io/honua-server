// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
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

    private static readonly string PrimaryKeyProbeSql = "SELECT " + PrimaryKeyExistsSql("$1", "$2");

    private readonly record struct KeyIndexProbe
    {
        public required bool HasPrimaryKey { get; init; }

        public required long CheckedAt { get; init; }
    }

    private bool CanReadFirstPageWithTotal(FeatureQuery query, NpgsqlConnectionLease connection) =>
        connection.Transaction is null &&
        query.Offset.GetValueOrDefault() == 0 &&
        !query.IncludeReadStateToken &&
        (CanSharePointMatches(query) || CanShareFilteredMatches(query)) &&
        CanUsePrimaryKeyPaging() && !MapsMatchedTotalColumn();

    private bool CanSharePointMatches(FeatureQuery query) =>
        ShouldUseSerialSpatialPlan(query) &&
        // A short first page already proves its total. For very small native windows avoid
        // materializing and rejoining keys. A full page still gets the ordinary exact count.
        !CanReuseTinyPointPlan(query) &&
        query.SpatialFilter is { ReturnDistance: false } viewport &&
        TryGetSmallintComparison(query) is null &&
        !IsKnownOverBudget(viewport);

    // With requests queued, share the expensive exact predicate between page and count.
    // The expression only selects the plan. AppendFilter still applies the entire secured query.
    private bool CanShareFilteredMatches(FeatureQuery query) =>
        query.SqlFilter?.SourceExpression is { } expression &&
        _preferSerialBoundedSpatialReads is not false && _preferSerialSourceSpatialCounts is not false &&
        IsLineOrPolygonSource() && _layerDiscriminatorColumn is null && CanUseScopedSpatialPlan(query) &&
        query.Limit is > 0 and <= MaxAutomaticSerialCountLimit && query.StatementBudget is null &&
        string.IsNullOrWhiteSpace(query.Where) && query.TextSearch is null && query.TemporalFilter is null &&
        query.ObjectIds is null && query.AfterFeatureId is null && query.TopFilter is null && HasDefaultPlannerOrder(query) &&
        IsSharedSpatialPredicate(query, expression) && IsAdmissionSaturated() && !IsKnownOverBudget(null);

    private static bool IsSharedSpatialPredicate(FeatureQuery query, FilterExpression expression) => expression switch
    {
        SpatialPredicate { Operator: SpatialOperator.Intersects, Left: PropertyReference, Right: GeometryLiteral } =>
            query.SpatialFilter is null,
        BinaryExpression
        {
            Left: FunctionCall { FunctionName: var name },
            Operator: BinaryOperator.LessThanOrEqual,
            Right: Literal
        } => name.Equals("ST_Distance", StringComparison.OrdinalIgnoreCase) &&
             query.SpatialFilter is { ReturnDistance: false } && HasSimpleViewport(query),
        _ => false
    };

    private bool CanReadUnfilteredPageWithTotal(FeatureQuery query, NpgsqlConnectionLease connection) =>
        connection.Transaction is null && System.Transactions.Transaction.Current is null &&
        query.SpatialFilter is null && HasOnlySpatialPredicate(query) && _layerDiscriminatorColumn is null &&
        query.Limit is > 0 and <= MaxKeySeekPageSize &&
        (query.Offset is > 0 || (query.Offset.GetValueOrDefault() == 0 && IsAdmissionSaturated())) &&
        !query.Distinct && query.StatementBudget is null && !query.IncludeReadStateToken &&
        query.VersionContext is not { IsDefault: false } && HasDefaultPlannerOrder(query) &&
        _resource.ReadGeometryType() == MetadataV2GeometryType.Point &&
        CanUsePrimaryKeyPaging() && !MapsMatchedTotalColumn();

    // Only filtered first pages materialize and rejoin matching keys.
    private static bool UsesMatchedKeys(FeatureQuery query) =>
        query.SpatialFilter is not null || query.SqlFilter is not null;

    // The count and the physical page columns share the same projection.
    private bool MapsMatchedTotalColumn() =>
        _mapping.PrimaryKeyColumn.Trim() == MatchedTotalColumn ||
        _mapping.GeometryColumn?.Trim() == MatchedTotalColumn ||
        _mapping.AttributesColumn?.Trim() == MatchedTotalColumn ||
        _resource.SchemaFields.Any(static field => SourceColumnOf(field) == MatchedTotalColumn);

    // Filtered shapes have no comparable viewport area. Cool down that source separately.
    private string OverBudgetKey(SpatialFilter? viewport) => string.Create(
        CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}|{viewport?.Srid}");

    private static double ViewportArea(SpatialFilter? viewport) => viewport is { } bounds
        ? (bounds.EnvelopeMaxX.GetValueOrDefault() - bounds.EnvelopeMinX.GetValueOrDefault()) *
          (bounds.EnvelopeMaxY.GetValueOrDefault() - bounds.EnvelopeMinY.GetValueOrDefault())
        : 0;

    private bool IsKnownOverBudget(SpatialFilter? viewport) =>
        OverBudgetViewports.TryGetValue(OverBudgetKey(viewport), out var known) &&
        Environment.TickCount64 - known.SeenAt < OverBudgetLifetime.TotalMilliseconds &&
        ViewportArea(viewport) >= known.Area;

    // Density varies across a table, so this only ever lowers the remembered area within its lifetime.
    private void RememberOverBudget(SpatialFilter? viewport)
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
    private async Task<QueryResult<Feature>?> TryReadPageWithTotalAsync(
        FeatureQuery query, NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        if (!await HasPrimaryKeyAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            await using var session = await OpenPageWithTotalAsync(query, connection, cancellationToken).ConfigureAwait(false);
            using var rows = await ReadFeatureRowsAsync(session, maxServedRows: null, cancellationToken).ConfigureAwait(false);
            var offset = query.Offset.GetValueOrDefault();
            var total = TotalOf(query, session, rows.Count);
            if (!IsExactPage(query, rows.Count, total))
            {
                return null;
            }

            ReportOmittedGeometries(session.OmittedGeometryCount, query);
            var page = QueryResult<Feature>.Create(total, rows.ToImmutable(rows.Count), (long)offset + rows.Count < total);
            RememberLastTotal(query, ScannedRows(session.TotalBasis, total));
            await RememberPageTotalAsync(session, connection, cancellationToken).ConfigureAwait(false);
            return page;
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

    private async Task<FeatureReadSession> OpenPageWithTotalAsync(
        FeatureQuery query, NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        var plan = UsesMatchedKeys(query) ? FeatureReadPlanMode.AllowSerial : FeatureReadPlanMode.Default;
        var options = new FeatureReadOpenOptions(FeatureReadPagingMode.PageWithTotal, plan, connection)
        {
            SkippedRows = await FindSkippedRowsAsync(connection, query, cancellationToken).ConfigureAwait(false)
        };
        return await OpenFeatureReadSessionAsync(query, options, cancellationToken).ConfigureAwait(false);
    }

    private long TotalOf(FeatureQuery query, FeatureReadSession session, int rowCount) =>
        query.Offset.GetValueOrDefault() == 0 && !UsesMatchedKeys(query) && rowCount < query.Limit.GetValueOrDefault()
            ? rowCount
            : session.MatchedTotal.GetValueOrDefault();

    private bool IsExactPage(FeatureQuery query, int rowCount, long total)
    {
        if (!UsesMatchedKeys(query))
        {
            // An empty later page carries no count. Let the ordinary path resolve that case.
            var offset = query.Offset.GetValueOrDefault();
            return (offset == 0 || rowCount > 0) && rowCount == Math.Min(total - offset, query.Limit.GetValueOrDefault());
        }

        if (total > MaxFirstPageTotalMatches)
        {
            RememberOverBudget(_resource.ReadGeometryType() == MetadataV2GeometryType.Point ? query.SpatialFilter : null);
            return false;
        }

        // No rows can mean an empty viewport or a failed live key check. The ordinary page
        // resolves both cases and proves a short page's total without a separate count.
        return rowCount > 0 && rowCount == Math.Min(total, query.Limit.GetValueOrDefault());
    }

    // Skip the combined statement on views and other ineligible sources. A cached positive
    // only permits an attempt, since the key can change before the page is read.
    private async Task<bool> HasPrimaryKeyAsync(NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}|{_mapping.PrimaryKeyColumn}");
        var now = Environment.TickCount64;
        if (KeyIndexProbes.TryGetValue(key, out var probe) && now - probe.CheckedAt < KeyIndexProbeLifetime.TotalMilliseconds)
        {
            return probe.HasPrimaryKey;
        }

        await using var command = new NpgsqlCommand(PrimaryKeyProbeSql, connection.Connection);
        command.Parameters.AddWithValue(_qualifiedTableName);
        command.Parameters.AddWithValue(_mapping.PrimaryKeyColumn.Trim());
        var hasPrimaryKey = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        KeyIndexProbes[key] = new KeyIndexProbe { HasPrimaryKey = hasPrimaryKey, CheckedAt = now };
        DropExpired(KeyIndexProbes, static known => known.CheckedAt, KeyIndexProbeLifetime);
        return hasPrimaryKey;
    }

    private SqlBuilder BuildSessionSelect(FeatureQuery query, FeatureReadOpenOptions options) =>
        options.PagingMode == FeatureReadPagingMode.PageWithTotal
            ? BuildPageWithTotalSelect(query, options)
            : BuildFeatureSelect(query, options.PagingMode == FeatureReadPagingMode.ProbeNextPage);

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
            FROM {source} AS page_rows JOIN (SELECT {_primaryKeyColumn} FROM matched
            WHERE {PrimaryKeyExistsSql(sql)} ORDER BY {_primaryKeyColumn} ASC
            """);
        AppendPagination(sql, query);
        // Bound the rejoin before sorting or decoding. One excess row is enough to reject the page.
        var bound = sql.AddParameter(checked(query.Limit.GetValueOrDefault() + 1));
        sql.Append(CultureInfo.InvariantCulture,
            $") AS page_keys USING ({_primaryKeyColumn}) LIMIT {bound}) AS page_source ORDER BY {string.Join(", ", page.OuterOrder)}");
    }

    private void AppendFilteredCount(SqlBuilder sql, FeatureQuery query)
    {
        if (IsWholeTable(query))
        {
            AppendTableTotal(sql);
            return;
        }

        sql.Append(CultureInfo.InvariantCulture, $"SELECT COUNT(*)::bigint FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
    }

    private void AppendMatchedTotal(SqlBuilder sql, FeatureQuery query)
    {
        AppendMatchedTotalColumn(sql, query);
        if (sql.ReusesTableTotal && IsWholeTable(query))
        {
            AppendTotalBasis(sql);
        }
    }

    private void AppendMatchedTotalColumn(SqlBuilder sql, FeatureQuery query)
    {
        if (UsesMatchedKeys(query) || query.Offset is >= MinKeySeekOffset)
        {
            sql.Append(CultureInfo.InvariantCulture, ", page_source.").Append(MatchedTotalColumn);
            return;
        }

        // A short first page proves its own total. PostgreSQL only runs the scalar
        // subquery if the last requested row exists. Later pages always need it.
        var first = query.Offset.GetValueOrDefault() == 0;
        if (first)
        {
            var limit = sql.AddParameter(query.Limit.GetValueOrDefault());
            sql.Append(CultureInfo.InvariantCulture, $", CASE WHEN ROW_NUMBER() OVER () = {limit} THEN (");
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, ", (");
        }

        AppendFilteredCount(sql, query);
        sql.Append(CultureInfo.InvariantCulture, first ? ") ELSE 0 END AS " : ") AS ").Append(MatchedTotalColumn);
    }

    private static void ReadMatchedTotal(FeatureReadSession session, NpgsqlDataReader reader)
    {
        if (session.MatchedTotal is not 0)
        {
            return;
        }

        session.MatchedTotal = reader.GetInt64(reader.GetOrdinal(MatchedTotalColumn));
        if (session.ReadsTotalBasis && session.MatchedTotal is not 0)
        {
            var basis = reader.GetOrdinal(TotalBasisColumn);
            session.TotalBasis = reader.IsDBNull(basis) ? null : reader.GetString(basis);
        }
    }
}
