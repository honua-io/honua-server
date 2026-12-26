// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.Core.Features.Geoprocessing.Raster;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

// Publishes what an operator needs before the first job runs: free scratch space, and the alerted
// counters at zero.
internal sealed class RasterWorkerMetricsService(IOptions<GdalWorkerOptions> options) : IHostedService, IDisposable
{
    private readonly Meter _meter = new(RasterExecutionMetrics.MeterName);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _meter.CreateObservableGauge(
            RasterExecutionTelemetry.Metrics.WorkerScratchAvailableRatio,
            ObserveScratchAvailableRatio,
            unit: null,
            "Free share of the volume that holds the scratch root, from 0 to 1.");
        RasterExecutionMetrics.PublishZeroCounts(GdalRasterExecutionTelemetry.ResolvePlacement());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _meter.Dispose();

    private IEnumerable<Measurement<double>> ObserveScratchAvailableRatio()
    {
        var volume = new DriveInfo(NearestExistingDirectory(options.Value.ScratchRoot));
        if (volume is { IsReady: true, TotalSize: > 0 })
        {
            yield return new Measurement<double>((double)volume.AvailableFreeSpace / volume.TotalSize);
        }
    }

    // The first job creates the scratch root.
    private static string NearestExistingDirectory(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        while (directory is { Exists: false, Parent: { } parent })
        {
            directory = parent;
        }

        return directory.FullName;
    }
}
