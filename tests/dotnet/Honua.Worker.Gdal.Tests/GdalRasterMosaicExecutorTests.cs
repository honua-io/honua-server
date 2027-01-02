// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterMosaicExecutorTests
{
    private const string ScratchSuite = "honua-gdal-mosaic-test";

    private static string Base64(string text) => GdalCli.Base64(text);

    private static string RasterSources(params string[] entries)
        => string.Join(GdalRasterMosaicJobExecutor.SourceSeparator, entries.Select(GdalCli.RasterBase64));

    private static string Sources(params string[] entries)
        => string.Join(GdalRasterMosaicJobExecutor.SourceSeparator, entries.Select(Base64));

    [UnitTest]
    public void GdalRasterMosaicExecutor_DeclaresNativeRuntimeProfile()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out _);

        executor.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        executor.AcceptedRuntimeProfiles.Should().ContainSingle().Which.Should().Be(RuntimeProfiles.Native);
        executor.ProcessIds.Should().ContainSingle().Which.Should().Be("raster.mosaic");
    }

    [UnitTest]
    public async Task Mosaic_TwoSources_RunsGdalwarpWithBothInputs_AndPublishesGeoTiff()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("mosaic-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a", "raster-b")));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Should().ContainSingle();
            context.Artifacts[0].Should().StartWith("data:image/tiff");

            var invocation = runner.Invocations.Single(i => i.Tool == "gdalwarp");
            invocation.Tool.Should().Be("gdalwarp");
            invocation.Arguments.Should().Contain(a => a.EndsWith("input0.tif"));
            invocation.Arguments.Should().Contain(a => a.EndsWith("input1.tif"));
            invocation.Arguments.Should().ContainInOrder("-r", "near");
            invocation.Arguments[^1].Should().EndWith("output.tif");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_FirstOperator_ReversesSourceOrderSoFirstSourceWins()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a", "raster-b")),
                ("operator", "first"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

            // 'first' reverses the source order so the first-listed source is written
            // LAST into the output (gdalwarp later-source-wins). The input paths are
            // numbered by write order, so input0 (the reversed write) comes before
            // input1 in the argument list.
            var args = runner.Invocations.Single(i => i.Tool == "gdalwarp").Arguments;
            var firstInputIndex = args.ToList().FindIndex(a => a.EndsWith("input0.tif"));
            var secondInputIndex = args.ToList().FindIndex(a => a.EndsWith("input1.tif"));
            firstInputIndex.Should().BeLessThan(secondInputIndex);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_UnsupportedOperator_FailsWithClearMessage()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a", "raster-b")),
                ("operator", "mean"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("operator").And.Contain("not supported");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_SingleSource_FailsBecauseAtLeastTwoAreRequired()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", Base64("only-one")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("at least two");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_InvalidBase64Source_FailsWithClearMessage()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", Base64("valid") + GdalRasterMosaicJobExecutor.SourceSeparator + "!!not-base64!!"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("not valid base64");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_TooManySources_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var entries = Enumerable
                .Range(0, GdalRasterMosaicJobExecutor.MaxSources + 1)
                .Select(i => "tile" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", Sources(entries)));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("at most");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_AggregateDecodedBytesExceedCeiling_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var scratch = GdalCli.NewScratch(ScratchSuite);
        // Each source decodes to 4 bytes (under the 6-byte ceiling) but together they
        // exceed it, so the aggregate guard must reject before any decode reaches scratch.
        var executor = new GdalRasterMosaicJobExecutor(
            runner, GdalJobFactory.Options(scratch, maxArtifactBytes: 6), NullLogger<GdalRasterMosaicJobExecutor>.Instance);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", Sources("ABCD", "EFGH")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("total");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_SparseGeoreferencedTiles_RejectsBeforeInvokingGdalwarp()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("gdalwarp must not run for a sparse mosaic OOM grid"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var encoded = EncodePair(SquareTile(32, 0, 32), SquareTile(32, 250_000, 250_032));
            var job = GdalJobFactory.Job(GdalRasterMosaicJobExecutor.HandledProcessId, ("sources", encoded));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("output grid").And.Contain("MaxRasterWidth");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_SourcesWithoutNoDataOrAlpha_PassesDstAlphaToGdalwarp()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("mosaic-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMosaicJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a", "raster-b")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var args = runner.Invocations.Single(i => i.Tool == "gdalwarp").Arguments;
            args.Should().Contain("-dstalpha");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_AddedAlphaBandExceedsDecodedLimit_RejectsBeforeWarp()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("mosaic-tif"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var opts = new GdalWorkerOptions
            {
                ScratchRoot = scratch,
                MaxDecodedRasterBytes = 12_000L,
            };
            var executor = new GdalRasterMosaicJobExecutor(
                runner, GdalJobFactory.OptionsMonitor(opts), NullLogger<GdalRasterMosaicJobExecutor>.Instance);
            var encoded = EncodePair(SquareTile(64, 0, 64), SquareTile(64, 64, 64));
            var job = GdalJobFactory.Job(GdalRasterMosaicJobExecutor.HandledProcessId, ("sources", encoded));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("MaxDecodedRasterBytes");
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalwarp");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Mosaic_AdjacentGeoreferencedTilesWithinCaps_RunsGdalwarp()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("mosaic-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var encoded = EncodePair(SquareTile(64, 0, 64), SquareTile(64, 64, 64));
            var job = GdalJobFactory.Job(GdalRasterMosaicJobExecutor.HandledProcessId, ("sources", encoded));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().ContainSingle(i => i.Tool == "gdalwarp");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static byte[] SquareTile(long size, double originX, double originY)
        => TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = size,
            Height = size,
            OriginX = originX,
            OriginY = originY,
        });

    private static string EncodePair(byte[] first, byte[] second)
        => Convert.ToBase64String(first) + GdalRasterMosaicJobExecutor.SourceSeparator + Convert.ToBase64String(second);

    private static GdalRasterMosaicJobExecutor NewExecutor(IGdalCommandRunner runner, out string scratch)
    {
        scratch = GdalCli.NewScratch(ScratchSuite);
        return new GdalRasterMosaicJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterMosaicJobExecutor>.Instance);
    }

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
