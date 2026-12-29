// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

internal readonly record struct SceneJobSource(SceneSourceKind Kind, long Bytes);

internal readonly record struct SceneOutputSize(long Bytes, int Objects);

internal sealed partial class SceneJobAdmissionControl(
    IOptions<SceneGenerationServerOptions> options,
    ILogger<SceneJobAdmissionControl> logger,
    ISceneJobLedger ledger)
{
    private static readonly TimeSpan ClosureTimeout = TimeSpan.FromSeconds(10);

    private readonly object _capacityLock = new();
    private int _admittedJobs;
    private long _admittedBytes;

    public SceneBudgetOptions Budgets => options.Value.Budgets;

    public async Task<SceneJobLease> AdmitAsync(SceneJobSource source, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(source.Bytes);
        var lease = new SceneJobLease(this, source);
        ReserveInstanceCapacity(source);
        try
        {
            await ReserveDeploymentCapacityAsync(lease, source, cancellationToken).ConfigureAwait(false);
            return lease;
        }
        catch (SceneLimitExceededException)
        {
            ReleaseInstanceCapacity(source.Bytes);
            throw;
        }
        catch
        {
            // The reservation may have committed before the failure reached this process.
            await CloseInLedgerAsync(new SceneJobClosure(lease.JobId, SceneJobOutcome.Failed, RunTime: null)
            {
                OutputReclaimed = true,
            }).ConfigureAwait(false);
            ReleaseInstanceCapacity(source.Bytes);
            throw;
        }
    }

    public async Task ReserveDeploymentCapacityAsync(
        SceneJobLease lease,
        SceneJobSource source,
        CancellationToken cancellationToken)
    {
        var refusal = await ledger.ReserveCapacityAsync(
            new SceneJobReservation
            {
                JobId = lease.JobId,
                DatasetId = lease.DatasetId,
                SourceKind = source.Kind,
                SourceBytes = source.Bytes,
                SourceReference = lease.SourceReference,
            },
            Budgets.ToLedgerLimits(),
            cancellationToken).ConfigureAwait(false);
        ThrowIfRefused(source.Kind, refusal);
    }

    public async Task ReserveOutputAsync(
        SceneSourceKind sourceKind,
        SceneOutputReservation reservation,
        CancellationToken cancellationToken)
    {
        var refusal = await ledger.ReserveOutputAsync(reservation, Budgets.ToLedgerLimits(), cancellationToken)
            .ConfigureAwait(false);
        ThrowIfRefused(sourceKind, refusal);
    }

    // The job's result is already decided when it closes. If the row cannot be closed, its lease expiry
    // and the scene registry still keep the totals right, so a failure here is logged, not thrown.
    public async Task CloseInLedgerAsync(SceneJobClosure closure)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ClosureTimeout);
            await ledger.CloseAsync(closure, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ClosureNotRecorded(logger, closure.JobId, ex);
        }
    }

    // Returns the objects left behind, or null when an active scene serves the output or the ledger
    // cannot tell; the reclaim sweep deletes whatever this leaves once no scene can serve it.
    public async Task<SceneUsageTotal?> RollBackUnservedOutputAsync(
        Guid jobId,
        Func<Task<SceneUsageTotal>> deleteUploadedOutput)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ClosureTimeout);
            if (!await ledger.TryClaimRolledBackOutputAsync(jobId, timeout.Token).ConfigureAwait(false))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RollbackDeferred(logger, jobId, ex);
            return null;
        }

        return await deleteUploadedOutput().ConfigureAwait(false);
    }

    public void ReplaceInstanceCapacity(SceneJobSource source, long previousBytes)
    {
        lock (_capacityLock)
        {
            var otherBytes = _admittedBytes - previousBytes;
            EnsureInstanceBytes(source, otherBytes);
            _admittedBytes = otherBytes + source.Bytes;
        }
    }

    public void ReleaseInstanceCapacity(long bytes)
    {
        lock (_capacityLock)
        {
            _admittedJobs--;
            _admittedBytes -= bytes;
        }
    }

    public SceneLimitExceededException Refuse(SceneSourceKind sourceKind, SceneLimitDiagnostic diagnostic)
    {
        SceneJobMetrics.RecordRejection(sourceKind, diagnostic.Limit);
        Log.LimitReached(logger, sourceKind, diagnostic.Limit, diagnostic.Maximum, diagnostic.Requested);
        return new SceneLimitExceededException(diagnostic);
    }

    private void ReserveInstanceCapacity(SceneJobSource source)
    {
        lock (_capacityLock)
        {
            EnsureInstanceBytes(source, _admittedBytes);
            if (_admittedJobs >= Budgets.MaxAdmittedJobs)
            {
                throw Refuse(source.Kind, new SceneLimitDiagnostic(SceneLimit.AdmittedJobs, Budgets.MaxAdmittedJobs, Requested: null));
            }

            _admittedJobs++;
            _admittedBytes += source.Bytes;
        }
    }

    private void EnsureInstanceBytes(SceneJobSource source, long otherBytes)
    {
        if (source.Bytes > Budgets.MaxAdmittedBytes - otherBytes)
        {
            throw Refuse(source.Kind, new SceneLimitDiagnostic(SceneLimit.AdmittedBytes, Budgets.MaxAdmittedBytes, source.Bytes));
        }
    }

    private void ThrowIfRefused(SceneSourceKind sourceKind, SceneLimitDiagnostic? refusal)
    {
        if (refusal is not null)
        {
            throw Refuse(sourceKind, refusal);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8530, Level = LogLevel.Warning,
            Message = "Scene job limit reached: source {SourceKind}, limit {Limit}, maximum {Maximum}, requested {Requested}.")]
        public static partial void LimitReached(ILogger logger, SceneSourceKind sourceKind, SceneLimit limit, long maximum, long? requested);

        [LoggerMessage(EventId = 8531, Level = LogLevel.Warning,
            Message = "Scene job {JobId} could not be closed in the job ledger; its capacity is released when its lease expires.")]
        public static partial void ClosureNotRecorded(ILogger logger, Guid jobId, Exception exception);

        [LoggerMessage(EventId = 8534, Level = LogLevel.Warning,
            Message = "Scene job {JobId} failed after its upload, and the job ledger could not confirm that no scene serves the objects; the reclaim sweep deletes them later.")]
        public static partial void RollbackDeferred(ILogger logger, Guid jobId, Exception exception);
    }
}
