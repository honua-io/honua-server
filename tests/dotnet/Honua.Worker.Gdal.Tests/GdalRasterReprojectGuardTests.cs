// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterReprojectGuardTests
{
    private const string ScratchSuite = "honua-gdal-reproject-guard-test";

    [UnitTest]
    public async Task RasterReproject_PolarGeographicToWebMercator_ProbesVrtBeforeWarp()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            var output = args[^1];
            if (output.EndsWith(".vrt", StringComparison.Ordinal))
            {
                File.WriteAllText(output, """<VRTDataset rasterXSize="100" rasterYSize="100"><VRTRasterBand dataType="Byte" band="1"/><VRTRasterBand dataType="Byte" band="2"/></VRTDataset>""");
                return new GdalCommandResult { ExitCode = 0 };
            }

            File.WriteAllBytes(output, Encoding.UTF8.GetBytes("warped-tif"));
            return new GdalCommandResult { ExitCode = 0 };
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterReprojectJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterReprojectJobExecutor>.Instance);
            var job = BuildReprojectJob(PolarGeographicTiff());

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var warpCalls = runner.Invocations.Where(i => i.Tool == "gdalwarp").ToList();
            warpCalls.Should().HaveCount(2);
            warpCalls[0].Arguments.Should().Contain("VRT");
            warpCalls[1].Arguments.Should().Contain("-dstalpha");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task RasterReproject_AddedAlphaBandExceedsDecodedLimit_RejectsBeforeWarp()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("warped-tif"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var opts = new GdalWorkerOptions
            {
                ScratchRoot = scratch,
                MaxDecodedRasterBytes = 128L * 128L,
            };
            var executor = new GdalRasterReprojectJobExecutor(
                runner, GdalJobFactory.OptionsMonitor(opts), NullLogger<GdalRasterReprojectJobExecutor>.Instance);
            var job = BuildReprojectJob(MidLatitudeGeographicTiff());

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("MaxDecodedRasterBytes");
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalwarp");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task RasterReproject_Polar3031ExceedingMaxRasterPixelsInWebMercator_ProbesVrtAndRejects()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (args[^1].EndsWith(".vrt", StringComparison.Ordinal))
            {
                File.WriteAllText(args[^1], """<VRTDataset rasterXSize="95000" rasterYSize="8140"><VRTRasterBand dataType="Byte" band="1"/><VRTRasterBand dataType="Byte" band="2"/></VRTDataset>""");
                return new GdalCommandResult { ExitCode = 0 };
            }

            throw new InvalidOperationException("gdalwarp must not materialize GTiff when VRT probe exceeds MaxRasterPixels");
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterReprojectJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterReprojectJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterReprojectJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(Polar3031OffsetTiff())),
                ("targetSrs", "EPSG:3857"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("MaxRasterPixels");
            runner.Invocations.Where(i => i.Tool == "gdalwarp").Should().ContainSingle()
                .Which.Arguments.Should().Contain("VRT");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task RasterReproject_MidLatitudeGeographicToWebMercator_RunsGdalwarp()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("warped-tif"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterReprojectJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterReprojectJobExecutor>.Instance);
            var job = BuildReprojectJob(MidLatitudeGeographicTiff());

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().ContainSingle(i => i.Tool == "gdalwarp");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static ExecutionJobRecord BuildReprojectJob(byte[] tiffBytes)
        => GdalJobFactory.Job(
            GdalRasterReprojectJobExecutor.HandledProcessId,
            ("source", Convert.ToBase64String(tiffBytes)),
            ("sourceSrs", "EPSG:4326"),
            ("targetSrs", "EPSG:3857"));

    private static byte[] PolarGeographicTiff()
        => TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 100,
            Height = 100,
            OriginX = -10,
            OriginY = 90,
            ScaleX = 0.1,
            ScaleY = 0.1,
            EpsgCode = 4326,
        });

    private static byte[] Polar3031OffsetTiff()
        => TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 15_000,
            Height = 15_000,
            OriginX = -500_000,
            OriginY = -100_000,
            ScaleX = 1_000_000d / 15_000d,
            ScaleY = 1_000_000d / 15_000d,
            EpsgCode = 3031,
            CrsKind = TiffHeaderBuilder.GeoTiffCrsKind.Projected,
        });

    private static byte[] MidLatitudeGeographicTiff()
        => TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 128,
            Height = 128,
            OriginX = -122.5,
            OriginY = 38.0,
            ScaleX = 0.001,
            ScaleY = 0.001,
            EpsgCode = 4326,
        });
}
