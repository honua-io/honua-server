// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal sealed record LayerFeatureCleanupJobPayload
{
    internal const string ParameterName = "payload";

    public required Guid ConnectionId { get; init; }

    public required string ConnectionKey { get; init; }

    public required int[] LayerIds { get; init; }

    public string? DeletedServiceName { get; init; }

    public string[] ServiceNames { get; init; } = [];

    public int BatchSize { get; init; } = LayerPublishingOptions.DefaultFeatureCleanupBatchSize;

    public string? TenantId { get; init; }

    public string? CurrentSchema { get; init; }

    internal string ToJson()
        => JsonSerializer.Serialize(this, LayerPublishingJsonContext.Default.LayerFeatureCleanupJobPayload);

    internal static LayerFeatureCleanupJobPayload? ParseOrNull(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || !parameters.TryGetValue(ParameterName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize(raw, LayerPublishingJsonContext.Default.LayerFeatureCleanupJobPayload);
            return payload is { LayerIds.Length: > 0, BatchSize: > 0 } ? payload : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record LayerFeatureCleanupEnqueueRequest
{
    public required Guid ConnectionId { get; init; }

    public required string ConnectionKey { get; init; }

    public required LayerDeletionTarget Target { get; init; }

    public required LayerDeletionResult Result { get; init; }
}

internal sealed record LayerFeatureCleanupDispatchOutcome(string JobId, string StatusUrl, string Status);

internal static partial class LayerFeatureCleanupDispatcher
{
    private const string OperationPrefix = "layer-cleanup-";
    private const string LookupPrefix = "layer-delete:conn:";
    private static readonly TimeSpan IdempotentRetryWindow = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, InProcessCleanupRecord> RecentInProcess = new(StringComparer.Ordinal);

    private sealed class InProcessCleanupRecord(string operationId, LayerFeatureCleanupJobPayload payload, DateTimeOffset createdAt)
    {
        public string OperationId { get; } = operationId;
        public LayerFeatureCleanupJobPayload Payload { get; } = payload;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public volatile string Status = "queued";
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private sealed record InProcessDispatchContext
    {
        public required string OperationId { get; init; }
        public required string StatusUrl { get; init; }
        public required LayerFeatureCleanupEnqueueRequest Request { get; init; }
        public required LayerFeatureCleanupJobPayload Payload { get; init; }
    }

    private sealed record ReplaySpec
    {
        public required string OperationId { get; init; }
        public required string Status { get; init; }
        public LayerFeatureCleanupJobPayload? Payload { get; init; }
        public required LayerDeletionTarget Target { get; init; }
    }

    internal static string StatusUrl(string operationId)
        => $"/api/v1/admin/operations/{Uri.EscapeDataString(operationId)}";

    internal static string TargetLookupKey(Guid connectionId, LayerDeletionTarget target)
        => target.ServiceName is { } serviceName
            ? $"{LookupPrefix}{connectionId:D}:service:{serviceName.Trim().ToLowerInvariant()}"
            : $"{LookupPrefix}{connectionId:D}:layer:{target.StorageLayerId!.Value.ToString(CultureInfo.InvariantCulture)}";

    internal static async Task<LayerFeatureCleanupDispatchOutcome> EnqueueAsync(
        LayerFeatureCleanupEnqueueRequest request,
        HttpContext context,
        ILogger logger)
    {
        var services = context.RequestServices;
        var payload = BuildPayload(request, services);
        var operationId = OperationPrefix + Guid.NewGuid().ToString("N");
        var statusUrl = StatusUrl(operationId);

        var jobStore = services.GetService<IExecutionJobStore>();
        var jobQueue = services.GetService<IJobQueue>();
        if (jobStore is null || jobQueue is null)
        {
            return EnqueueInProcessFallback(
                new InProcessDispatchContext
                {
                    OperationId = operationId,
                    StatusUrl = statusUrl,
                    Request = request,
                    Payload = payload,
                },
                services,
                logger);
        }

        var job = BuildJobRecord(operationId, request, payload);
        if (!await jobStore.TryCreateAsync(job, cancellationToken: CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Failed to create layer feature cleanup job '{operationId}'.");
        }

        await jobQueue.EnqueueAsync(operationId, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        Log.JobEnqueued(logger, operationId, payload.LayerIds.Length);
        return new LayerFeatureCleanupDispatchOutcome(operationId, statusUrl, "queued");
    }

    private static LayerFeatureCleanupJobPayload BuildPayload(
        LayerFeatureCleanupEnqueueRequest request,
        IServiceProvider services)
    {
        var options = services.GetService<IOptions<LayerPublishingOptions>>()?.Value ?? new LayerPublishingOptions();
        var batchSize = options.GetValidatedFeatureCleanupBatchSize();
        var tenantId = services.GetService<ITenantContext>()?.TenantId;
        var currentSchema = services.GetService<ISchemaContext>()?.CurrentSchema;
        var layerIds = request.Result.PendingFeatureCleanupLayerIds.Distinct().Order().ToArray();

        return new LayerFeatureCleanupJobPayload
        {
            ConnectionId = request.ConnectionId,
            ConnectionKey = request.ConnectionKey,
            LayerIds = layerIds,
            DeletedServiceName = request.Result.DeletedServiceName,
            ServiceNames = request.Result.ServiceNames.ToArray(),
            BatchSize = batchSize,
            TenantId = tenantId,
            CurrentSchema = currentSchema,
        };
    }

    private static LayerFeatureCleanupDispatchOutcome EnqueueInProcessFallback(
        InProcessDispatchContext dispatch,
        IServiceProvider services,
        ILogger logger)
    {
        var record = RegisterInProcessCleanup(dispatch.OperationId, dispatch.Request, dispatch.Payload);
        var runtime = new LayerFeatureCleanupRuntime(services.GetRequiredService<IServiceScopeFactory>(), logger);
        var stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            var succeeded = await LayerFeatureCleanupWork
                .RunInProcessAsync(runtime, dispatch.Payload, stopping)
                .ConfigureAwait(false);
            record.Status = succeeded ? "succeeded" : "failed";
            record.CompletedAt = DateTimeOffset.UtcNow;
        }, CancellationToken.None);
        return new LayerFeatureCleanupDispatchOutcome(dispatch.OperationId, dispatch.StatusUrl, "queued");
    }

    private static InProcessCleanupRecord RegisterInProcessCleanup(
        string operationId,
        LayerFeatureCleanupEnqueueRequest request,
        LayerFeatureCleanupJobPayload payload)
    {
        PruneExpiredInProcess();
        var record = new InProcessCleanupRecord(operationId, payload, DateTimeOffset.UtcNow);
        foreach (var key in BuildTargetLookupKeys(request, payload))
        {
            RecentInProcess[key] = record;
        }

        return record;
    }

    private static void PruneExpiredInProcess()
    {
        var cutoff = DateTimeOffset.UtcNow - IdempotentRetryWindow;
        foreach (var pair in RecentInProcess)
        {
            var timestamp = pair.Value.CompletedAt ?? pair.Value.CreatedAt;
            if (timestamp < cutoff)
            {
                RecentInProcess.TryRemove(pair.Key, out _);
            }
        }
    }

    internal static async Task<LayerDeletionResult?> TryFindRecentCleanupAsync(
        Guid connectionId,
        LayerDeletionTarget target,
        HttpContext context)
    {
        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var lookupKey = TargetLookupKey(connectionId, target);
        var jobStore = context.RequestServices.GetService<IExecutionJobStore>();
        if (jobStore is null)
        {
            return TryFindRecentInProcess(lookupKey, target, tenantId);
        }

        var job = await QueryLatestCleanupJobAsync(
            jobStore, new CleanupLookup(lookupKey, tenantId), context.RequestAborted).ConfigureAwait(false);
        if (job is null)
        {
            return TryFindRecentInProcess(lookupKey, target, tenantId);
        }

        var cutoff = DateTimeOffset.UtcNow - IdempotentRetryWindow;
        if (job.CompletedAt is { } completedAt && completedAt < cutoff)
        {
            return null;
        }

        return BuildReplayResult(new ReplaySpec
        {
            OperationId = job.OperationId,
            Status = job.Status.ToString().ToLowerInvariant(),
            Payload = LayerFeatureCleanupJobPayload.ParseOrNull(job.Spec.Parameters),
            Target = target,
        });
    }

    private readonly record struct CleanupLookup(string LookupKey, string? TenantId);

    private static async Task<ExecutionJobRecord?> QueryLatestCleanupJobAsync(
        IExecutionJobStore jobStore,
        CleanupLookup lookup,
        CancellationToken cancellationToken)
    {
        var page = await jobStore.QueryAsync(new ExecutionJobQuery
        {
            Kind = ExecutionJobKind.LayerFeatureCleanup,
            ResourceRef = lookup.LookupKey,
            ApplyTenantScope = !string.IsNullOrWhiteSpace(lookup.TenantId),
            TenantId = lookup.TenantId,
            Limit = 1,
        }, cancellationToken).ConfigureAwait(false);
        return page.Items.Count > 0 ? page.Items[0] : null;
    }

    private static LayerDeletionResult? TryFindRecentInProcess(
        string lookupKey,
        LayerDeletionTarget target,
        string? tenantId)
    {
        if (!RecentInProcess.TryGetValue(lookupKey, out var record))
        {
            return null;
        }

        var cutoff = DateTimeOffset.UtcNow - IdempotentRetryWindow;
        if (record.CompletedAt is { } completedAt && completedAt < cutoff)
        {
            RecentInProcess.TryRemove(lookupKey, out _);
            return null;
        }

        if (!string.Equals(record.Payload.TenantId, tenantId, StringComparison.Ordinal))
        {
            return null;
        }

        return BuildReplayResult(new ReplaySpec
        {
            OperationId = record.OperationId,
            Status = record.Status,
            Payload = record.Payload,
            Target = target,
        });
    }

    private static LayerDeletionResult BuildReplayResult(ReplaySpec spec)
    {
        var layerIds = spec.Payload?.LayerIds
            ?? (spec.Target.StorageLayerId is { } id ? [id] : []);
        var isCompleted = string.Equals(spec.Status, "succeeded", StringComparison.Ordinal);
        return new LayerDeletionResult
        {
            DeletedStorageLayerIds = layerIds,
            UnlinkedStorageLayerIds = [],
            ServiceNames = spec.Payload?.ServiceNames ?? (spec.Target.ServiceName is { } svc ? [svc] : []),
            DeletedServiceName = spec.Payload?.DeletedServiceName ?? spec.Target.ServiceName,
            DeletedFeatureRows = 0,
            PendingFeatureCleanupLayerIds = isCompleted ? [] : layerIds,
            FeatureCleanupJobId = spec.OperationId,
            FeatureCleanupStatusUrl = StatusUrl(spec.OperationId),
            FeatureCleanupStatus = spec.Status,
            DeletedReplicaIds = [],
            DeletedExportIds = [],
        };
    }

    private static List<string> BuildTargetLookupKeys(
        LayerFeatureCleanupEnqueueRequest request,
        LayerFeatureCleanupJobPayload payload)
    {
        var resourceRefs = new List<string> { TargetLookupKey(request.ConnectionId, request.Target) };
        foreach (var layerId in payload.LayerIds)
        {
            var layerKey = TargetLookupKey(request.ConnectionId, LayerDeletionTarget.Layer(layerId));
            if (!resourceRefs.Contains(layerKey, StringComparer.Ordinal))
            {
                resourceRefs.Add(layerKey);
            }
        }

        return resourceRefs;
    }

    private static ExecutionJobRecord BuildJobRecord(
        string operationId,
        LayerFeatureCleanupEnqueueRequest request,
        LayerFeatureCleanupJobPayload payload)
    {
        var now = DateTimeOffset.UtcNow;
        var resourceRefs = BuildTargetLookupKeys(request, payload);
        var audit = ControlPlaneTelemetry.WithSubmissionTraceContext(
            new OperationAuditInfo { TenantId = payload.TenantId },
            Activity.Current);
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Queued for feature cleanup",
            Audit = audit,
            TimeoutPolicy = JobTimeoutPolicy.LongRunning,
            Spec = BuildJobSpec(payload, resourceRefs),
        };
    }

    private static ExecutionJobSpec BuildJobSpec(
        LayerFeatureCleanupJobPayload payload,
        List<string> resourceRefs)
        => new()
        {
            Kind = ExecutionJobKind.LayerFeatureCleanup,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = LocalBatchComputeBackend.BackendId,
            WorkloadName = $"layer-cleanup:{string.Join(',', payload.LayerIds)}",
            ContractVersion = 1,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [LayerFeatureCleanupJobPayload.ParameterName] = payload.ToJson(),
                [ExecutionJobParameterKeys.ResourceRefs] = string.Join(
                    ExecutionJobParameterKeys.MetadataListSeparator, resourceRefs),
            },
        };

    private static partial class Log
    {
        [LoggerMessage(EventId = 9668, Level = LogLevel.Information, Message = "Enqueued background feature cleanup job {JobId} for {LayerCount} deleted layer(s)")]
        public static partial void JobEnqueued(ILogger logger, string jobId, int layerCount);
    }
}

internal sealed class LayerFeatureCleanupJobExecutor(
    IServiceScopeFactory scopeFactory,
    ILogger<LayerFeatureCleanupJobExecutor> logger) : IJobExecutor
{
    public ExecutionJobKind Kind => ExecutionJobKind.LayerFeatureCleanup;

    public Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);
        var payload = LayerFeatureCleanupJobPayload.ParseOrNull(job.Spec.Parameters);
        if (payload is null)
        {
            return Task.FromResult(JobExecutionResult.Failed("Invalid layer feature cleanup job payload.") with
            {
                IsRetryable = false
            });
        }

        var runtime = new LayerFeatureCleanupRuntime(scopeFactory, logger);
        return LayerFeatureCleanupWork.ExecuteAsync(runtime, new(payload, context), cancellationToken);
    }
}

internal readonly record struct LayerFeatureCleanupRuntime(IServiceScopeFactory ScopeFactory, ILogger Logger);

internal readonly record struct LayerFeatureCleanupExecution(
    LayerFeatureCleanupJobPayload Payload,
    IJobExecutionContext? Context);

internal static partial class LayerFeatureCleanupWork
{
    internal static async Task<bool> RunInProcessAsync(
        LayerFeatureCleanupRuntime runtime,
        LayerFeatureCleanupJobPayload payload,
        CancellationToken stoppingToken)
    {
        try
        {
            var result = await ExecuteAsync(runtime, new(payload, null), stoppingToken).ConfigureAwait(false);
            return result.Status == ExecutionJobStatus.Succeeded;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown interrupts in-process fallback cleanly.
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.CleanupFailed(runtime.Logger, payload.LayerIds.Length, ex);
            return false;
        }
    }

    internal static async Task<JobExecutionResult> ExecuteAsync(
        LayerFeatureCleanupRuntime runtime,
        LayerFeatureCleanupExecution execution,
        CancellationToken cancellationToken)
    {
        var payload = execution.Payload;
        await using var scope = runtime.ScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        ApplyTenantAndSchema(services, payload);
        var connectionString = await ResolveConnectionStringAsync(services, payload, cancellationToken)
            .ConfigureAwait(false);
        var publishing = services.GetRequiredService<ILayerPublishingService>();
        var (totalDeleted, batchNumber) = await DeleteAllBatchesAsync(
            publishing, new CleanupBatchRun(connectionString, execution), cancellationToken).ConfigureAwait(false);
        Log.CleanupCompleted(runtime.Logger, payload.LayerIds.Length, totalDeleted, batchNumber);
        return JobExecutionResult.Succeeded();
    }

    private static void ApplyTenantAndSchema(IServiceProvider services, LayerFeatureCleanupJobPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.TenantId))
        {
            services.GetService<RequestTenantContext>()?.Set(payload.TenantId, TenantContextSource.Header);
        }

        if (services.GetService<ISchemaContext>() is SchemaContext schema && !string.IsNullOrWhiteSpace(payload.CurrentSchema))
        {
            schema.CurrentSchema = payload.CurrentSchema;
        }
    }

    private static Task<string> ResolveConnectionStringAsync(
        IServiceProvider services,
        LayerFeatureCleanupJobPayload payload,
        CancellationToken cancellationToken)
    {
        var resolver = services.GetRequiredService<ISecureConnectionResolver>();
        return payload.ConnectionId != Guid.Empty
            ? resolver.ResolveConnectionStringAsync(payload.ConnectionId, cancellationToken)
            : resolver.ResolveConnectionStringAsync(payload.ConnectionKey, cancellationToken);
    }

    private readonly record struct CleanupBatchRun(string ConnectionString, LayerFeatureCleanupExecution Execution);

    private static async Task<(long TotalDeleted, int BatchNumber)> DeleteAllBatchesAsync(
        ILayerPublishingService publishing,
        CleanupBatchRun run,
        CancellationToken cancellationToken)
    {
        var payload = run.Execution.Payload;
        long totalDeleted = 0;
        var batchNumber = 0;
        var batchRequest = new FeatureCleanupBatchRequest(payload.LayerIds, payload.BatchSize);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deleted = await publishing.DeleteOrphanedFeatureRowsBatchAsync(
                run.ConnectionString, batchRequest, cancellationToken).ConfigureAwait(false);
            totalDeleted += deleted;
            batchNumber++;
            if (run.Execution.Context is { } context)
            {
                await context.ReportProgressAsync(
                    deleted < payload.BatchSize ? 100d : null,
                    FormattableString.Invariant($"Deleted {totalDeleted} feature rows ({batchNumber} batch(es))"),
                    cancellationToken).ConfigureAwait(false);
            }

            if (deleted < payload.BatchSize)
            {
                return (totalDeleted, batchNumber);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9669, Level = LogLevel.Information, Message = "Completed background feature cleanup for {LayerCount} layer(s): deleted {DeletedRows} rows in {BatchCount} batch(es)")]
        public static partial void CleanupCompleted(ILogger logger, int layerCount, long deletedRows, int batchCount);

        [LoggerMessage(EventId = 9670, Level = LogLevel.Error, Message = "Background feature cleanup failed for {LayerCount} layer(s)")]
        public static partial void CleanupFailed(ILogger logger, int layerCount, Exception exception);
    }
}
