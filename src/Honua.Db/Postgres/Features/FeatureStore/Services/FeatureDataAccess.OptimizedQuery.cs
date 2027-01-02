// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class SelectQueryRequest
{
    public required CoreParameterizedQuery Query { get; init; }
    public required FeatureQuery FeatureQuery { get; init; }
    public required int LayerId { get; init; }
}

internal sealed partial class FeatureDataAccess
{
    private sealed class SelectExecutionPlan<T>
    {
        public required SelectQueryRequest Request { get; init; }
        public required string MetricName { get; init; }
        public required TotalCountProjectionMode TotalCountMode { get; init; }
        public required Func<NpgsqlDataReader, FeatureRowReadContext, T> ReadRow { get; init; }
    }

    internal Task<(ImmutableArray<Feature> Items, long? TotalCount)> ExecuteOptimizedSelectQueryAsync(
        SelectQueryRequest request,
        CancellationToken cancellationToken)
        => ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<Feature>
            {
                Request = request,
                MetricName = "select",
                TotalCountMode = TotalCountProjectionMode.ExcludeAttribute,
                ReadRow = ReadFeature
            },
            cancellationToken);

    internal Task<(ImmutableArray<GmlFeature> Items, long? TotalCount)> ExecuteOptimizedSelectGmlQueryAsync(
        SelectQueryRequest request,
        CancellationToken cancellationToken)
        => ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<GmlFeature>
            {
                Request = request,
                MetricName = "select_gml",
                TotalCountMode = TotalCountProjectionMode.ExcludeAttribute,
                ReadRow = ReadGmlFeature
            },
            cancellationToken);

    internal Task<(ImmutableArray<EncodedGeoJsonFeature> Items, long? TotalCount)> ExecuteOptimizedSelectGeoJsonQueryAsync(
        SelectQueryRequest request,
        CancellationToken cancellationToken)
        => ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<EncodedGeoJsonFeature>
            {
                Request = request,
                MetricName = "select_geojson",
                TotalCountMode = TotalCountProjectionMode.ExcludeAttribute,
                ReadRow = ReadGeoJsonFeature
            },
            cancellationToken);

    internal Task<(ImmutableArray<KmlFeature> Items, long? TotalCount)> ExecuteOptimizedSelectKmlQueryAsync(
        SelectQueryRequest request,
        CancellationToken cancellationToken)
        => ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<KmlFeature>
            {
                Request = request,
                MetricName = "select_kml",
                TotalCountMode = TotalCountProjectionMode.ExcludeAttribute,
                ReadRow = ReadKmlFeature
            },
            cancellationToken);

    private async Task<(ImmutableArray<T> Items, long? TotalCount)> ExecuteSelectWithTotalCountAsync<T>(
        SelectExecutionPlan<T> plan,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var request = plan.Request;
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = CreateReadRequest(
                connection,
                request.Query.Sql,
                cmd => AddQueryParameters(cmd, request.FeatureQuery, request.LayerId, request.Query.WhereParameters)) with
            {
                Operation = plan.MetricName
            };

            var (items, totalCount) = connection.Transaction is null && ShouldUseCustomPagePlan(request.FeatureQuery)
                ? await ReadCustomPageRowsAsync(readRequest, plan, cancellationToken).ConfigureAwait(false)
                : await ReadSelectRowsAsync(readRequest, plan, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics(plan.MetricName, stopwatch.ElapsedMilliseconds, items.Length);
            RecordPerformanceQuery(plan.MetricName, request.LayerId, stopwatch.ElapsedMilliseconds, items.Length);
            RecordSlowQuery(plan.MetricName, stopwatch.ElapsedMilliseconds, request.LayerId, items.Length);

            return (items, totalCount);
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics(plan.MetricName + "_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task<(ImmutableArray<T> Items, long? TotalCount)> ReadSelectRowsAsync<T>(
        Honua.Db.Postgres.Features.Infrastructure.Caching.CachedPlanReadRequest readRequest,
        SelectExecutionPlan<T> plan,
        CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<T>(ResolveBuilderCapacity(plan.Request.FeatureQuery));
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var collection = new SelectRowCollection<T> { Reader = ownedReader.Reader, Features = features, Plan = plan };
        var totalCount = await CollectSelectRowsAsync(collection, cancellationToken).ConfigureAwait(false);
        return (features.DrainToImmutable(), totalCount);
    }

    private static async Task<(ImmutableArray<T> Items, long? TotalCount)> ReadCustomPageRowsAsync<T>(
        Honua.Db.Postgres.Features.Infrastructure.Caching.CachedPlanReadRequest readRequest,
        SelectExecutionPlan<T> plan,
        CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<T>(ResolveBuilderCapacity(plan.Request.FeatureQuery));
        var (batch, batchReader) = await ExecuteCustomPageReaderAsync(readRequest, cancellationToken).ConfigureAwait(false);
        long? totalCount;
        await using (batch)
        await using (batchReader)
        {
            var collection = new SelectRowCollection<T> { Reader = batchReader, Features = features, Plan = plan };
            totalCount = await CollectSelectRowsAsync(collection, cancellationToken).ConfigureAwait(false);
        }

        return (features.DrainToImmutable(), totalCount);
    }

    private sealed class SelectRowCollection<T>
    {
        public required NpgsqlDataReader Reader { get; init; }
        public required ImmutableArray<T>.Builder Features { get; init; }
        public required SelectExecutionPlan<T> Plan { get; init; }
    }

    private static async Task<long?> CollectSelectRowsAsync<T>(
        SelectRowCollection<T> collection,
        CancellationToken cancellationToken)
    {
        var reader = collection.Reader;
        var plan = collection.Plan;
        long? totalCount = null;
        var ordinals = FeatureRowOrdinals.Resolve(reader);
        var rowContext = new FeatureRowReadContext
        {
            AttributesReader = new FeatureAttributeReadContext(plan.Request.FeatureQuery.JsonFields),
            Ordinals = ordinals,
            TotalCountMode = plan.TotalCountMode
        };
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!totalCount.HasValue &&
                ordinals.TotalCountOrdinal >= 0 &&
                !reader.IsDBNull(ordinals.TotalCountOrdinal))
            {
                totalCount = reader.GetFieldValue<long>(ordinals.TotalCountOrdinal);
            }

            collection.Features.Add(plan.ReadRow(reader, rowContext));
        }

        return totalCount;
    }

    private async IAsyncEnumerable<T> StreamRowsAsync<T>(
        SelectQueryRequest request,
        Func<NpgsqlDataReader, FeatureRowReadContext, T> readRow,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var budgetTransaction = await BeginBudgetTransactionAsync(connection, request.FeatureQuery, cancellationToken)
            .ConfigureAwait(false);
        var readRequest = CreateReadRequest(
            connection,
            request.Query.Sql,
            cmd => AddQueryParameters(cmd, request.FeatureQuery, request.LayerId, request.Query.WhereParameters)) with
        {
            Operation = "stream_select",
            Transaction = budgetTransaction ?? connection.Transaction,
            CommandTimeoutSeconds = budgetTransaction is null
                ? _queryTimeoutSeconds
                : TransactionStatementBudget.CommandTimeoutSeconds(request.FeatureQuery.StatementBudget!.Value)
        };

        await using (var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false))
        {
            var reader = ownedReader.Reader;
            var rowContext = new FeatureRowReadContext
            {
                AttributesReader = new FeatureAttributeReadContext(request.FeatureQuery.JsonFields),
                Ordinals = FeatureRowOrdinals.Resolve(reader)
            };
            while (await reader.ReadAsync(cancellationToken))
            {
                yield return readRow(reader, rowContext);
            }
        }

        if (budgetTransaction is not null)
        {
            await budgetTransaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // A caller-owned transaction keeps its own settings; only an owned connection opens the budget transaction.
    private static async Task<NpgsqlTransaction?> BeginBudgetTransactionAsync(
        NpgsqlConnectionLease connection,
        FeatureQuery featureQuery,
        CancellationToken cancellationToken)
    {
        if (featureQuery.StatementBudget is not { } budget || connection.Transaction is not null)
        {
            return null;
        }

        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TransactionStatementBudget.ApplyAsync(transaction, budget, cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
