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
        var run = new RebuildRunContext
        {
            Job = job,
            Context = context,
            Request = request,
            RebuildStore = scope.ServiceProvider.GetRequiredService<INetworkTopologyRebuildStore>(),
            ShadowBuilder = scope.ServiceProvider.GetRequiredService<NetworkTopologyShadowTopologyBuilder>(),
        };
        var leased = await TryAcquireLeaseAsync(run, cancellationToken).ConfigureAwait(false);
        if (leased is null)
        {
            return JobExecutionResult.Failed("routing.topology.rebuild_lease_held");
        }

        run.FencingToken = leased.FencingToken;
        return await ExecuteLeasedRebuildAsync(run, cancellationToken).ConfigureAwait(false);
    }

    private async Task<NetworkTopologyRebuildAttempt?> TryAcquireLeaseAsync(
        RebuildRunContext run,
        CancellationToken cancellationToken)
    {
        var ownerId = run.Job.ClaimedBy ?? run.Job.OperationId;
        var leased = await run.RebuildStore.TryAcquireOrTakeoverLeaseAsync(
                run.Request.DatasetId, run.Request.Generation, run.Request.Attempt, ownerId, LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (leased is null)
        {
            Log.LeaseHeldByAnotherOwner(_logger, run.Job.OperationId, run.Request.DatasetId, run.Request.Generation, run.Request.Attempt);
        }

        return leased;
    }

    private async Task<JobExecutionResult> ExecuteLeasedRebuildAsync(RebuildRunContext run, CancellationToken cancellationToken)
    {
        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(buildCts.Token);
        var heartbeat = new HeartbeatShutdown(
            heartbeatStop,
            RunLeaseHeartbeatAsync(
                new LeaseHeartbeatContext { Request = run.Request, FencingToken = run.FencingToken, BuildCts = buildCts },
                heartbeatStop.Token));
        try
        {
            var (result, built) = await RunBuildAndValidationAsync(run, buildCts.Token).ConfigureAwait(false);
            return result ?? await FinalizeRebuildAsync(run, new FinalizeRequest(built!, heartbeat, buildCts.Token), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (buildCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !run.Completed)
        {
            Log.FencingLost(_logger, run.Job.OperationId, run.Request.DatasetId, run.Request.Generation, run.Request.Attempt);
            return JobExecutionResult.Failed("routing.topology.rebuild_fencing_lost");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !run.Completed)
        {
            await TryFailRebuildAsync(run, "routing.topology.rebuild_cancelled").ConfigureAwait(false);
            return JobExecutionResult.Failed("Rebuild cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !run.Completed)
        {
            Log.RebuildFailed(_logger, run.Job.OperationId, run.Request.DatasetId, run.Request.Generation, ex);
            await TryFailRebuildAsync(run, "routing.topology.rebuild_failed").ConfigureAwait(false);
            return JobExecutionResult.Failed("Rebuild failed.");
        }
        finally
        {
            await StopHeartbeatAsync(heartbeat.Stop, heartbeat.Task).ConfigureAwait(false);
        }
    }

    private async Task<(JobExecutionResult? Failure, ShadowTopologyBuildResult? Built)> RunBuildAndValidationAsync(
        RebuildRunContext run, CancellationToken buildToken)
    {
        await run.Context.ReportProgressAsync(5, "snapshot", buildToken).ConfigureAwait(false);
        await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Snapshot, NetworkTopologyRebuildCheckpointStatus.Completed, null), buildToken)
            .ConfigureAwait(false);

        buildToken.ThrowIfCancellationRequested();
        await run.Context.ReportProgressAsync(25, "build", buildToken).ConfigureAwait(false);
        var built = await run.ShadowBuilder.BuildAsync(run.Request.DatasetId, run.Request.Generation, run.Request.Attempt, run.Request.Srid, buildToken)
            .ConfigureAwait(false);
        await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Build, NetworkTopologyRebuildCheckpointStatus.Completed, $"edges={built.EdgeCount} vertices={built.VertexCount}"), buildToken)
            .ConfigureAwait(false);

        buildToken.ThrowIfCancellationRequested();
        await run.Context.ReportProgressAsync(60, "analyze", buildToken).ConfigureAwait(false);
        await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Analyze, NetworkTopologyRebuildCheckpointStatus.Completed, $"self_loops={built.SelfLoopCount}"), buildToken)
            .ConfigureAwait(false);

        buildToken.ThrowIfCancellationRequested();
        await run.Context.ReportProgressAsync(80, "validate", buildToken).ConfigureAwait(false);
        if (built.EdgeCount == 0 || built.VertexCount == 0)
        {
            await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Validate, NetworkTopologyRebuildCheckpointStatus.Failed, "empty graph"), buildToken)
                .ConfigureAwait(false);
            await TryFailRebuildAsync(run, "routing.topology.rebuild_empty_graph").ConfigureAwait(false);
            return (JobExecutionResult.Failed("Rebuild produced an empty shadow topology."), null);
        }

        await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Validate, NetworkTopologyRebuildCheckpointStatus.Completed, null), buildToken)
            .ConfigureAwait(false);
        return (null, built);
    }

    private async Task<JobExecutionResult> FinalizeRebuildAsync(
        RebuildRunContext run,
        FinalizeRequest finalize,
        CancellationToken cancellationToken)
    {
        var built = finalize.Built;
        var buildToken = finalize.BuildToken;
        var digest = NetworkTopologyShadowTopologyBuilder.ComputeEvidenceDigest(
            run.Request.DatasetId, run.Request.Generation, run.Request.ExpectedSourceRevision, built.EdgeCount, built.VertexCount);
        buildToken.ThrowIfCancellationRequested();
        await run.Context.ReportProgressAsync(95, "cleanup", buildToken).ConfigureAwait(false);
        await run.RebuildStore.CleanupOrphanShadowArtifactsAsync(
                run.Request.DatasetId, run.Request.Generation, keepAttempt: run.Request.Attempt, buildToken)
            .ConfigureAwait(false);
        await WriteCheckpointAsync(run, new CheckpointEntry(NetworkTopologyRebuildStage.Cleanup, NetworkTopologyRebuildCheckpointStatus.Completed, null), buildToken)
            .ConfigureAwait(false);

        var completed = await run.RebuildStore.TryCompleteAsync(
                run.Request.DatasetId, run.Request.Generation, run.Request.Attempt, run.FencingToken,
                built.EdgeTable, built.VertexTable, digest, buildToken)
            .ConfigureAwait(false);
        if (!completed)
        {
            Log.FencingLost(_logger, run.Job.OperationId, run.Request.DatasetId, run.Request.Generation, run.Request.Attempt);
            return JobExecutionResult.Failed("routing.topology.rebuild_fencing_lost");
        }

        // Once TryCompleteAsync commits the state transitions to ready, so a concurrent
        // heartbeat sees false; shut it down and report completion on the caller token.
        run.Completed = true;
        await StopHeartbeatAsync(finalize.Heartbeat.Stop, finalize.Heartbeat.Task).ConfigureAwait(false);
        await run.Context.ReportProgressAsync(100, "ready", cancellationToken).ConfigureAwait(false);
        Log.RebuildCompleted(_logger, run.Job.OperationId, run.Request.DatasetId, run.Request.Generation, built.EdgeCount, built.VertexCount);
        return JobExecutionResult.Succeeded();
    }

    private static Task<bool> WriteCheckpointAsync(
        RebuildRunContext run, CheckpointEntry checkpoint, CancellationToken cancellationToken)
        => run.RebuildStore.TryWriteCheckpointAsync(
            run.Request.DatasetId, run.Request.Generation, run.Request.Attempt, run.FencingToken,
            checkpoint.Stage, checkpoint.Status, checkpoint.Detail, cancellationToken);

    private static Task<bool> TryFailRebuildAsync(RebuildRunContext run, string failureCode)
        => run.RebuildStore.TryFailAsync(
            run.Request.DatasetId, run.Request.Generation, run.Request.Attempt, run.FencingToken,
            failureCode, CancellationToken.None);

    private static async Task StopHeartbeatAsync(CancellationTokenSource heartbeatStop, Task heartbeatTask)
    {
        if (!heartbeatStop.IsCancellationRequested)
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
        }

        await heartbeatTask.ConfigureAwait(false);
    }

    private sealed class RebuildRunContext
    {
        public required ExecutionJobRecord Job { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required NetworkTopologyRebuildJobRequest Request { get; init; }
        public required INetworkTopologyRebuildStore RebuildStore { get; init; }
        public required NetworkTopologyShadowTopologyBuilder ShadowBuilder { get; init; }
        public long FencingToken { get; set; }
        public bool Completed { get; set; }
    }

    private readonly record struct FinalizeRequest(
        ShadowTopologyBuildResult Built,
        HeartbeatShutdown Heartbeat,
        CancellationToken BuildToken);

    private readonly record struct CheckpointEntry(
        NetworkTopologyRebuildStage Stage,
        NetworkTopologyRebuildCheckpointStatus Status,
        string? Detail);

    private readonly record struct HeartbeatShutdown(CancellationTokenSource Stop, Task Task);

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
