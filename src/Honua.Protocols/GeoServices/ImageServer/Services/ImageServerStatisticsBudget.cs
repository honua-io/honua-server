// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

// The request wait is separate from the statistics backfill: timing out returns an empty response and does not cancel the single-flight computation or its database lease.
internal static class ImageServerStatisticsBudget
{
    internal enum TenantScopeMode
    {
        Explicit = 0,
        SingleTenantDefaultWithLegacy = 1,
    }

    internal readonly record struct StatisticsScope()
    {
        public string? SchemaName { get; init; }
        public string? TenantId { get; init; }
        public TenantContextSource TenantSource { get; init; } = TenantContextSource.Anonymous;
        public TenantScopeMode Mode { get; init; } = TenantScopeMode.Explicit;
    }

    internal readonly record struct StatisticsOperationKey()
    {
        public string? SchemaName { get; init; }
        public required int LayerId { get; init; }
        public required IEnumerable<long> RasterIds { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public int[]? Bands { get; init; }
        public string? TenantId { get; init; }
    }

    internal readonly record struct StatisticsBackfillRequest<T>()
    {
        public required IServiceScopeFactory ScopeFactory { get; init; }
        public required string OperationKey { get; init; }
        public required StatisticsScope Scope { get; init; }
        public required Func<IServiceProvider, CancellationToken, Task<T[]>> Operation { get; init; }
        public required Action OnBudgetExceeded { get; init; }
        public required TimeSpan Budget { get; init; }
    }

    internal static StatisticsScope CaptureScope(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var schemaName = context.RequestServices.GetService<ISchemaContext>()?.CurrentSchema;
        var tenant = context.RequestServices.GetService<ITenantContext>();
        var mode = tenant is RequestTenantContext { IncludesLegacyUnassigned: true }
            ? TenantScopeMode.SingleTenantDefaultWithLegacy
            : TenantScopeMode.Explicit;
        return new StatisticsScope
        {
            SchemaName = schemaName,
            TenantId = tenant?.TenantId,
            TenantSource = tenant?.Source ?? TenantContextSource.Anonymous,
            Mode = mode,
        };
    }
    private static class PersistedBackfills<T>
    {
        internal static readonly ConcurrentDictionary<string, Lazy<Task<T[]>>> ByKey =
            new(StringComparer.Ordinal);
    }

    // The wait stays below the outer request deadline so this response returns before that deadline races the caller.
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // The incomplete fallback is replaced by the background backfill moments later, so no cache may keep it.
    public static Action MarkResponseIncomplete(HttpResponse response, ILogger logger, int layerId)
        => () =>
        {
            response.Headers.CacheControl = "no-store";
            ImageServerLog.StatisticsComputeBudgetExceeded(logger, layerId, Timeout.TotalSeconds);
        };

    // A budget timeout returns an empty array instead of the cancellation, while a client disconnect still propagates.
    public static Task<T[]> ResolveAsync<T>(
        IServiceScopeFactory scopeFactory,
        string operationKey,
        string? schemaName,
        Func<IServiceProvider, CancellationToken, Task<T[]>> operation,
        Action onBudgetExceeded,
        CancellationToken requestAborted)
        => ResolveAsync(
            scopeFactory, operationKey, schemaName, operation,
            onBudgetExceeded, Timeout, requestAborted);

    // A histogram scan that exceeds the response budget is cancelled, because letting that SQL outlive the response does not fill a cache.
    public static Task<T[]> ResolveCancellableAsync<T>(
        Func<CancellationToken, Task<T[]>> operation,
        Action onBudgetExceeded,
        CancellationToken requestAborted)
        => ResolveCancellableAsync(operation, onBudgetExceeded, Timeout, requestAborted);

    internal static async Task<T[]> ResolveAsync<T>(
        IServiceScopeFactory scopeFactory,
        string operationKey,
        string? schemaName,
        Func<IServiceProvider, CancellationToken, Task<T[]>> operation,
        Action onBudgetExceeded,
        TimeSpan budget,
        CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);

        // The backfill owns an independent scope so request completion cannot dispose its
        // Postgres provider or release query-admission slots while SQL is still running.
        // Do not pass the request/budget token into it: Postgres uses that token for both
        // ST_SummaryStats and transaction commit, and cancelling it at the response deadline
        // would roll back the single-flight backfill forever.
        // Share one owned operation per exact raster/mosaic key. Postgres serializes the
        // persisted computation with an advisory lock, but that lock alone would leave
        // every duplicate caller holding a scope and connection while queued. Only the
        // dictionary winner starts work; all other callers wait on the same task.
        var candidate = new Lazy<Task<T[]>>(
            () => RunInOwnedScopeAsync(scopeFactory, schemaName, operation),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var shared = PersistedBackfills<T>.ByKey.GetOrAdd(operationKey, candidate);
        var operationTask = shared.Value;
        if (ReferenceEquals(shared, candidate))
        {
            _ = operationTask.ContinueWith(
                _ => PersistedBackfills<T>.ByKey.TryRemove(
                    new KeyValuePair<string, Lazy<Task<T[]>>>(operationKey, shared)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        try
        {
            return await operationTask.WaitAsync(budget, requestAborted).ConfigureAwait(false);
        }
        catch (RasterStatisticsBudgetExceededException)
        {
            onBudgetExceeded();
            return [];
        }
        catch (TimeoutException)
        {
            ObserveBackgroundFault(operationTask);
            onBudgetExceeded();
            return [];
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            ObserveBackgroundFault(operationTask);
            throw;
        }
    }

    internal static Task<T[]> ResolveAsync<T>(
        StatisticsBackfillRequest<T> request,
        CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(request.ScopeFactory);
        ArgumentNullException.ThrowIfNull(request.Operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        var operationTask = AcquireSharedBackfill(request);
        return AwaitBackfillResultAsync(operationTask, request, requestAborted);
    }

    private static Task<T[]> AcquireSharedBackfill<T>(StatisticsBackfillRequest<T> request)
    {
        var candidate = new Lazy<Task<T[]>>(
            () => RunInOwnedScopeAsync(request.ScopeFactory, request.Scope, request.Operation),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var shared = PersistedBackfills<T>.ByKey.GetOrAdd(request.OperationKey, candidate);
        var task = shared.Value;
        if (ReferenceEquals(shared, candidate))
        {
            _ = task.ContinueWith(
                _ => PersistedBackfills<T>.ByKey.TryRemove(
                    new KeyValuePair<string, Lazy<Task<T[]>>>(request.OperationKey, shared)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return task;
    }

    private static async Task<T[]> AwaitBackfillResultAsync<T>(
        Task<T[]> operationTask,
        StatisticsBackfillRequest<T> request,
        CancellationToken requestAborted)
    {
        try
        {
            return await operationTask.WaitAsync(request.Budget, requestAborted).ConfigureAwait(false);
        }
        catch (RasterStatisticsBudgetExceededException)
        {
            request.OnBudgetExceeded();
            return [];
        }
        catch (TimeoutException)
        {
            ObserveBackgroundFault(operationTask);
            request.OnBudgetExceeded();
            return [];
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            ObserveBackgroundFault(operationTask);
            throw;
        }
    }

    internal static string CreateStatisticsOperationKey(
        string? schemaName,
        int layerId,
        IEnumerable<long> rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands = null)
        => CreateStatisticsOperationKey(new StatisticsOperationKey
        {
            SchemaName = schemaName,
            LayerId = layerId,
            RasterIds = rasterIds,
            MergeStrategy = mergeStrategy,
            Bands = bands,
        });

    internal static string CreateStatisticsOperationKey(StatisticsOperationKey key)
    {
        var tenantKey = string.IsNullOrWhiteSpace(key.TenantId)
            ? "<default>"
            : key.TenantId.Replace("|", "||", StringComparison.Ordinal);
        var schemaKey = key.SchemaName is null
            ? "<default>"
            : key.SchemaName.Replace("|", "||", StringComparison.Ordinal);
        var selectionKey = key.Bands is null ? string.Empty : $"|bands:{string.Join(",", key.Bands)}";
        return $"image-statistics:{tenantKey}|{schemaKey}|{key.LayerId}|{(int)key.MergeStrategy}|{string.Join(",", key.RasterIds)}{selectionKey}";
    }

    internal static async Task<T[]> ResolveCancellableAsync<T>(
        Func<CancellationToken, Task<T[]>> operation,
        Action onBudgetExceeded,
        TimeSpan budget,
        CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(operation);

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        var operationTask = operation(operationCts.Token);
        try
        {
            return await operationTask.WaitAsync(budget, requestAborted).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await operationCts.CancelAsync().ConfigureAwait(false);
            ObserveBackgroundFault(operationTask);
            onBudgetExceeded();
            return [];
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            await operationCts.CancelAsync().ConfigureAwait(false);
            ObserveBackgroundFault(operationTask);
            throw;
        }
    }

    private static Task<T[]> RunInOwnedScopeAsync<T>(
        IServiceScopeFactory scopeFactory,
        string? schemaName,
        Func<IServiceProvider, CancellationToken, Task<T[]>> operation)
        => RunInOwnedScopeAsync(scopeFactory, new StatisticsScope { SchemaName = schemaName }, operation);

    private static async Task<T[]> RunInOwnedScopeAsync<T>(
        IServiceScopeFactory scopeFactory,
        StatisticsScope scopeContext,
        Func<IServiceProvider, CancellationToken, Task<T[]>> operation)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var schemaContext = scope.ServiceProvider.GetService<SchemaContext>();
        if (scopeContext.SchemaName is not null && schemaContext is null)
        {
            throw new InvalidOperationException(
                $"The owned statistics scope cannot restore schema context '{scopeContext.SchemaName}'.");
        }

        var previousSchema = schemaContext?.CurrentSchema;
        var (tenantContext, previousTenant) = ApplyTenantScope(scope.ServiceProvider, scopeContext);
        try
        {
            if (schemaContext is not null)
            {
                schemaContext.CurrentSchema = scopeContext.SchemaName;
            }

            return await operation(scope.ServiceProvider, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (schemaContext is not null)
            {
                schemaContext.CurrentSchema = previousSchema;
            }

            if (tenantContext is not null)
            {
                SetTenantState(tenantContext, previousTenant);
            }
        }
    }

    private static (RequestTenantContext? Context, StatisticsScope Previous) ApplyTenantScope(
        IServiceProvider provider,
        StatisticsScope scopeContext)
    {
        var tenantContext = provider.GetService<RequestTenantContext>();
        if (scopeContext.TenantId is not null && tenantContext is null)
        {
            throw new InvalidOperationException(
                $"The owned statistics scope cannot restore tenant context '{scopeContext.TenantId}'.");
        }

        if (tenantContext is null || scopeContext.TenantId is null)
        {
            return default;
        }

        var previous = new StatisticsScope
        {
            SchemaName = scopeContext.SchemaName,
            TenantId = tenantContext.TenantId,
            TenantSource = tenantContext.Source,
            Mode = tenantContext.IncludesLegacyUnassigned
                ? TenantScopeMode.SingleTenantDefaultWithLegacy
                : TenantScopeMode.Explicit,
        };
        SetTenantState(tenantContext, scopeContext);
        return (tenantContext, previous);
    }

    private static void SetTenantState(RequestTenantContext context, StatisticsScope scope)
    {
        if (scope.TenantSource == TenantContextSource.Default && scope.Mode == TenantScopeMode.SingleTenantDefaultWithLegacy)
        {
            context.SetSingleTenantDefault(scope.TenantId);
        }
        else
        {
            context.Set(scope.TenantId, scope.TenantSource);
        }
    }

    private static void ObserveBackgroundFault<T>(Task<T[]> operationTask)
    {
        _ = operationTask.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
