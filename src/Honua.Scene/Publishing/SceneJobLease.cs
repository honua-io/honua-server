// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Infrastructure.StagedUploads;

namespace Honua.Infrastructure.Scene;

// The capacity one admitted scene job holds, from admission until its outcome is recorded.
internal sealed class SceneJobLease(SceneJobAdmissionControl control, SceneJobSource source)
{
    private long _preparationStartedAt = Stopwatch.GetTimestamp();
    private HeldStagedArtifact? _stagedSource;
    private SceneJobSource _source = source;
    private SceneOutputSize? _reservedOutput;
    private long? _startedAt;
    private bool _outputMayRemain;
    private SceneUsageTotal? _outputRemaining;
    private Func<Task<SceneUsageTotal>>? _deleteUploadedOutput;
    private int _closed;

    public Guid JobId { get; } = Guid.NewGuid();

    public Guid DatasetId { get; } = Guid.NewGuid();

    public long? OutputBytes => _reservedOutput?.Bytes;

    public string? SourceReference => _stagedSource?.Artifact.Reference.Reference;

    public TimeSpan MaxDuration => control.Budgets.MaxJobDuration;

    public TimeSpan PreparationTimeLeft
    {
        get
        {
            var left = control.Budgets.MaxPreparationDuration - Stopwatch.GetElapsedTime(_preparationStartedAt);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public long MaxPointCount => control.Budgets.MaxPointCount;

    // Replaces the size declared at admission with the size of the source the job really runs on, and
    // takes the capacity again if the lease ran out while the job waited.
    public async Task RenewAsync(SceneJobSource source, CancellationToken cancellationToken)
    {
        control.ReplaceInstanceCapacity(source, _source.Bytes);
        _source = source;
        await control.ReserveDeploymentCapacityAsync(this, source, cancellationToken).ConfigureAwait(false);
    }

    // The job keeps the staged upload until it closes, so every way a job can end also releases it.
    public void HoldSource(HeldStagedArtifact stagedSource)
    {
        if (Interlocked.CompareExchange(ref _stagedSource, stagedSource, null) is not null)
        {
            throw new InvalidOperationException("This scene job already holds a staged upload.");
        }
    }

    public Task<T> RunHoldingSourceAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => _stagedSource?.RunAsync(work, cancellationToken) ?? work(cancellationToken);

    // For a queued job that reads its source once it runs: the time it waited is not preparation time.
    public Task RestartPreparationAsync(CancellationToken cancellationToken)
    {
        _preparationStartedAt = Stopwatch.GetTimestamp();
        return control.ReserveDeploymentCapacityAsync(this, _source, cancellationToken);
    }

    // Half the ledger lease, so a waiting job renews well before its capacity could lapse.
    public TimeSpan QueueRenewalInterval => control.Budgets.ToLedgerLimits().JobLease / 2;

    // A job holds deployment capacity only until its ledger lease expires, so one that waits for a run
    // slot longer than that renews the lease while it waits.
    public async Task WaitForSlotAsync(SemaphoreSlim slots, TimeSpan renewEvery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slots);
        while (!await slots.WaitAsync(renewEvery, cancellationToken).ConfigureAwait(false))
        {
            await control.ReserveDeploymentCapacityAsync(this, _source, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Start()
    {
        _startedAt = Stopwatch.GetTimestamp();
        SceneJobMetrics.RecordStarted(_source.Kind, _source.Bytes);
    }

    public void EnsurePointCount(ulong points)
    {
        if (points > (ulong)MaxPointCount)
        {
            throw Refuse(SceneLimit.PointCount, MaxPointCount, (long)Math.Min(points, long.MaxValue));
        }
    }

    public void EnsureOutputFits(SceneOutputSize output)
    {
        var budgets = control.Budgets;
        if (output.Bytes > budgets.MaxOutputBytes)
        {
            throw Refuse(SceneLimit.OutputBytes, budgets.MaxOutputBytes, output.Bytes);
        }

        if (output.Objects > budgets.MaxOutputObjects)
        {
            throw Refuse(SceneLimit.OutputObjects, budgets.MaxOutputObjects, output.Objects);
        }
    }

    public void EnsureTileFits(long tileBytes, SceneOutputSize stagedBefore)
    {
        if (tileBytes > SceneOutputProjection.MaxTileBytes)
        {
            throw Refuse(SceneLimit.OutputBytes, SceneOutputProjection.MaxTileBytes, tileBytes);
        }

        EnsureOutputFits(new SceneOutputSize(stagedBefore.Bytes + tileBytes, stagedBefore.Objects + 1));
    }

    public async Task ReserveOutputAsync(
        SceneOutputSize output,
        SceneAssetDestination destination,
        CancellationToken cancellationToken)
    {
        SceneJobMetrics.RecordStaged(_source.Kind, output);
        EnsureOutputFits(output);
        await control.ReserveOutputAsync(
            _source.Kind,
            new SceneOutputReservation(JobId, output.Bytes, output.Objects)
            {
                AssetRoot = destination.AssetRoot,
                StoragePrefix = destination.StoragePrefix,
            },
            cancellationToken).ConfigureAwait(false);
        _reservedOutput = output;
        _outputMayRemain = destination.StoragePrefix is not null;
    }

    // Lets a job that fails after its upload completed delete the objects it sent.
    public void HoldUploadedOutput(Func<Task<SceneUsageTotal>> deleteUploadedOutput)
        => _deleteUploadedOutput = deleteUploadedOutput;

    public void RecordUploadRollback(SceneUsageTotal remaining)
    {
        _outputMayRemain = remaining.Count > 0;
        _outputRemaining = _outputMayRemain ? remaining : null;
    }

    public SceneLimitExceededException RefusePreparation()
        => Refuse(SceneLimit.PreparationDuration, (long)control.Budgets.MaxPreparationDuration.TotalSeconds, requested: null);

    public SceneLimitExceededException RefuseDuration()
        => Refuse(SceneLimit.JobDuration, (long)MaxDuration.TotalSeconds, requested: null);

    public async Task CloseAsync(SceneJobOutcome outcome)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            await CloseAccountingAsync(outcome).ConfigureAwait(false);
        }
        finally
        {
            if (_stagedSource is { } stagedSource)
            {
                await stagedSource.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task CloseAccountingAsync(SceneJobOutcome outcome)
    {
        control.ReleaseInstanceCapacity(_source.Bytes);
        TimeSpan? runTime = _startedAt is { } startedAt ? Stopwatch.GetElapsedTime(startedAt) : null;
        SceneJobMetrics.RecordFinished(_source.Kind, outcome, runTime);
        if (outcome == SceneJobOutcome.Published && _reservedOutput is { } output)
        {
            SceneJobMetrics.RecordPublished(_source.Kind, output);
        }

        if (outcome != SceneJobOutcome.Published
            && _deleteUploadedOutput is { } deleteUploadedOutput
            && await control.RollBackUnservedOutputAsync(JobId, deleteUploadedOutput).ConfigureAwait(false) is { } remaining)
        {
            RecordUploadRollback(remaining);
        }

        await control.CloseInLedgerAsync(new SceneJobClosure(JobId, outcome, runTime)
        {
            OutputReclaimed = outcome != SceneJobOutcome.Published && !_outputMayRemain,
            OutputRemaining = _outputRemaining,
        }).ConfigureAwait(false);
    }

    private SceneLimitExceededException Refuse(SceneLimit limit, long maximum, long? requested)
        => control.Refuse(_source.Kind, new SceneLimitDiagnostic(limit, maximum, requested));
}

internal readonly record struct SceneAssetDestination(string AssetRoot, string? StoragePrefix);
