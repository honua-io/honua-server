// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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

    internal static bool TryParse(
        IReadOnlyDictionary<string, string>? parameters,
        out LayerFeatureCleanupJobPayload? payload)
    {
        payload = null;
        if (parameters is null || !parameters.TryGetValue(ParameterName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            payload = JsonSerializer.Deserialize(raw, LayerPublishingJsonContext.Default.LayerFeatureCleanupJobPayload);
            return payload is { LayerIds.Length: > 0, BatchSize: > 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

internal sealed record LayerFeatureCleanupEnqueueRequest(
    Guid ConnectionId,
    string ConnectionKey,
    LayerDeletionTarget Target,
    LayerDeletionResult Result);

internal sealed record LayerFeatureCleanupDispatchOutcome(string JobId, string StatusUrl, string Status);

internal static partial class LayerFeatureCleanupDispatcher
{
    private const string OperationPrefix = "layer-cleanup-";
    private const string LookupPrefix = "layer-delete:conn:";
    private static readonly TimeSpan IdempotentRetryWindow = TimeSpan.FromMinutes(15);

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
        var options = services.GetService<IOptions<LayerPublishingOptions>>()?.Value ?? new LayerPublishingOptions();
        var batchSize = options.GetValidatedFeatureCleanupBatchSize();
        var tenantId = services.GetService<ITenantContext>()?.TenantId;
        var currentSchema = services.GetService<ISchemaContext>()?.CurrentSchema;
        var layerIds = request.Result.PendingFeatureCleanupLayerIds.Distinct().Order().ToArray();

        var payload = new LayerFeatureCleanupJobPayload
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

        var jobStore = services.GetService<IExecutionJobStore>();
        var jobQueue = services.GetService<IJobQueue>();
        var operationId = OperationPrefix + Guid.NewGuid().ToString("N");
        var statusUrl = StatusUrl(operationId);

        if (jobStore is null || jobQueue is null)
        {
            var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
            var stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
            _ = Task.Run(() => LayerFeatureCleanupWork.RunInProcessAsync(scopeFactory, logger, payload, stopping), CancellationToken.None);
            return new LayerFeatureCleanupDispatchOutcome(operationId, statusUrl, "queued");
        }

        var job = BuildJobRecord(operationId, request, payload);
        if (!await jobStore.TryCreateAsync(job, cancellationToken: CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Failed to create layer feature cleanup job '{operationId}'.");
        }

        await jobQueue.EnqueueAsync(operationId, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        Log.JobEnqueued(logger, operationId, layerIds.Length);
        return new LayerFeatureCleanupDispatchOutcome(operationId, statusUrl, "queued");
    }

    internal static async Task<LayerDeletionResult?> TryFindRecentCleanupAsync(
        Guid connectionId,
        LayerDeletionTarget target,
        HttpContext context)
    {
        var jobStore = context.RequestServices.GetService<IExecutionJobStore>();
        if (jobStore is null)
        {
            return null;
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var page = await jobStore.QueryAsync(new ExecutionJobQuery
        {
            Kind = ExecutionJobKind.LayerFeatureCleanup,
            ResourceRef = TargetLookupKey(connectionId, target),
            ApplyTenantScope = !string.IsNullOrWhiteSpace(tenantId),
            TenantId = tenantId,
            Limit = 1,
        }, context.RequestAborted).ConfigureAwait(false);
        var job = page.Items.Count > 0 ? page.Items[0] : null;
        if (job is null)
        {
            return null;
        }

        var cutoff = DateTimeOffset.UtcNow - IdempotentRetryWindow;
        if (job.CompletedAt is { } completedAt && completedAt < cutoff)
        {
            return null;
        }

        if (!LayerFeatureCleanupJobPayload.TryParse(job.Spec.Parameters, out var payload))
        {
            payload = null;
        }
        var layerIds = payload?.LayerIds
            ?? (target.StorageLayerId is { } id ? [id] : []);
        var isCompleted = job.Status == ExecutionJobStatus.Succeeded;
        return new LayerDeletionResult
        {
            DeletedStorageLayerIds = layerIds,
            UnlinkedStorageLayerIds = [],
            ServiceNames = payload?.ServiceNames ?? (target.ServiceName is { } svc ? [svc] : []),
            DeletedServiceName = payload?.DeletedServiceName ?? target.ServiceName,
            DeletedFeatureRows = 0,
            PendingFeatureCleanupLayerIds = isCompleted ? [] : layerIds,
            FeatureCleanupJobId = job.OperationId,
            FeatureCleanupStatusUrl = StatusUrl(job.OperationId),
            FeatureCleanupStatus = job.Status.ToString().ToLowerInvariant(),
            DeletedReplicaIds = [],
            DeletedExportIds = [],
        };
    }

    private static ExecutionJobRecord BuildJobRecord(
        string operationId,
        LayerFeatureCleanupEnqueueRequest request,
        LayerFeatureCleanupJobPayload payload)
    {
        var now = DateTimeOffset.UtcNow;
        var resourceRefs = new List<string> { TargetLookupKey(request.ConnectionId, request.Target) };
        foreach (var layerId in payload.LayerIds)
        {
            var layerKey = TargetLookupKey(request.ConnectionId, LayerDeletionTarget.Layer(layerId));
            if (!resourceRefs.Contains(layerKey, StringComparer.Ordinal))
            {
                resourceRefs.Add(layerKey);
            }
        }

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
            Spec = new ExecutionJobSpec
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
            },
        };
    }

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
        if (!LayerFeatureCleanupJobPayload.TryParse(job.Spec.Parameters, out var payload) || payload is null)
        {
            return Task.FromResult(JobExecutionResult.Failed("Invalid layer feature cleanup job payload.") with
            {
                IsRetryable = false
            });
        }

        return LayerFeatureCleanupWork.ExecuteAsync(scopeFactory, logger, new(payload, context), cancellationToken);
    }
}

internal readonly record struct LayerFeatureCleanupExecution(
    LayerFeatureCleanupJobPayload Payload,
    IJobExecutionContext? Context);

internal static partial class LayerFeatureCleanupWork
{
    internal static async Task RunInProcessAsync(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        LayerFeatureCleanupJobPayload payload,
        CancellationToken stoppingToken)
    {
        try
        {
            _ = await ExecuteAsync(scopeFactory, logger, new(payload, null), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown interrupts in-process fallback cleanly.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                Log.CleanupFailed(logger, string.Join(',', payload.LayerIds), ex);
            }
        }
    }

    internal static async Task<JobExecutionResult> ExecuteAsync(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        LayerFeatureCleanupExecution execution,
        CancellationToken cancellationToken)
    {
        var payload = execution.Payload;
        var context = execution.Context;
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!string.IsNullOrWhiteSpace(payload.TenantId))
        {
            services.GetService<RequestTenantContext>()?.Set(payload.TenantId, TenantContextSource.Header);
        }

        if (services.GetService<ISchemaContext>() is SchemaContext schema && !string.IsNullOrWhiteSpace(payload.CurrentSchema))
        {
            schema.CurrentSchema = payload.CurrentSchema;
        }

        var resolver = services.GetRequiredService<ISecureConnectionResolver>();
        var publishing = services.GetRequiredService<ILayerPublishingService>();
        var connectionString = payload.ConnectionId != Guid.Empty
            ? await resolver.ResolveConnectionStringAsync(payload.ConnectionId, cancellationToken).ConfigureAwait(false)
            : await resolver.ResolveConnectionStringAsync(payload.ConnectionKey, cancellationToken).ConfigureAwait(false);

        long totalDeleted = 0;
        var batchNumber = 0;
        var batchRequest = new FeatureCleanupBatchRequest(payload.LayerIds, payload.BatchSize);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deleted = await publishing.DeleteOrphanedFeatureRowsBatchAsync(
                connectionString, batchRequest, cancellationToken).ConfigureAwait(false);
            totalDeleted += deleted;
            batchNumber++;
            if (context is not null)
            {
                await context.ReportProgressAsync(
                    deleted < payload.BatchSize ? 100d : null,
                    FormattableString.Invariant($"Deleted {totalDeleted} feature rows ({batchNumber} batch(es))"),
                    cancellationToken).ConfigureAwait(false);
            }

            if (deleted < payload.BatchSize)
            {
                break;
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            Log.CleanupCompleted(logger, string.Join(',', payload.LayerIds), totalDeleted, batchNumber);
        }

        return JobExecutionResult.Succeeded();
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9669, Level = LogLevel.Information, Message = "Completed background feature cleanup for layers [{LayerIds}]: deleted {DeletedRows} rows in {BatchCount} batch(es)")]
        public static partial void CleanupCompleted(ILogger logger, string layerIds, long deletedRows, int batchCount);

        [LoggerMessage(EventId = 9670, Level = LogLevel.Error, Message = "Background feature cleanup failed for layers [{LayerIds}]")]
        public static partial void CleanupFailed(ILogger logger, string layerIds, Exception exception);
    }
}
