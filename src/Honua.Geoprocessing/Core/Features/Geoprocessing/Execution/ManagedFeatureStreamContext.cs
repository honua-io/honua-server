// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed record ManagedFeatureStreamServices
{
    public IGeoprocessingOutputObjectStore? Store { get; init; }
    public IExecutionJobStore? Jobs { get; init; }
    public GeoprocessingOutputStagingOptions Options { get; init; } = new();
    public IServiceScopeFactory? WorkspaceScopes { get; init; }
    public JobScratchDiskBudget? ScratchBudget { get; init; }
    public GeoprocessingStreamingLimits StreamingLimits { get; init; } = GeoprocessingStreamingLimits.Default;
}

internal sealed record FeatureStreamStageRequest
{
    public required string Path { get; init; }
    public required long Count { get; init; }
    public required long Bytes { get; init; }
    public FeatureStreamMetadataSummary? Metadata { get; init; }
}

// Stream storage is owned by the dispatcher and is never selected by plan parameters.
internal sealed class ManagedFeatureStreamContext(
    IJobExecutionContext inner,
    ExecutionJobRecord job,
    ManagedFeatureStreamServices services) : IJobExecutionContext
{
    public ExecutionJobRecord Job { get; } = job;
    public IGeoprocessingOutputObjectStore? Store { get; } = services.Store;
    public IExecutionJobStore? Jobs { get; } = services.Jobs;
    public GeoprocessingOutputStagingOptions Options { get; } = services.Options;
    public IServiceScopeFactory? WorkspaceScopes { get; } = services.WorkspaceScopes;
    public JobScratchDiskBudget? ScratchBudget { get; } = services.ScratchBudget;
    public GeoprocessingStreamingLimits StreamingLimits { get; } = services.StreamingLimits;
    public string OperationId => inner.OperationId;

    public async Task<string> StageAsync(FeatureStreamStageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureStagingAvailable(request.Bytes);
        await ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

        var key = GeoprocessingOutputObjectKeys.Build(Options.KeyPrefix, Job.OperationId, Job.AttemptCount,
            "features", Guid.NewGuid().ToString("N") + ".ndjson");
        await using var stream = new FileStream(request.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var identity = await Store!.WriteAsync(key, stream, "application/x-ndjson", cancellationToken).ConfigureAwait(false);
        if (identity.SizeBytes != request.Bytes || identity.Checksum is not { Algorithm: "sha256" } checksum)
        {
            throw new InvalidOperationException("Shared output storage did not produce a complete content identity.");
        }

        return SerializeDescriptor(request, key, checksum.Value);
    }

    private void EnsureStagingAvailable(long bytes)
    {
        var maxStreamBytes = Math.Min(StreamingLimits.MaxStreamBytes, DurableFeatureStream.MaximumBytes);
        if (Store is null || Jobs is null || !Options.Enabled || Job.AttemptCount < 1
            || bytes > maxStreamBytes || Store.StoreReference != Options.StoreReference)
        {
            throw new InvalidOperationException("Large managed outputs require the configured shared persistent output staging store.");
        }
    }

    private string SerializeDescriptor(FeatureStreamStageRequest request, string key, string sha256)
        => new DurableFeatureStream
        {
            JobId = Job.OperationId,
            Attempt = Job.AttemptCount,
            ObjectKey = key,
            StoreReference = Store!.StoreReference,
            Provider = Store.Provider,
            Count = request.Count,
            Bytes = request.Bytes,
            Sha256 = sha256,
            CrsState = request.Metadata?.CrsState,
            Srid = request.Metadata?.Srid,
            HasZ = request.Metadata is { } metaZ ? metaZ.Ordinates.HasFlag(FeatureStreamOrdinates.Z) : null,
            HasM = request.Metadata is { } metaM ? metaM.Ordinates.HasFlag(FeatureStreamOrdinates.M) : null,
            SchemaDigest = request.Metadata?.SchemaDigest,
        }.Serialize();

    public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
        => inner.ReportProgressAsync(percentComplete, phase, cancellationToken);
    public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
        => inner.AppendLogAsync(entry, cancellationToken);
    public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
        => inner.PublishArtifactAsync(artifactReference, cancellationToken);
    public Task<bool> TryPublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
        => inner.TryPublishArtifactAsync(artifactReference, cancellationToken);
    public Task RecordCommittedEffectAsync(string artifactReference, CancellationToken cancellationToken = default)
        => inner.RecordCommittedEffectAsync(artifactReference, cancellationToken);
    public Task ThrowIfExecutionLeaseLostAsync(CancellationToken cancellationToken = default)
        => inner.ThrowIfExecutionLeaseLostAsync(cancellationToken);
}
