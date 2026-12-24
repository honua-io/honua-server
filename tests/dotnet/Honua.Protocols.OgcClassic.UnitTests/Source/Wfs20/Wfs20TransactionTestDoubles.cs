// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

internal sealed class OutboxCapableRecordingWriter(
    Func<int, FeatureEditBatch, FeatureEditResult> onApply) : IFeatureWriter, IOutboxCapabilityProvider
{
    public int ApplyCount { get; private set; }
    public bool SupportsTransactionalOutbox => true;
    public string? CapabilityLimitationDescription => null;

    public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
    {
        ApplyCount++;
        return Task.FromResult(onApply(layerId, editBatch));
    }
}

internal sealed class RecordingTransactionalWriter(IFeatureWriterTransaction transaction) : IFeatureWriter
{
    public Task<IFeatureWriterTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
        => Task.FromResult(transaction);
    public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

internal sealed class RecordingWriterTransaction(
    Func<int, FeatureEditResult> onApply) : IFeatureWriterTransaction
{
    public List<int> AppliedLayers { get; } = [];
    public int RollbackCount { get; private set; }

    public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
    {
        AppliedLayers.Add(layerId);
        return Task.FromResult(onApply(layerId));
    }

    public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(FeatureWriterTransactionCommitOutcome.Committed);

    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        RollbackCount++;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
