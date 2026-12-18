// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.Raster.Admission;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Xunit;

namespace Honua.ServiceDefaults.UnitTests.Source.Features.Infrastructure.Monitoring;

public sealed class MeterExportRegistrationUnitTests
{
    [Fact]
    [Trait("Tier", "Fast")]
    public void ConfigureOpenTelemetry_ExportsRasterAdmissionCounters()
    {
        var exportedMetrics = new ConcurrentBag<string>();
        using var exporter = new RecordingMetricExporter(exportedMetrics);
        using var reader = new BaseExportingMetricReader(exporter);
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(reader));

        using var host = builder.Build();
        _ = host.Services.GetRequiredService<MeterProvider>();

        ExerciseRasterAdmissionOutcomes();

        reader.Collect().Should().BeTrue();
        exportedMetrics.Should().Contain("honua_raster_admission_admitted_total");
        exportedMetrics.Should().Contain("honua_raster_admission_rejected_total");
        exportedMetrics.Should().Contain("honua_raster_admission_promoted_total");
    }

    private static void ExerciseRasterAdmissionOutcomes()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 100,
            PromotionEnabled = true
        });

        using var admitted = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.ImageServer,
            Operation = "exportImage",
            OutputCells = 50
        });
        admitted.Outcome.Should().Be(RasterAdmissionOutcome.Admitted);

        using var rejected = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.Wms,
            Operation = "GetMap",
            OutputCells = 500
        });
        rejected.Outcome.Should().Be(RasterAdmissionOutcome.Reject);

        using var promoted = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.ImageServer,
            Operation = "exportImage",
            OutputCells = 500,
            AsyncRequested = true,
            PromotionProcessId = "raster.export"
        });
        promoted.Outcome.Should().Be(RasterAdmissionOutcome.Promote);
    }

    private sealed class RecordingMetricExporter(ConcurrentBag<string> metricNames) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                metricNames.Add(metric.Name);
            }

            return ExportResult.Success;
        }
    }
}
