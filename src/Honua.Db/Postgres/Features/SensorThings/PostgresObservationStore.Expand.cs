// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.SensorThings.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore
{
    private readonly record struct ExpandedBatchContext
    {
        public required NpgsqlConnection Connection { get; init; }
        public required SensingTables Tables { get; init; }
        public required string EntitySet { get; init; }
        public required SensorThingsExpandedEntityQuery Query { get; init; }
        public required long[] DistinctParents { get; init; }
        public required string RelationSql { get; init; }
        public required string ExtraWhere { get; init; }
    }

    public async Task<IReadOnlyDictionary<long, SensorThingsEntityPage>> QueryExpandedEntitiesAsync(
        string entitySet,
        SensorThingsExpandedEntityQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var distinctParents = query.ParentIds.Distinct().ToArray();
        if (distinctParents.Length == 0)
        {
            return new Dictionary<long, SensorThingsEntityPage>();
        }

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await VerifySchemaFloorAsync(lease.Connection, cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, null, cancellationToken).ConfigureAwait(false);
        var whereSql = BindSensingSql(query.WhereSql, tables);
        var relationSql = RelationshipPredicate(tables, query.ParentSet, query.Navigation, "d", "p.parent_id");
        var extraWhere = string.IsNullOrWhiteSpace(whereSql) ? string.Empty : $" AND ({whereSql})";
        var ctx = new ExpandedBatchContext
        {
            Connection = lease.Connection,
            Tables = tables,
            EntitySet = entitySet,
            Query = query,
            DistinctParents = distinctParents,
            RelationSql = relationSql,
            ExtraWhere = extraWhere
        };

        var counts = query.Count
            ? await ReadExpandedCountsAsync(ctx, cancellationToken).ConfigureAwait(false)
            : new Dictionary<long, long>();
        var grouped = await ReadExpandedRowsAsync(ctx, cancellationToken).ConfigureAwait(false);
        return BuildExpandedPages(new ExpandedPageRequest(query, distinctParents), grouped, counts);
    }

    internal readonly record struct ExpandedPageRequest(
        SensorThingsExpandedEntityQuery Query,
        long[] DistinctParents);

    private static async Task<Dictionary<long, long>> ReadExpandedCountsAsync(
        ExpandedBatchContext ctx,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<long, long>(ctx.DistinctParents.Length);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT p.parent_id, count(d.id)
            FROM unnest(@parents) AS p(parent_id)
            LEFT JOIN LATERAL (
                SELECT d.id
                FROM {ctx.Tables.EntityTable(ctx.EntitySet)} d
                WHERE {ctx.RelationSql}{ctx.ExtraWhere}
            ) d ON true
            GROUP BY p.parent_id
            """,
            ctx.Connection);
        AddFilterParameters(command, ctx.Query.Parameters);
        command.Parameters.Add(new NpgsqlParameter("parents", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = ctx.DistinctParents });
        await using var reader = await ExecuteCatalogReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[reader.GetInt64(0)] = reader.GetInt64(1);
        }

        return counts;
    }

    private static async Task<Dictionary<long, List<JsonElement>>> ReadExpandedRowsAsync(
        ExpandedBatchContext ctx,
        CancellationToken cancellationToken)
    {
        var grouped = ctx.DistinctParents.ToDictionary(static id => id, static _ => new List<JsonElement>());
        if (ctx.Query.Top <= 0)
        {
            return grouped;
        }

        await using var command = CreateExpandedRowsCommand(ctx);
        await using var reader = await ExecuteCatalogReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            grouped[reader.GetInt64(0)].Add(NormalizeEntity(ctx.EntitySet, reader.GetString(1)));
        }

        return grouped;
    }

    internal static long? ResolveOuterRowLimit(int? maxTotalEntities, int distinctParentCount)
    {
        if (!maxTotalEntities.HasValue)
        {
            return null;
        }

        return maxTotalEntities.Value <= 0
            ? 1L
            : (long)maxTotalEntities.Value + distinctParentCount + 1;
    }

    private static NpgsqlCommand CreateExpandedRowsCommand(ExpandedBatchContext ctx)
    {
        var orderSql = BindSensingSql(ctx.Query.OrderBySql, ctx.Tables);
        var projection = EntityJsonSql(ctx.Tables, ctx.EntitySet, includeDerivedIntervals: ctx.Query.IncludeDerivedDatastreamIntervals);
        var outerRowLimit = ResolveOuterRowLimit(ctx.Query.MaxTotalEntities, ctx.DistinctParents.Length);
        var outerLimitSql = outerRowLimit.HasValue ? "\nLIMIT @maxRows" : string.Empty;
        var command = new NpgsqlCommand(
            $"""
            SELECT p.parent_id, expanded.entity_json
            FROM unnest(@parents) WITH ORDINALITY AS p(parent_id, ordinal)
            CROSS JOIN LATERAL (
                SELECT ({projection})::text AS entity_json
                FROM {ctx.Tables.EntityTable(ctx.EntitySet)} d
                WHERE {ctx.RelationSql}{ctx.ExtraWhere}
                ORDER BY {orderSql}
                OFFSET @skip LIMIT @top
            ) expanded
            ORDER BY p.ordinal{outerLimitSql}
            """,
            ctx.Connection);
        AddFilterParameters(command, ctx.Query.Parameters);
        command.Parameters.Add(new NpgsqlParameter("parents", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = ctx.DistinctParents });
        command.Parameters.AddWithValue("skip", ctx.Query.Skip);
        command.Parameters.AddWithValue("top", ctx.Query.Top);
        if (outerRowLimit.HasValue)
        {
            command.Parameters.AddWithValue("maxRows", outerRowLimit.Value);
        }

        return command;
    }

    internal static Dictionary<long, SensorThingsEntityPage> BuildExpandedPages(
        ExpandedPageRequest request,
        Dictionary<long, List<JsonElement>> grouped,
        Dictionary<long, long> counts)
    {
        var parents = request.DistinctParents;
        var outerLimit = ResolveOuterRowLimit(request.Query.MaxTotalEntities, parents.Length);
        var reachedLimit = outerLimit.HasValue
            && grouped.Values.Sum(static rows => (long)rows.Count) >= outerLimit.Value;
        var effectiveLastRead = reachedLimit
            ? ResolveEffectiveLastRead(request, grouped, counts)
            : parents.Length - 1;
        var pages = new Dictionary<long, SensorThingsEntityPage>(parents.Length);
        for (var index = 0; index < parents.Length; index++)
        {
            var isCounted = counts.TryGetValue(parents[index], out var count);
            pages[parents[index]] = new SensorThingsEntityPage(grouped[parents[index]], count)
            {
                IsRead = index <= effectiveLastRead || (isCounted && count <= request.Query.Skip)
            };
        }

        return pages;
    }

    private static int ResolveEffectiveLastRead(
        ExpandedPageRequest request,
        Dictionary<long, List<JsonElement>> grouped,
        Dictionary<long, long> counts)
    {
        var parents = request.DistinctParents;
        var lastRead = Array.FindLastIndex(parents, id => grouped[id].Count > 0);
        if (lastRead < 0)
        {
            return lastRead;
        }

        var lastParentId = parents[lastRead];
        var lastRowCount = grouped[lastParentId].Count;
        var lastParentComplete = lastRowCount >= request.Query.Top
            || (counts.TryGetValue(lastParentId, out var totalCount)
                && totalCount <= request.Query.Skip + lastRowCount);
        return lastParentComplete ? lastRead : lastRead - 1;
    }
}
