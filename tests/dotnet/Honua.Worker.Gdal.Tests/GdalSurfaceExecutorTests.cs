// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalSurfaceExecutorTests
{
    private const string ScratchSuite = "honua-gdal-surface-test";

    private static string Base64(string text) => GdalCli.Base64(text);

    [UnitTest]
    public void GdalSurfaceExecutor_DeclaresNativeRuntimeProfile()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out _);

        executor.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        executor.AcceptedRuntimeProfiles.Should().NotBeNull().And.ContainSingle()
            .Which.Should().Be(RuntimeProfiles.Native);
        executor.AcceptedRuntimeProfiles.Should().NotContain(RuntimeProfiles.Managed);
    }

    [UnitTest]
    public void GdalSurfaceExecutor_AdvertisesAllSixSurfaceIds()
    {
        GdalSurfaceJobExecutor.SupportedProcessIds.Should().BeEquivalentTo(new[]
        {
            "surface.slope",
            "surface.aspect",
            "surface.hillshade",
            "surface.rugosity-tri",
            "surface.rugosity-tpi",
            "surface.roughness",
        });
    }

    [UnitTest]
    public async Task Slope_Default_RunsGdaldemSlope_AndPublishesGeoTiffArtifact()
    {
        var output = Encoding.UTF8.GetBytes("fake-slope-tif");
        var runner = FakeGdalCommandRunner.Succeeding(output);
        var executor = NewExecutor(runner, out var scratch);

        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Should().ContainSingle();
            context.Artifacts[0].Should().StartWith("data:image/tiff");

            var invocation = runner.Invocations.Single(i => i.Tool == "gdaldem");
            invocation.Tool.Should().Be("gdaldem");
            invocation.Arguments.Should().StartWith(new[] { "slope" });
            invocation.Arguments.Should().NotContain("-p", because: "default slope units are degrees");
            invocation.Arguments.Should().NotContain("-s", because: "omitting -s lets gdaldem derive horizontal scale from CRS units");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Slope_ExplicitZFactor_PassesScaleFlag()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("zFactor", "111120"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments.Should().ContainInOrder("-s", "111120");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Hillshade_Default_OmitsScaleFlag()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.HillshadeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments.Should().NotContain("-s");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Slope_Percent_PassesDashPFlag()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("units", "percent"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded);
            runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments.Should().Contain("-p");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Slope_Radians_RejectedBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("units", "radians"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("unsupported slope units");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Hillshade_PassesAzimuthAltitudeAndScaleFactor()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            // 111120 is the canonical degrees-to-meters scale that callers
            // working with geographic DEMs supply. The catalog declares
            // zFactor as a vertical-to-horizontal scale ratio, so it must
            // reach gdaldem as -s/-scale, NOT -z (vertical exaggeration).
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.HillshadeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("azimuth", "270"),
                ("altitude", "30"),
                ("zFactor", "111120"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

            var args = runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments;
            args.Should().StartWith(new[] { "hillshade" });
            args.Should().ContainInOrder("-az", "270");
            args.Should().ContainInOrder("-alt", "30");
            args.Should().ContainInOrder("-s", "111120");
            args.Should().NotContain("-z",
                because: "the catalog declares zFactor as a unit ratio, which maps to gdaldem -s rather than -z (vertical exaggeration)");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Hillshade_AzimuthOutOfRange_RejectedBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.HillshadeProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("azimuth", "400"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("azimuth");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Aspect_RunsGdaldemAspect_NoExtraSwitches()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.AspectProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

            var args = runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments;
            args.Should().StartWith(new[] { "aspect" });
            args.Should().Contain("-q");
            args.Should().NotContain("-az");
            args.Should().NotContain("-alt");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public Task RugosityTri_RunsMatchingSubcommand()
        => AssertSubcommand(GdalSurfaceJobExecutor.RugosityTriProcessId, "TRI");

    [UnitTest]
    public Task RugosityTpi_RunsMatchingSubcommand()
        => AssertSubcommand(GdalSurfaceJobExecutor.RugosityTpiProcessId, "TPI");

    [UnitTest]
    public Task Roughness_RunsMatchingSubcommand()
        => AssertSubcommand(GdalSurfaceJobExecutor.RoughnessProcessId, "roughness");

    private async Task AssertSubcommand(string processId, string expectedSubcommand)
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(processId, ("source", GdalCli.RasterBase64("fake-dem")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single(i => i.Tool == "gdaldem").Arguments[0].Should().Be(expectedSubcommand);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Rugosity_WindowRadiusOtherThanOne_RejectedBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.RugosityTriProcessId,
                ("source", GdalCli.RasterBase64("fake-dem")),
                ("windowRadius", "2"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("windowRadius");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MissingSource_FailsWithClearMessage()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out var scratch);
        try
        {
            var job = GdalJobFactory.Job(GdalSurfaceJobExecutor.SlopeProcessId);

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("source");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task UnknownProcessId_FailsWithRoutingError()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out var scratch);
        try
        {
            var job = GdalJobFactory.Job("not.surface", ("source", Base64("x")));
            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("not handled");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [GdalCliFact("gdaldem", "gdalinfo")]
    [Protocol(ProtocolNames.TestQuality)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Slope_WithRealGdaldem_OverConstantDem_ProducesZeroSlopeEverywhere()
    {
        var scratch = NewScratch();
        var executor = new GdalSurfaceJobExecutor(
            new ProcessGdalCommandRunner(
                Microsoft.Extensions.Options.Options.Create(new GdalHardeningOptions()),
                Microsoft.Extensions.Options.Options.Create(new AwsS3Options()),
                Microsoft.Extensions.Options.Options.Create(new AzureBlobOptions()),
                NullLogger<ProcessGdalCommandRunner>.Instance),
            GdalJobFactory.Options(scratch),
            NullLogger<GdalSurfaceJobExecutor>.Instance);

        try
        {
            var demBytes = await GdalCli.GenerateSampleDemAsync(scratch).ConfigureAwait(false);
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", Convert.ToBase64String(demBytes)));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Should().ContainSingle();
            var artifact = context.Artifacts[0];
            artifact.Should().StartWith("data:image/tiff");
            // GeoTIFF magic bytes: II*\0 (little-endian) or MM\0* (big-endian).
            var payload = GdalCli.DecodeDataUri(artifact);
            payload.Should().HaveCountGreaterThan(4);
            (payload[0] == 0x49 && payload[1] == 0x49 || payload[0] == 0x4D && payload[1] == 0x4D)
                .Should().BeTrue("output must be a real GeoTIFF");

            // The value oracle. The source DEM is constant at
            // GdalCli.SampleDemConstantElevation, so slope must be identically zero. Without
            // this the assertions above pass for any GeoTIFF gdaldem happens to emit.
            var statistics = await GdalCli.ReadBandStatisticsAsync(payload, scratch).ConfigureAwait(false);

            // Shape and coverage first. Extrema alone are not an "everywhere" oracle: a raster
            // carrying one valid zero cell and NoData elsewhere reports minimum == maximum == 0
            // too, because gdalinfo -stats skips NoData. gdaldem runs without -compute_edges, so
            // the one-cell border is allowed to be NoData and the interior is the coverage floor.
            statistics.Width.Should().Be(GdalCli.SampleDemSize, "slope preserves the source grid");
            statistics.Height.Should().Be(GdalCli.SampleDemSize, "slope preserves the source grid");
            // gdalinfo rounds its percentage (196/256 cells is reported as 76.56%).
            // Recover the whole-cell count so that rounding is tolerated but losing even
            // one interior cell still fails the coverage floor.
            var validCellCount = Math.Round(statistics.ValidPercent * statistics.Width * statistics.Height / 100);
            validCellCount.Should().BeGreaterThanOrEqualTo(
                MinimumSlopeValidCellCount,
                "every interior cell of a fully valid DEM must survive as a slope value; only "
                + "gdaldem's own edge border may be NoData");

            statistics.Minimum.Should().BeApproximately(
                0.0, 1e-6, "slope over a constant surface is zero everywhere");
            statistics.Maximum.Should().BeApproximately(
                0.0, 1e-6, "slope over a constant surface is zero everywhere");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private const int MinimumSlopeValidCellCount =
        (GdalCli.SampleDemSize - 2) * (GdalCli.SampleDemSize - 2);

    [UnitTest]
    public async Task Slope_ReferencedObjectStoreCog_RunsGdaldemWithTheDeclaredRemoteInput()
    {
        GdalRemoteInputs? classified = null;
        string? inputArgument = null;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            classified = GdalRemoteInputScope.Classify(args);
            inputArgument = args[^2];
            return new GdalCommandResult { ExitCode = 1, StandardError = "stop" };
        });
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var descriptor = new ObjectStoreCogRasterSourceDescriptor
            {
                Provider = CloudStorageProvider.AwsS3,
                StoreReference = "imagery",
                ObjectKey = "dem.tif",
                DeclaredDimensions = new RasterSourceDimensions(100, 100, 1, 16),
                DeclaredPixelScale = new RasterSourcePixelScale(30d, 30d),
                Version = "version-1",
                Content = new RasterContentIdentity
                {
                    SizeBytes = 1024,
                    MediaType = "image/tiff",
                    ETag = "etag-1",
                },
                SecurityContext = new RasterSecurityContextReference
                {
                    TenantId = "tenant-a",
                    AuthorizationSnapshotReference = "catalog-registration:1",
                },
            };
            var job = GdalJobFactory.Job(GdalSurfaceJobExecutor.SlopeProcessId);
            var parameters = (Dictionary<string, string>)job.Spec.Parameters;
            parameters[GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] =
                RasterSourceJson.Serialize(descriptor);

            await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            inputArgument.Should().StartWith("/vsis3/");
            classified.Should().Be(
                new GdalRemoteInputs(Remote: true, S3: true, Azure: false),
                "gdaldem must open the executor-declared object-store COG with remote access");
            GdalRemoteInputScope.Classify(new[] { inputArgument! }).Should().Be(
                GdalRemoteInputs.None,
                "the scope closes when the executor returns");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static GdalSurfaceJobExecutor NewExecutor(IGdalCommandRunner runner, out string scratch)
    {
        scratch = NewScratch();
        return new GdalSurfaceJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalSurfaceJobExecutor>.Instance);
    }

    private static string NewScratch() => GdalCli.NewScratch(ScratchSuite);

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
