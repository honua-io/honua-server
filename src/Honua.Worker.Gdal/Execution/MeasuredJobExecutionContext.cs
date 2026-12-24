// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

// Reports each registered output, and the time its registration took, to the running dispatch.
internal sealed class MeasuredJobExecutionContext(IJobExecutionContext inner) : IJobExecutionContext
{
    private const string Base64Marker = ";base64,";

    public string OperationId => inner.OperationId;

    public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
        => inner.ReportProgressAsync(percentComplete, phase, cancellationToken);

    public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
        => inner.AppendLogAsync(entry, cancellationToken);

    public async Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        await inner.PublishArtifactAsync(artifactReference, cancellationToken).ConfigureAwait(false);
        ObserveRegistered(artifactReference, started);
    }

    public async Task<bool> TryPublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var published = await inner.TryPublishArtifactAsync(artifactReference, cancellationToken).ConfigureAwait(false);
        if (published)
        {
            ObserveRegistered(artifactReference, started);
        }

        return published;
    }

    public Task RecordCommittedEffectAsync(string artifactReference, CancellationToken cancellationToken = default)
        => inner.RecordCommittedEffectAsync(artifactReference, cancellationToken);

    public Task ThrowIfExecutionLeaseLostAsync(CancellationToken cancellationToken = default)
        => inner.ThrowIfExecutionLeaseLostAsync(cancellationToken);

    public bool JobTimeLimitReached => inner.JobTimeLimitReached;

    public Task RecordRasterExecutionAsync(
        RasterExecutionTelemetrySummary summary, CancellationToken cancellationToken = default)
        => inner.RecordRasterExecutionAsync(summary, cancellationToken);

    private static void ObserveRegistered(string artifactReference, long started)
    {
        if (RasterExecutionRecorder.Current is not { } recorder)
        {
            return;
        }

        recorder.ObserveRegistration(Stopwatch.GetElapsedTime(started));
        if (RasterOutputJson.TryDeserialize(artifactReference, out var descriptor))
        {
            recorder.ObserveOutputBytes(descriptor.Content.SizeBytes);
            if (descriptor.Grid is { } grid)
            {
                recorder.ObserveOutputGrid(grid.Width, grid.Height);
            }
        }
        else if (artifactReference.IndexOf(Base64Marker, StringComparison.Ordinal) is >= 0 and var marker)
        {
            recorder.ObserveOutputBytes(DecodedLength(artifactReference.AsSpan(marker + Base64Marker.Length)));
        }
    }

    private static long DecodedLength(ReadOnlySpan<char> base64)
        => (base64.TrimEnd('=').Length * 3L) / 4;
}
