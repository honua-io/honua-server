// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Infrastructure.Middleware;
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
        => $"/api/v1/admin/jobs/{Uri.EscapeDataString(operationId)}";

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
            ConnectionId = ManagedDataConnection.Id,
            ConnectionKey = ManagedDataConnection.Id.ToString("D"),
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
