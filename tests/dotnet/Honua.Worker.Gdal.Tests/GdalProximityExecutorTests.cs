// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalProximityExecutorTests
{
    private const string ScratchSuite = "honua-gdal-proximity-test";

    [UnitTest]
    public void GdalProximityExecutor_DeclaresNativeRuntimeProfile_AndAdvertisesBothIds()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out _);

        executor.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        executor.AcceptedRuntimeProfiles.Should().ContainSingle().Which.Should().Be(RuntimeProfiles.Native);
        GdalProximityJobExecutor.SupportedProcessIds.Should().BeEquivalentTo(new[]
        {
            "proximity.euclidean-distance",
            "proximity.euclidean-allocation",
        });
    }

    [UnitTest]
    public async Task Distance_Default_RunsGdalProximity_AndPublishesGeoTiff()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("dist-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.DistanceProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("maxDistance", "500"),
                ("distUnits", "GEO"),
                ("values", "1,2"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Single().Should().StartWith("data:image/tiff");

            var invocation = runner.Invocations.Single(i => i.Tool == "python3");
            invocation.Tool.Should().Be("python3");
            invocation.Arguments[0].Should().EndWith("gdal_euclidean_distance.py");
            invocation.Arguments.Should().ContainInOrder("-nodata", "-9999");
            invocation.Arguments.Should().ContainInOrder("-distunits", "GEO");
            invocation.Arguments.Should().ContainInOrder("-maxdist", "500");
            invocation.Arguments.Should().ContainInOrder("-values", "1,2");
            invocation.Arguments[^1].Should().EndWith("output.tif");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Distance_InvalidUnits_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.DistanceProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("distUnits", "MILES"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("distUnits");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Allocation_Default_RunsPythonStep_AndPublishesGeoTiff()
    {
        var runner = SucceedingWritingOutputTif(Encoding.UTF8.GetBytes("alloc-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.AllocationProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Single().Should().StartWith("data:image/tiff");

            var invocation = runner.Invocations.Single(i => i.Tool == "python3");
            invocation.Tool.Should().Be("python3");
            invocation.Arguments[0].Should().EndWith(GdalProximityJobExecutor.AllocationScriptName);
            invocation.Arguments[1].Should().EndWith("input.tif");
            invocation.Arguments[2].Should().EndWith("output.tif");
            invocation.Arguments.Should().ContainInOrder("--dist-units", "GEO");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Allocation_WithOptions_ProjectsScriptFlags()
    {
        var runner = SucceedingWritingOutputTif(Encoding.UTF8.GetBytes("alloc-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.AllocationProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("maxDistance", "750"),
                ("distUnits", "PIXEL"),
                ("values", "3,7"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var invocation = runner.Invocations.Single(i => i.Tool == "python3");
            invocation.Tool.Should().Be("python3");
            invocation.Arguments.Should().ContainInOrder("--dist-units", "PIXEL");
            invocation.Arguments.Should().ContainInOrder("--max-distance", "750");
            invocation.Arguments.Should().ContainInOrder("--values", "3,7");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Allocation_NegativeLeadingValues_PassesSingleValuesToken()
    {
        var runner = SucceedingWritingOutputTif(Encoding.UTF8.GetBytes("alloc-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.AllocationProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("values", "-1,5"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var invocation = runner.Invocations.Single(i => i.Tool == "python3");
            invocation.Arguments.Should().Contain("--values=-1,5");
            invocation.Arguments.Should().NotContain("--values");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Allocation_InvalidUnits_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalProximityJobExecutor.AllocationProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("distUnits", "MILES"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("distUnits");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static FakeGdalCommandRunner SucceedingWritingOutputTif(byte[] outputBytes)
        => new((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            var outputPath = args.First(a => a.EndsWith("output.tif", StringComparison.Ordinal));
            File.WriteAllBytes(outputPath, outputBytes);
            return new GdalCommandResult { ExitCode = 0 };
        });

    private static GdalProximityJobExecutor NewExecutor(IGdalCommandRunner runner, out string scratch)
    {
        scratch = GdalCli.NewScratch(ScratchSuite);
        return new GdalProximityJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalProximityJobExecutor>.Instance);
    }

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
