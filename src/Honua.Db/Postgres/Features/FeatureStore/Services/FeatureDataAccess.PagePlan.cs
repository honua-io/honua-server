// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Transactions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    // A bounded default-order page read on the shared features table needs the actual layer_id,
    // LIMIT and OFFSET at plan time. Under a generic cached plan PostgreSQL estimates a tenth of
    // the layer and can switch to scanning idx_features_layer_id and sorting every row per page.
    internal const int MaxCustomPagePlanLimit = 1000;

    private const string CustomPagePlanSettings =
        "SELECT pg_catalog.set_config('plan_cache_mode', 'force_custom_plan', true)";

    private const string CustomPagePlanSelectPrefix = "SELECT /* honua:custom-layer-page */ ";

    internal static bool ShouldUseCustomPagePlan(FeatureQuery query) =>
        Transaction.Current is null &&
        query.Limit is > 0 and <= MaxCustomPagePlanLimit &&
        query.Offset.GetValueOrDefault() >= 0 &&
        !query.Distinct &&
        query.VersionContext is not { IsDefault: false } &&
        query.SpatialFilter is null &&
        string.IsNullOrWhiteSpace(query.Where) &&
        query.SqlFilter is null &&
        query.EnforcedSqlFilter is null &&
        query.TextSearch is null &&
        query.TemporalFilter is null &&
        query.ObjectIds is null &&
        query.AfterFeatureId is null &&
        query.TopFilter is null &&
        HasDefaultObjectIdOrder(query);

    internal static bool HasDefaultObjectIdOrder(FeatureQuery query)
    {
        if (query.OrderBy is not { } orderBy || orderBy.IsDefaultOrEmpty)
        {
            return true;
        }

        if (orderBy.Length != 1 || orderBy[0] is not { Ascending: true, NullOrdering: NullOrdering.Default } clause)
        {
            return false;
        }

        var field = clause.Field;
        return field.Equals(DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase)
               || field.Equals(DatabaseSchema.ObjectIdColumnAlt, StringComparison.OrdinalIgnoreCase)
               || (field.Equals(DatabaseSchema.IdColumn, StringComparison.OrdinalIgnoreCase) && !clause.FieldType.HasValue);
    }

    internal static string PrefixCustomPageSelect(string sql)
        => sql.StartsWith("SELECT ", StringComparison.Ordinal)
            ? string.Concat(CustomPagePlanSelectPrefix, sql.AsSpan("SELECT ".Length))
            : sql;

    internal static async Task<(NpgsqlBatch Batch, NpgsqlDataReader Reader)> ExecuteCustomPageReaderAsync(
        CachedPlanReadRequest request,
        CancellationToken cancellationToken)
    {
        // One implicit transaction keeps SET LOCAL scoped strictly to this batch.
        var batch = new NpgsqlBatch(request.Connection)
        {
            Timeout = request.CommandTimeoutSeconds,
            EnableErrorBarriers = false
        };
        batch.BatchCommands.Add(new NpgsqlBatchCommand(CustomPagePlanSettings));
        batch.BatchCommands.Add(CreateCustomPageQueryCommand(request));
        NpgsqlDataReader? reader = null;
        try
        {
            // Strip SingleResult so NextResultAsync can advance past set_config to the SELECT result set.
            var behavior = request.Behavior & ~CommandBehavior.SingleResult;
            reader = await batch.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);
            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Custom page plan batch did not return a query result set.");
            }

            return (batch, reader);
        }
        catch
        {
            await DisposeCustomPageFailureAsync(batch, reader).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DisposeCustomPageFailureAsync(NpgsqlBatch batch, NpgsqlDataReader? reader)
    {
        try
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await batch.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static NpgsqlBatchCommand CreateCustomPageQueryCommand(CachedPlanReadRequest request)
    {
        var queryCommand = new NpgsqlBatchCommand(PrefixCustomPageSelect(request.Sql));
        if (request.ConfigureParameters is { } configure)
        {
            // Seed CommandText so parameter binders that inspect emitted SQL (e.g. OFFSET gating) see it.
            using var adapter = new NpgsqlCommand(request.Sql);
            configure(adapter);
            while (adapter.Parameters.Count > 0)
            {
                var parameter = adapter.Parameters[0];
                adapter.Parameters.RemoveAt(0);
                queryCommand.Parameters.Add(parameter);
            }
        }

        return queryCommand;
    }
}
