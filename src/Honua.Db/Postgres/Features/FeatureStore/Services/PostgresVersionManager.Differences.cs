// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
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
        ValidateDifferencesRequest(request);

        var version = await LoadVersionAsync(request.VersionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.Value.State == VersionState.Deleted)
        {
            throw new InvalidOperationException($"Version {request.VersionId} does not exist.");
        }

        var fromMoment = request.FromMoment ?? version.Value.CommonAncestorGeneration;
        var toMoment = version.Value.BranchGeneration;
        var operations = ExpandDifferenceOperations(request.DifferenceTypes);
        if (operations.Length == 0 || request.LayerIds is { Count: 0 })
        {
            return EmptyDifferences(fromMoment, toMoment);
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
        return await QueryDifferencesPageAsync(filter, (fromMoment, toMoment), cancellationToken).ConfigureAwait(false);
    }

    private async Task<VersionDifferencesResult> QueryDifferencesPageAsync(
        DifferencesQueryFilter filter,
        (long FromMoment, long ToMoment) moments,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var totalCount = await CountDifferencesAsync(connection, filter, cancellationToken).ConfigureAwait(false);
        var (items, exceeded) = await ReadDifferencePageAsync(connection, filter, cancellationToken).ConfigureAwait(false);

        return new VersionDifferencesResult
        {
            FromMoment = moments.FromMoment,
            ToMoment = moments.ToMoment,
            Differences = items,
            ExceededTransferLimit = exceeded,
            TotalCount = totalCount,
        };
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
        NpgsqlConnection connection,
        DifferencesQueryFilter filter,
        CancellationToken cancellationToken)
    {
        var whereSql = BuildDifferencesWhereSql(filter);
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM honua.version_edits {whereSql}", connection);
        BindDifferencesParameters(command, filter);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? (int)Math.Min(count, int.MaxValue) : 0;
    }

    private static async Task<(ImmutableArray<VersionDifferenceFeature> Items, bool Exceeded)> ReadDifferencePageAsync(
        NpgsqlConnection connection,
        DifferencesQueryFilter filter,
        CancellationToken cancellationToken)
    {
        var whereSql = BuildDifferencesWhereSql(filter);
        var sql = $"""
            SELECT layer_id, objectid, operation,
                   ST_AsText(geometry), attributes::text,
                   ST_AsText(base_geometry), base_attributes::text,
                   branch_gen
            FROM honua.version_edits
            {whereSql}
            ORDER BY layer_id, objectid
            LIMIT @fetch OFFSET @offset
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        BindDifferencesParameters(command, filter);
        command.Parameters.AddWithValue("fetch", filter.Limit + 1);
        command.Parameters.AddWithValue("offset", filter.Offset);

        var builder = ImmutableArray.CreateBuilder<VersionDifferenceFeature>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder.Add(ReadDifferenceFeature(reader));
        }

        var exceeded = builder.Count > filter.Limit;
        if (exceeded)
        {
            builder.RemoveAt(builder.Count - 1);
        }

        return (builder.ToImmutable(), exceeded);
    }

    private static string BuildDifferencesWhereSql(DifferencesQueryFilter filter)
    {
        var clauses = new List<string>(3)
        {
            "version_id = @version",
            "operation = ANY(@ops)",
        };

        if (filter.FromMoment.HasValue)
        {
            clauses.Add("branch_gen > @fromMoment");
        }

        if (filter.LayerIds is { Count: > 0 })
        {
            clauses.Add("layer_id = ANY(@layers)");
        }

        return "WHERE " + string.Join(" AND ", clauses);
    }

    private static void BindDifferencesParameters(NpgsqlCommand command, DifferencesQueryFilter filter)
    {
        command.Parameters.AddWithValue("version", filter.VersionId);
        command.Parameters.Add(new NpgsqlParameter("ops", NpgsqlDbType.Array | NpgsqlDbType.Smallint)
        {
            Value = filter.Operations,
        });

        if (filter.FromMoment is { } moment)
        {
            command.Parameters.AddWithValue("fromMoment", moment);
        }

        if (filter.LayerIds is { Count: > 0 } layers)
        {
            command.Parameters.Add(new NpgsqlParameter("layers", NpgsqlDbType.Array | NpgsqlDbType.Integer)
            {
                Value = layers as int[] ?? layers.ToArray(),
            });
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
