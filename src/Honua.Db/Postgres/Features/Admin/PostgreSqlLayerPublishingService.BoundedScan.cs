// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private readonly int _validationSampleRows =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedValidationSampleRows();

    private const int BoundedScanClientGraceSeconds = 10;

    private readonly int _validationTimeoutSeconds =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedValidationTimeoutSeconds();

    private async Task<GeometryHealth?> InspectGeometryHealthAsync(
        SourceScanScope scope,
        PostGisTableLookup source,
        CancellationToken cancellationToken)
    {
        var sql = GeometryHealthSql(
            $"{SqlIdentifier.QuoteIdentifier(source.Schema)}.{SqlIdentifier.QuoteIdentifier(source.Table)}",
            SqlIdentifier.QuoteIdentifier(source.GeometryColumn!));
        return await RunBoundedSourceScanAsync(
                scope,
                async transaction =>
                {
                    await using var command = BoundedScanCommand(sql, transaction);
                    command.Parameters.AddWithValue("sampleRows", _validationSampleRows);
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var featureCount = reader.GetInt64(0);
                    var nullCount = reader.GetInt64(1);
                    return (GeometryHealth?)new GeometryHealth(
                        featureCount,
                        nullCount,
                        reader.GetInt64(2),
                        reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                        reader.IsDBNull(4) ? null : reader.GetInt32(4),
                        reader.IsDBNull(5) ? null : reader.GetInt32(5))
                    {
                        FamilyRowCounts = reader.GetFieldValue<long[]>(6),
                        SampledNonNullRows = Math.Max(0L, featureCount - nullCount)
                    };
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    // EnclosingTransaction is set when the caller already holds a transaction on the connection.
    private readonly record struct SourceScanScope(NpgsqlConnection Connection, NpgsqlTransaction? EnclosingTransaction = null);

    private sealed record SourceRowInspection
    {
        public required SourceScanScope Scope { get; init; }

        public required PostGisTableLookup Source { get; init; }

        public required TableInfo TableInfo { get; init; }

        public required TablePublishValidationRequest Request { get; init; }

        public required List<TablePublishValidationCheck> Checks { get; init; }

        public string? PrimaryKeyName { get; init; }
    }

    private async Task AddSourceKeyCheckAsync(
        SourceRowInspection inspection,
        string? primaryKeyName,
        CancellationToken cancellationToken)
    {
        if (inspection.Request.ManagedStore || HasRejectedKey(inspection.Checks))
        {
            return;
        }

        var candidate = new SourceKeyCandidate(inspection.Source.Schema, inspection.Source.Table, primaryKeyName);
        if (await CheckSourceKeyUniquenessAsync(inspection.Scope, candidate, cancellationToken).ConfigureAwait(false) is
            { } keyCheck)
        {
            inspection.Checks.Add(keyCheck);
        }
    }

    private static (int? SourceSrid, int? TargetSrid) ResolveValidationSrids(
        SourceRowInspection inspection,
        GeometryHealth? geometryHealth,
        int? serviceSrid)
    {
        if (string.IsNullOrWhiteSpace(inspection.Source.GeometryColumn))
        {
            return (null, null);
        }

        var requestedSrid = inspection.Request.TargetSrid;
        var evidence = new SourceSridEvidence(inspection.TableInfo.Srid, requestedSrid, geometryHealth);
        var sourceSrid = ResolveSourceSridForValidation(evidence, inspection.Checks);
        var targetSrid = ResolveTargetSridForValidation(sourceSrid, serviceSrid, requestedSrid, inspection.Checks);
        AddUntaggedReprojectionCheck(evidence, targetSrid, inspection.Checks);
        return (sourceSrid, targetSrid);
    }

    private async Task<GeometryHealth?> InspectSpatialRowsAsync(
        SourceRowInspection inspection,
        CancellationToken cancellationToken)
    {
        var estimatedRows = inspection.TableInfo.EstimatedRows;
        var health = await InspectGeometryHealthAsync(inspection.Scope, inspection.Source, cancellationToken)
            .ConfigureAwait(false);
        var sampledRows = health?.FeatureCount;
        AddSampledScanCheck(sampledRows, estimatedRows, inspection.Checks);
        if (health is { } sampled)
        {
            health = sampled with { FeatureCount = ReportedRowCount(sampled.FeatureCount, estimatedRows)!.Value };
        }

        var request = inspection.Request;
        var requestedFamily = MixedGeometryFamily(request.GeometryType);
        var family = requestedFamily ?? (!request.ManagedStore && IsGenericGeometryColumn(inspection.TableInfo.GeometryType)
            ? health?.SingleSampledFamily()
            : null);
        AddGeometryHealthChecks(health, inspection.Checks, request.AllowEmptyTable);
        await AddInvalidGeometryCheckAsync(inspection, health, cancellationToken).ConfigureAwait(false);
        SelectGeometryFamily(health, inspection.Checks, family);
        AddUnsampledFamilyFilter(inspection, sampledRows, family);
        return health;
    }

    // A sample that saw one geometry type does not prove a generic column holds only that type,
    // so a requested family still publishes through its filtered view.
    private void AddUnsampledFamilyFilter(SourceRowInspection inspection, long? sampledRows, string? family)
    {
        var sampleTruncated = sampledRows is { } rows && rows >= _validationSampleRows;
        var genericColumn = IsGenericGeometryColumn(inspection.TableInfo.GeometryType);
        var singleTypeIndex = inspection.Checks.FindIndex(
            check => check.Code == "mixed-geometry" && check.Severity == SeverityPass);
        if (family is null || !sampleTruncated || !genericColumn || singleTypeIndex < 0)
        {
            return;
        }

        inspection.Checks[singleTypeIndex] = Warning(
            "mixed-geometry",
            $"Publishing only the {family} rows; the validation sample did not cover every row of this generic geometry column.");
    }

    private static bool IsGenericGeometryColumn(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var normalized = raw.Replace("_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToUpperInvariant();
        if (normalized.EndsWith("ZM", StringComparison.Ordinal))
        {
            normalized = normalized[..^2];
        }
        else if (normalized.EndsWith('Z') || normalized.EndsWith('M'))
        {
            normalized = normalized[..^1];
        }

        return normalized == "GEOMETRY";
    }

    // A generic geometry column (geometry(Geometry, SRID)) publishes as its single sampled family
    // through the family view when no geometryType was given; mixed or empty samples require geometryType.
    private static string? ResolveGenericGeometryTypeForValidation(
        SourceRowInspection inspection,
        GeometryHealth? health,
        string? resolvedType)
    {
        if (!IsGenericGeometryColumn(inspection.TableInfo.GeometryType) ||
            !string.IsNullOrWhiteSpace(inspection.Request.GeometryType))
        {
            return resolvedType;
        }

        var inferredFamily = health?.SingleSampledFamily();
        if (inferredFamily is not null)
        {
            ApplyInferredGenericFamilyChecks(inspection, inferredFamily);
            return inferredFamily;
        }

        ApplyUnresolvedGenericFamilyError(inspection);
        return resolvedType;
    }

    private static void ApplyInferredGenericFamilyChecks(SourceRowInspection inspection, string inferredFamily)
    {
        var checks = inspection.Checks;
        ReplaceCheck(
            checks,
            "geometry-type",
            Pass("geometry-type", $"Inferred geometry type '{inferredFamily}' from generic geometry column."));
        if (!inspection.Request.ManagedStore &&
            !checks.Any(check => check.Code == "mixed-geometry" && check.Severity == SeverityWarning))
        {
            ReplaceCheck(
                checks,
                "mixed-geometry",
                Warning("mixed-geometry", $"Publishing only the {inferredFamily} rows from this generic geometry column."));
        }
    }

    private static void ApplyUnresolvedGenericFamilyError(SourceRowInspection inspection)
    {
        var checks = inspection.Checks;
        var mixedErrorIndex = checks.FindIndex(check => check.Code == "mixed-geometry" && check.Severity == SeverityError);
        if (mixedErrorIndex >= 0)
        {
            var existing = checks[mixedErrorIndex];
            checks[mixedErrorIndex] = Error(
                "mixed-geometry",
                "Source table contains mixed geometry types. Specify 'geometryType' (Point, LineString, or Polygon) to publish one family.",
                existing.Expected,
                existing.Actual);
            return;
        }

        ReplaceCheck(
            checks,
            "geometry-type",
            Error(
                "geometry-type",
                "Generic geometry column does not contain a single geometry family. Specify 'geometryType' (Point, LineString, or Polygon) with the publish request.",
                null,
                inspection.TableInfo.GeometryType));
    }

    private static void ReplaceCheck(List<TablePublishValidationCheck> checks, string code, TablePublishValidationCheck replacement)
    {
        var index = checks.FindIndex(check => check.Code == code);
        if (index >= 0)
        {
            checks[index] = replacement;
        }
        else
        {
            checks.Add(replacement);
        }
    }

    private async Task<long?> InspectNonSpatialRowsAsync(
        SourceRowInspection inspection,
        CancellationToken cancellationToken)
    {
        var estimatedRows = inspection.TableInfo.EstimatedRows;
        var sampledRows = await CountSampledRowsAsync(inspection.Scope, inspection.Source, cancellationToken)
            .ConfigureAwait(false);
        AddSampledScanCheck(sampledRows, estimatedRows, inspection.Checks);
        var rowCount = ReportedRowCount(sampledRows, estimatedRows);
        AddNonSpatialRowCountCheck(rowCount, inspection.Request, inspection.Checks);
        return rowCount;
    }

    private static string GeometryHealthSql(string sourceTable, string sourceGeometry) => $"""
        WITH source AS (
            SELECT {sourceGeometry}::geometry AS geom
            FROM {sourceTable}
            LIMIT @sampleRows
        )
        SELECT
            COUNT(*)::bigint,
            COUNT(*) FILTER (WHERE geom IS NULL)::bigint,
            COUNT(*) FILTER (WHERE geom IS NOT NULL AND NOT ST_IsValid(geom))::bigint,
            COUNT(DISTINCT GeometryType(geom)) FILTER (WHERE geom IS NOT NULL)::int,
            MIN(NULLIF(ST_SRID(geom), 0)) FILTER (WHERE geom IS NOT NULL)::int,
            MAX(NULLIF(ST_SRID(geom), 0)) FILTER (WHERE geom IS NOT NULL)::int,
            ARRAY[
                COUNT(*) FILTER (WHERE GeometryType(geom) IN ({GeometryFamilyViews.TypeList("Point")})),
                COUNT(*) FILTER (WHERE GeometryType(geom) IN ({GeometryFamilyViews.TypeList("LineString")})),
                COUNT(*) FILTER (WHERE GeometryType(geom) IN ({GeometryFamilyViews.TypeList("Polygon")}))
            ]::bigint[]
        FROM source;
        """;

    private Task<long?> CountSampledRowsAsync(
        SourceScanScope scope,
        PostGisTableLookup source,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT COUNT(*)::bigint
            FROM (
                SELECT 1
                FROM {SqlIdentifier.QuoteIdentifier(source.Schema)}.{SqlIdentifier.QuoteIdentifier(source.Table)}
                LIMIT @sampleRows
            ) sampled;
            """;
        return RunBoundedSourceScanAsync(
            scope,
            async transaction =>
            {
                await using var command = BoundedScanCommand(sql, transaction);
                command.Parameters.AddWithValue("sampleRows", _validationSampleRows);
                return (long?)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            },
            cancellationToken);
    }

    // A statement_timeout cancels the scan server-side and leaves the connection usable, so a
    // slow source turns into a warning instead of a failed request.
    private async Task<T?> RunBoundedSourceScanAsync<T>(
        SourceScanScope scope,
        Func<NpgsqlTransaction, Task<T?>> scan,
        CancellationToken cancellationToken)
        where T : struct
    {
        if (scope.EnclosingTransaction is not { } enclosing)
        {
            await using var transaction = await scope.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            return await RunTimedScanAsync(transaction, scan, cancellationToken).ConfigureAwait(false);
        }

        // Rolling back to the savepoint restores the enclosing timeout and clears a timed-out scan's error.
        const string savepoint = "bounded_source_scan";
        await enclosing.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var result = await RunTimedScanAsync(enclosing, scan, cancellationToken).ConfigureAwait(false);
        await enclosing.RollbackAsync(savepoint, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<T?> RunTimedScanAsync<T>(
        NpgsqlTransaction transaction, Func<NpgsqlTransaction, Task<T?>> scan, CancellationToken cancellationToken)
        where T : struct
    {
        await using (var timeout = new NpgsqlCommand(
                         "SELECT set_config('statement_timeout', @timeout, true);", transaction.Connection, transaction))
        {
            timeout.Parameters.AddWithValue(
                "timeout", (_validationTimeoutSeconds * 1000).ToString(CultureInfo.InvariantCulture));
            await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await scan(transaction).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.QueryCanceled && !cancellationToken.IsCancellationRequested)
        {
            Log.SourceScanTimedOut(_logger, _validationTimeoutSeconds);
            return null;
        }
    }

    private NpgsqlCommand BoundedScanCommand(string sql, NpgsqlTransaction transaction)
        => new(sql, transaction.Connection, transaction) { CommandTimeout = _validationTimeoutSeconds + BoundedScanClientGraceSeconds };

    private long? ReportedRowCount(long? sampledRows, long? estimatedRows)
        => sampledRows is { } rows && rows >= _validationSampleRows
            ? Math.Max(rows, estimatedRows ?? 0)
            : sampledRows;

    private void AddSampledScanCheck(
        long? sampledRows,
        long? estimatedRows,
        List<TablePublishValidationCheck> checks)
    {
        if (sampledRows is not { } rows || rows < _validationSampleRows)
        {
            return;
        }

        var estimate = estimatedRows is > 0
            ? $" of about {estimatedRows.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        checks.Add(Warning(
            "sampled-scan",
            $"Checked the first {_validationSampleRows.ToString(CultureInfo.InvariantCulture)} rows{estimate}; " +
            "rows beyond the sample were not checked for validity or geometry type.",
            null,
            rows.ToString(CultureInfo.InvariantCulture)));
    }

    private static void AddNonSpatialRowCountCheck(
        long? rowCount,
        TablePublishValidationRequest request,
        List<TablePublishValidationCheck> checks)
    {
        if (rowCount is null)
        {
            checks.Add(Warning("feature-count", "Counting source rows did not finish in time; the row count was not verified."));
            return;
        }

        checks.Add(rowCount == 0 && !request.AllowEmptyTable
            ? Error("feature-count", "Source table is empty.")
            : Pass("feature-count", $"Source table contains {rowCount.Value.ToString(CultureInfo.InvariantCulture)} row(s)."));
    }
}
