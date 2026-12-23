// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalPolygonizeExecutorTests
{
    private const string ScratchSuite = "honua-gdal-polygonize-test";

    // gdal_polygonize.py positional layout is "raster out_file layer fieldname", so
    // the output path is NOT the last argument; write to whichever arg names it.
    private static FakeGdalCommandRunner SucceedingGeoJson(byte[] bytes)
        => new((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            var outputPath = args.First(a => a.EndsWith(tool == "ogr2ogr" ? "valid.geojson" : "output.geojson", StringComparison.Ordinal));
            File.WriteAllBytes(outputPath, bytes);
            return new GdalCommandResult { ExitCode = 0 };
        });

    [UnitTest]
    public void GdalPolygonizeExecutor_DeclaresNativeRuntimeProfile()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out _);

        executor.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        executor.AcceptedRuntimeProfiles.Should().ContainSingle().Which.Should().Be(RuntimeProfiles.Native);
        executor.ProcessIds.Should().ContainSingle().Which.Should().Be("conversion.polygonize");
    }

    [UnitTest]
    public async Task Polygonize_EightConnected_ProjectsFlagsAndField_AndPublishesGeoJson()
    {
        var runner = SucceedingGeoJson(Encoding.UTF8.GetBytes("{\"type\":\"FeatureCollection\"}"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("band", "2"),
                ("connectedness", "8"),
                ("fieldName", "value"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Single().Should().StartWith("data:application/geo+json");

            runner.Invocations.Should().HaveCount(3);
            runner.Invocations[0].Tool.Should().Be("gdalinfo");
            var invocation = runner.Invocations[1];
            runner.Invocations[2].Tool.Should().Be("ogr2ogr");
            runner.Invocations[2].Arguments.Should().Contain("-makevalid");
            invocation.Tool.Should().Be("gdal_polygonize.py");
            invocation.Arguments.Should().Contain("-8");
            invocation.Arguments.Should().ContainInOrder("-b", "2");
            invocation.Arguments.Should().ContainInOrder("-f", "GeoJSON");
            invocation.Arguments[^1].Should().Be("value");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Polygonize_StagedEightConnectedOutputAboveInlineLimit_IsValidatedAndStaged()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"type\":\"FeatureCollection\",\"features\":[]}" + new string(' ', 2048));
        var runner = SucceedingGeoJson(bytes);
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalPolygonizeJobExecutor(runner, GdalJobFactory.Options(scratch, maxArtifactBytes: 1024),
                NullLogger<GdalPolygonizeJobExecutor>.Instance);
            var job = GdalJobFactory.Job(GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")), ("connectedness", "8"));
            var inner = new RecordingJobExecutionContext(job.OperationId);
            var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
            var context = new GdalStagedOutputContext(inner, job, store,
                new GeoprocessingOutputStagingOptions { Enabled = true, MaxInlineArtifactBytes = 1024 });
            var result = await executor.ExecuteAsync(job, context, default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().HaveCount(3);
            store.Objects.Should().ContainSingle().Which.Value.Should().Equal(bytes);
            inner.Artifacts.Should().ContainSingle();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Polygonize_ValidityConversionFails_DoesNotPublishTheInvalidIntermediate()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == "ogr2ogr")
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "validity conversion failed" };
            }
            File.WriteAllText(args.First(a => a.EndsWith("output.geojson", StringComparison.Ordinal)), "invalid intermediate");
            return new GdalCommandResult { ExitCode = 0 };
        });
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")), ("connectedness", "8"));
            var context = new RecordingJobExecutionContext(job.OperationId);
            var result = await executor.ExecuteAsync(job, context, default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            context.Artifacts.Should().BeEmpty();
            runner.Invocations.Should().HaveCount(3);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Polygonize_InvalidFieldName_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("fieldName", "bad name!"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("fieldName");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Polygonize_InvalidConnectedness_Fails()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("connectedness", "6"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("connectedness");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("Float32")]
    [InlineData("Float64")]
    [InlineData("CInt16")]
    public async Task Polygonize_NonIntegerBand_RejectsBeforePolygonize(string bandType)
    {
        var runner = new FakeGdalCommandRunner((tool, _, _) =>
            tool == "gdalinfo"
                ? new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = $$"""{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"{{bandType}}","block":[16,16]}]}""",
                }
                : throw new InvalidOperationException("gdal_polygonize.py must not run for non-integer bands"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalPolygonizeJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("band", "1"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain(bandType).And.Contain("integer");
            runner.Invocations.Should().NotContain(i => i.Tool == "gdal_polygonize.py");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static GdalPolygonizeJobExecutor NewExecutor(IGdalCommandRunner runner, out string scratch)
    {
        scratch = GdalCli.NewScratch(ScratchSuite);
        return new GdalPolygonizeJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalPolygonizeJobExecutor>.Instance);
    }

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
