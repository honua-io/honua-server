// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private const int MaxDifferencesLimit = 10000;

    public async Task<VersionDifferencesResult> GetDifferencesAsync(
        VersionDifferencesRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Differences", request.VersionId, _lockScope);

        try
        {
            var (result, outcome) = await GetDifferencesCoreAsync(request, cancellationToken).ConfigureAwait(false);
            TagAndRecordDifferences(activity, request.VersionId, (result, outcome, started));
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetTag("honua.version.outcome", "error");
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
            {
                Operation = "differences",
                Outcome = "error",
                Duration = Stopwatch.GetElapsedTime(started),
            });
            throw;
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<(VersionDifferencesResult Result, string Outcome)> GetDifferencesCoreAsync(
        VersionDifferencesRequest request,
        CancellationToken cancellationToken)
    {
        ValidateDifferencesRequest(request);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        _ = await FeatureChangePrefix.CatchUpAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginReadOnlySnapshotAsync(connection, cancellationToken).ConfigureAwait(false);

        var scope = new VersionCommandScope(connection, transaction);
        var version = await LoadVersionAsync(scope, request.VersionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.Value.State == VersionState.Deleted)
        {
            throw new InvalidOperationException($"Version {request.VersionId} does not exist.");
        }

        var fromMoment = request.FromMoment ?? version.Value.CommonAncestorGeneration;
        var toMoment = await ResolveEffectiveBranchGenerationAsync(
            scope, (request.VersionId, version.Value.BranchGeneration), cancellationToken).ConfigureAwait(false);
        var operations = ExpandDifferenceOperations(request.DifferenceTypes);
        if (operations.Length == 0 || request.LayerIds is { Count: 0 })
        {
            return (EmptyDifferences(fromMoment, toMoment), "empty");
        }

        var filter = new DifferencesQueryFilter
        {
            VersionId = request.VersionId,
            FromMoment = request.FromMoment,
            LayerIds = request.LayerIds,
            Operations = operations,
            Offset = request.Offset,
            Limit = request.Limit,
        };
        var result = await QueryDifferencesPageAsync(transaction, new DifferencesPageContext(filter, fromMoment, toMoment), cancellationToken)
            .ConfigureAwait(false);
        return (result, "ok");
    }

    // Edits can commit out of generation order. A moment past the read horizon could cover an edit
    // that is still open, and a client that continues from that moment would never receive it.
    private static async Task<long> ResolveEffectiveBranchGenerationAsync(
        VersionCommandScope scope,
        (Guid VersionId, long StoredBranchGeneration) version,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT GREATEST(
                @branch_gen,
                LEAST(
                    honua.feature_change_read_horizon(),
                    GREATEST(
                        COALESCE((SELECT MAX(branch_gen) FROM honua.version_edits WHERE version_id = @version), 0),
                        COALESCE((SELECT MAX(generation) FROM honua.feature_changes WHERE version_id = @version), 0))))
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("branch_gen", version.StoredBranchGeneration);
        command.Parameters.AddWithValue("version", version.VersionId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private void TagAndRecordDifferences(
        Activity? activity,
        Guid versionId,
        (VersionDifferencesResult Result, string Outcome, long Started) info)
    {
        activity?.SetTag("honua.version.from_moment", info.Result.FromMoment);
        activity?.SetTag("honua.version.to_moment", info.Result.ToMoment);
        activity?.SetTag("honua.version.returned_count", info.Result.Differences.Length);
        activity?.SetTag("honua.version.total_count", info.Result.TotalCount);
        activity?.SetTag("honua.version.exceeded_transfer_limit", info.Result.ExceededTransferLimit);
        activity?.SetTag("honua.version.outcome", info.Outcome);
        activity?.SetStatus(ActivityStatusCode.Ok);
        PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
        {
            Operation = "differences",
            Outcome = info.Outcome,
            Duration = Stopwatch.GetElapsedTime(info.Started),
        });
        PostgresVersionManagerTelemetry.RecordDifferencesReturned(info.Result.Differences.Length);
        PostgresVersionManagerTelemetry.LogDifferencesQueried(_logger, versionId, info.Result);
    }

    private static async Task<NpgsqlTransaction> BeginReadOnlySnapshotAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await using var readOnlyCommand = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
            await readOnlyCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<VersionDifferencesResult> QueryDifferencesPageAsync(
        NpgsqlTransaction transaction,
        DifferencesPageContext page,
        CancellationToken cancellationToken)
    {
        var layerFilters = await ResolveDifferenceLayerFiltersAsync(transaction, page.Filter, cancellationToken)
            .ConfigureAwait(false);
        var querySpec = new ScopedDifferencesQuery(page.Filter, layerFilters);
        var totalCount = await CountDifferencesAsync(transaction, querySpec, cancellationToken).ConfigureAwait(false);
        var (items, exceeded) = await ReadDifferencePageAsync(transaction, querySpec, cancellationToken)
            .ConfigureAwait(false);

        return new VersionDifferencesResult
        {
            FromMoment = page.FromMoment,
            ToMoment = page.ToMoment,
            Differences = items,
            ExceededTransferLimit = exceeded,
            TotalCount = totalCount,
        };
    }

    [RequiresPublishedLayerScope]
    private async Task<Dictionary<int, SqlFragment?>?> ResolveDifferenceLayerFiltersAsync(
        NpgsqlTransaction transaction,
        DifferencesQueryFilter filter,
        CancellationToken cancellationToken)
    {
        if (_readSecurity is null)
        {
            return null;
        }

        var layerIds = filter.LayerIds is { Count: > 0 }
            ? filter.LayerIds.Distinct().ToArray()
            : await LoadOverlayLayerIdsAsync(transaction, filter.VersionId, cancellationToken).ConfigureAwait(false);
        return await ResolveLayerFiltersAsync(layerIds, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int[]> LoadOverlayLayerIdsAsync(
        NpgsqlTransaction transaction,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT DISTINCT layer_id FROM honua.version_edits WHERE version_id = $1", transaction.Connection, transaction);
        command.Parameters.AddWithValue(versionId);
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids.ToArray();
    }

    private static void ValidateDifferencesRequest(VersionDifferencesRequest request)
    {
        if (request.FromMoment is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "moment must be non-negative.");
        }

        if (request.Offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "offset must be non-negative.");
        }

        if (request.Limit is < 1 or > MaxDifferencesLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"limit must be between 1 and {MaxDifferencesLimit}.");
        }
    }

    private static short[] ExpandDifferenceOperations(VersionDifferenceTypes types)
    {
        var ops = new List<short>(3);
        if (types.HasFlag(VersionDifferenceTypes.Inserts))
        {
            ops.Add((short)VersionDifferenceType.Insert);
        }

        if (types.HasFlag(VersionDifferenceTypes.Updates))
        {
            ops.Add((short)VersionDifferenceType.Update);
        }

        if (types.HasFlag(VersionDifferenceTypes.Deletes))
        {
            ops.Add((short)VersionDifferenceType.Delete);
        }

        return ops.ToArray();
    }

    private static async Task<int> CountDifferencesAsync(
        NpgsqlTransaction transaction,
        ScopedDifferencesQuery query,
        CancellationToken cancellationToken)
    {
        var (cteSql, parameters) = BuildScoredDifferencesSql(query.Filter, query.LayerFilters);
        await using var command = new NpgsqlCommand(
            $"{cteSql} SELECT COUNT(*) FROM scored WHERE current_visible OR base_visible", transaction.Connection, transaction);
        BindPositionalParameters(command, parameters);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? (int)Math.Min(count, int.MaxValue) : 0;
    }

    private static async Task<(ImmutableArray<VersionDifferenceFeature> Items, bool Exceeded)> ReadDifferencePageAsync(
        NpgsqlTransaction transaction,
        ScopedDifferencesQuery query,
        CancellationToken cancellationToken)
    {
        var (cteSql, parameters) = BuildScoredDifferencesSql(query.Filter, query.LayerFilters);
        var fetchIdx = parameters.Count + 1;
        var offsetIdx = parameters.Count + 2;
        parameters.Add(query.Filter.Limit + 1);
        parameters.Add(query.Filter.Offset);
        var sql = $"""
            {cteSql}
            SELECT layer_id, objectid, operation,
                   CASE WHEN current_visible THEN ST_AsText(geometry) ELSE NULL END,
                   CASE WHEN current_visible THEN attributes::text ELSE NULL END,
                   CASE WHEN base_visible THEN ST_AsText(base_geometry) ELSE NULL END,
                   CASE WHEN base_visible THEN base_attributes::text ELSE NULL END,
                   branch_gen
            FROM scored
            WHERE current_visible OR base_visible
            ORDER BY layer_id, objectid
            LIMIT ${fetchIdx} OFFSET ${offsetIdx}
            """;

        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        BindPositionalParameters(command, parameters);
        return await ExecuteDifferenceReaderAsync(command, query.Filter.Limit, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(ImmutableArray<VersionDifferenceFeature> Items, bool Exceeded)> ExecuteDifferenceReaderAsync(
        NpgsqlCommand command,
        int limit,
        CancellationToken cancellationToken)
    {
        var builder = ImmutableArray.CreateBuilder<VersionDifferenceFeature>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder.Add(ReadDifferenceFeature(reader));
        }

        var exceeded = builder.Count > limit;
        if (exceeded)
        {
            builder.RemoveAt(builder.Count - 1);
        }

        return (builder.ToImmutable(), exceeded);
    }

    private static (string Sql, List<object> Parameters) BuildScoredDifferencesSql(
        DifferencesQueryFilter filter,
        Dictionary<int, SqlFragment?>? layerFilters)
    {
        var parameters = new List<object> { filter.VersionId, filter.Operations };
        var clauses = new List<string>(4) { "ve.version_id = $1", "ve.operation = ANY($2)" };
        if (filter.FromMoment is { } moment)
        {
            parameters.Add(moment);
            clauses.Add($"ve.branch_gen > ${parameters.Count}");
        }

        if (filter.LayerIds is { Count: > 0 } layers)
        {
            parameters.Add(layers as int[] ?? layers.ToArray());
            clauses.Add($"ve.layer_id = ANY(${parameters.Count})");
        }

        var currentVisible = BuildImageVisibilitySql(layerFilters, OverlayImageKind.Current, parameters);
        var baseVisible = BuildImageVisibilitySql(layerFilters, OverlayImageKind.Base, parameters);
        var sql = $"""
            WITH scored AS (
                SELECT ve.layer_id, ve.objectid, ve.operation,
                       ve.geometry, ve.attributes,
                       ve.base_geometry, ve.base_attributes,
                       ve.branch_gen,
                       (ve.operation IN (1, 2) AND ({currentVisible})) AS current_visible,
                       (ve.operation IN (2, 3) AND ({baseVisible})) AS base_visible
                FROM honua.version_edits ve
                WHERE {string.Join(" AND ", clauses)}
            )
            """;
        return (sql, parameters);
    }

    internal static string BuildImageVisibilitySql(
        Dictionary<int, SqlFragment?>? layerFilters,
        OverlayImageKind image,
        List<object> parameters)
    {
        if (layerFilters is null)
        {
            return "TRUE";
        }

        if (layerFilters.Count == 0)
        {
            return "FALSE";
        }

        var branches = new List<string>(layerFilters.Count + 1);
        foreach (var (layerId, fragment) in layerFilters)
        {
            parameters.Add(layerId);
            var layerIdx = parameters.Count;
            if (fragment is null)
            {
                branches.Add($"WHEN ve.layer_id = ${layerIdx} THEN TRUE");
                continue;
            }

            var predicate = VersionOverlayRlsSql.BuildPredicateExpression(fragment, image, parameters);
            branches.Add($"WHEN ve.layer_id = ${layerIdx} THEN ({predicate})");
        }

        return $"CASE {string.Join(' ', branches)} ELSE FALSE END";
    }

    private static void BindPositionalParameters(NpgsqlCommand command, List<object> parameters)
    {
        foreach (var value in parameters)
        {
            var parameter = value switch
            {
                short[] ops => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Smallint, Value = ops },
                int[] layers => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = layers },
                _ => new NpgsqlParameter { Value = value },
            };
            command.Parameters.Add(parameter);
        }
    }

    private static VersionDifferenceFeature ReadDifferenceFeature(NpgsqlDataReader reader) => new()
    {
        LayerId = reader.GetInt32(0),
        ObjectId = reader.GetInt64(1),
        DifferenceType = (VersionDifferenceType)reader.GetInt16(2),
        GeometryWkt = reader.IsDBNull(3) ? null : reader.GetString(3),
        AttributesJson = reader.IsDBNull(4) ? null : reader.GetString(4),
        BaseGeometryWkt = reader.IsDBNull(5) ? null : reader.GetString(5),
        BaseAttributesJson = reader.IsDBNull(6) ? null : reader.GetString(6),
        BranchGeneration = reader.GetInt64(7),
    };

    private static VersionDifferencesResult EmptyDifferences(long fromMoment, long toMoment) => new()
    {
        FromMoment = fromMoment,
        ToMoment = toMoment,
        Differences = ImmutableArray<VersionDifferenceFeature>.Empty,
        ExceededTransferLimit = false,
        TotalCount = 0,
    };

    private readonly record struct DifferencesPageContext(
        DifferencesQueryFilter Filter,
        long FromMoment,
        long ToMoment);

    private readonly record struct ScopedDifferencesQuery(
        DifferencesQueryFilter Filter,
        Dictionary<int, SqlFragment?>? LayerFilters);

    private readonly record struct DifferencesQueryFilter
    {
        public required Guid VersionId { get; init; }

        public required long? FromMoment { get; init; }

        public required IReadOnlyList<int>? LayerIds { get; init; }

        public required short[] Operations { get; init; }

        public required int Offset { get; init; }

        public required int Limit { get; init; }
    }
}
