// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Tests;

internal sealed class RecordingJobExecutionContext(string operationId) : IJobExecutionContext
{
    public string OperationId { get; } = operationId;

    public bool JobTimeLimitReached { get; set; }

    public List<(double? Percent, string? Phase)> Progress { get; } = [];

    public List<ExecutionLogEntry> Logs { get; } = [];

    public List<string> Artifacts { get; } = [];

    public List<RasterExecutionTelemetrySummary> RasterExecutions { get; } = [];

    public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
    {
        Progress.Add((percentComplete, phase));
        return Task.CompletedTask;
    }

    public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
    {
        Logs.Add(entry);
        return Task.CompletedTask;
    }

    public bool RejectsArtifacts { get; set; }

    public async Task<bool> TryPublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
    {
        if (RejectsArtifacts)
        {
            return false;
        }

        await PublishArtifactAsync(artifactReference, cancellationToken);
        return true;
    }

    public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
    {
        Artifacts.Add(artifactReference);
        return Task.CompletedTask;
    }

    public Task RecordRasterExecutionAsync(
        RasterExecutionTelemetrySummary summary, CancellationToken cancellationToken = default)
    {
        RasterExecutions.Add(summary);
        return Task.CompletedTask;
    }
}
