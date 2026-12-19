// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Routing;

// The executor opens a scope per job because the routing stores are scoped, and it never writes the active generation's solve tables.
internal sealed partial class NetworkTopologyRebuildJobExecutor : IJobExecutor
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    internal TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(40);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<NetworkTopologyRebuildJobExecutor> _logger;

    public NetworkTopologyRebuildJobExecutor(
        IServiceScopeFactory scopeFactory,
        ILogger<NetworkTopologyRebuildJobExecutor> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ExecutionJobKind Kind => ExecutionJobKind.NetworkTopologyRebuild;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        if (!NetworkTopologyRebuildExecutionSpecBuilder.TryParse(job.Spec.Parameters, out var request, out var parseError))
        {
            Log.InvalidSpec(_logger, job.OperationId, parseError);
            return JobExecutionResult.Failed($"Invalid topology-rebuild job spec: {parseError}");
        }

        using var scope = _scopeFactory.CreateScope();
        var rebuildStore = scope.ServiceProvider.GetRequiredService<INetworkTopologyRebuildStore>();
        var shadowBuilder = scope.ServiceProvider.GetRequiredService<NetworkTopologyShadowTopologyBuilder>();

        var ownerId = job.ClaimedBy ?? job.OperationId;
        var leased = await rebuildStore.TryAcquireOrTakeoverLeaseAsync(
                request.DatasetId, request.Generation, request.Attempt, ownerId, LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (leased is null)
        {
            Log.LeaseHeldByAnotherOwner(_logger, job.OperationId, request.DatasetId, request.Generation, request.Attempt);
            return JobExecutionResult.Failed("routing.topology.rebuild_lease_held");
        }

        var token = leased.FencingToken;
        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(buildCts.Token);
        var heartbeatTask = RunLeaseHeartbeatAsync(
            new LeaseHeartbeatContext { Request = request, FencingToken = token, BuildCts = buildCts },
            heartbeatStop.Token);

        try
        {
            var buildToken = buildCts.Token;
            await context.ReportProgressAsync(5, "snapshot", buildToken).ConfigureAwait(false);
            await rebuildStore.TryWriteCheckpointAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    NetworkTopologyRebuildStage.Snapshot, NetworkTopologyRebuildCheckpointStatus.Completed,
                    detail: null, buildToken)
                .ConfigureAwait(false);

            buildToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(25, "build", buildToken).ConfigureAwait(false);
            var built = await shadowBuilder.BuildAsync(request.DatasetId, request.Generation, request.Attempt, request.Srid, buildToken)
                .ConfigureAwait(false);
            await rebuildStore.TryWriteCheckpointAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    NetworkTopologyRebuildStage.Build, NetworkTopologyRebuildCheckpointStatus.Completed,
                    detail: $"edges={built.EdgeCount} vertices={built.VertexCount}", buildToken)
                .ConfigureAwait(false);

            buildToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(60, "analyze", buildToken).ConfigureAwait(false);
            await rebuildStore.TryWriteCheckpointAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    NetworkTopologyRebuildStage.Analyze, NetworkTopologyRebuildCheckpointStatus.Completed,
                    detail: $"self_loops={built.SelfLoopCount}", buildToken)
                .ConfigureAwait(false);

            buildToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "validate", buildToken).ConfigureAwait(false);
            if (built.EdgeCount == 0 || built.VertexCount == 0)
            {
                await rebuildStore.TryWriteCheckpointAsync(
                        request.DatasetId, request.Generation, request.Attempt, token,
                        NetworkTopologyRebuildStage.Validate, NetworkTopologyRebuildCheckpointStatus.Failed,
                        detail: "empty graph", buildToken)
                    .ConfigureAwait(false);
                await rebuildStore.TryFailAsync(
                        request.DatasetId, request.Generation, request.Attempt, token,
                        "routing.topology.rebuild_empty_graph", CancellationToken.None)
                    .ConfigureAwait(false);
                return JobExecutionResult.Failed("Rebuild produced an empty shadow topology.");
            }

            await rebuildStore.TryWriteCheckpointAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    NetworkTopologyRebuildStage.Validate, NetworkTopologyRebuildCheckpointStatus.Completed,
                    detail: null, buildToken)
                .ConfigureAwait(false);

            var digest = NetworkTopologyShadowTopologyBuilder.ComputeEvidenceDigest(
                request.DatasetId, request.Generation, request.ExpectedSourceRevision, built.EdgeCount, built.VertexCount);

            buildToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(95, "cleanup", buildToken).ConfigureAwait(false);
            await rebuildStore.CleanupOrphanShadowArtifactsAsync(
                    request.DatasetId, request.Generation, keepAttempt: request.Attempt, buildToken)
                .ConfigureAwait(false);
            await rebuildStore.TryWriteCheckpointAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    NetworkTopologyRebuildStage.Cleanup, NetworkTopologyRebuildCheckpointStatus.Completed,
                    detail: null, buildToken)
                .ConfigureAwait(false);

            var completed = await rebuildStore.TryCompleteAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    built.EdgeTable, built.VertexTable, digest, buildToken)
                .ConfigureAwait(false);
            if (!completed)
            {
                Log.FencingLost(_logger, job.OperationId, request.DatasetId, request.Generation, request.Attempt);
                return JobExecutionResult.Failed("routing.topology.rebuild_fencing_lost");
            }

            await context.ReportProgressAsync(100, "ready", buildToken).ConfigureAwait(false);
            Log.RebuildCompleted(_logger, job.OperationId, request.DatasetId, request.Generation, built.EdgeCount, built.VertexCount);
            return JobExecutionResult.Succeeded();
        }
        catch (OperationCanceledException) when (buildCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.FencingLost(_logger, job.OperationId, request.DatasetId, request.Generation, request.Attempt);
            return JobExecutionResult.Failed("routing.topology.rebuild_fencing_lost");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await rebuildStore.TryFailAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    "routing.topology.rebuild_cancelled", CancellationToken.None)
                .ConfigureAwait(false);
            return JobExecutionResult.Failed("Rebuild cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RebuildFailed(_logger, job.OperationId, request.DatasetId, request.Generation, ex);
            await rebuildStore.TryFailAsync(
                    request.DatasetId, request.Generation, request.Attempt, token,
                    "routing.topology.rebuild_failed", CancellationToken.None)
                .ConfigureAwait(false);
            return JobExecutionResult.Failed("Rebuild failed.");
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeatTask.ConfigureAwait(false);
        }
    }

    private sealed record LeaseHeartbeatContext
    {
        public required NetworkTopologyRebuildJobRequest Request { get; init; }
        public required long FencingToken { get; init; }
        public required CancellationTokenSource BuildCts { get; init; }
    }

    private async Task RunLeaseHeartbeatAsync(LeaseHeartbeatContext heartbeat, CancellationToken stopToken)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stopToken).ConfigureAwait(false))
            {
                using var heartbeatScope = _scopeFactory.CreateScope();
                var heartbeatStore = heartbeatScope.ServiceProvider.GetRequiredService<INetworkTopologyRebuildStore>();
                var renewed = await heartbeatStore.TryHeartbeatAsync(
                        heartbeat.Request.DatasetId,
                        heartbeat.Request.Generation,
                        heartbeat.Request.Attempt,
                        heartbeat.FencingToken,
                        LeaseDuration,
                        stopToken)
                    .ConfigureAwait(false);
                if (!renewed)
                {
                    await heartbeat.BuildCts.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Normal shutdown when the rebuild finishes or is cancelled.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RebuildFailed(_logger, heartbeat.Request.DatasetId, heartbeat.Request.DatasetId, heartbeat.Request.Generation, ex);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9260, LogLevel.Warning,
            "Topology rebuild executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidSpec(ILogger logger, string operationId, string reason);

        [LoggerMessage(9261, LogLevel.Information,
            "Topology rebuild job {OperationId} completed for dataset '{DatasetId}' generation {Generation}: edges={EdgeCount} vertices={VertexCount}")]
        public static partial void RebuildCompleted(ILogger logger, string operationId, string datasetId, long generation, long edgeCount, long vertexCount);

        [LoggerMessage(9262, LogLevel.Error,
            "Topology rebuild job {OperationId} failed for dataset '{DatasetId}' generation {Generation}")]
        public static partial void RebuildFailed(ILogger logger, string operationId, string datasetId, long generation, Exception exception);

        [LoggerMessage(9263, LogLevel.Warning,
            "Topology rebuild job {OperationId} could not acquire the rebuild lease for dataset '{DatasetId}' generation {Generation} attempt {Attempt}: held by another owner")]
        public static partial void LeaseHeldByAnotherOwner(ILogger logger, string operationId, string datasetId, long generation, long attempt);

        [LoggerMessage(9264, LogLevel.Warning,
            "Topology rebuild job {OperationId} lost its fencing token before completion for dataset '{DatasetId}' generation {Generation} attempt {Attempt}")]
        public static partial void FencingLost(ILogger logger, string operationId, string datasetId, long generation, long attempt);
    }
}
