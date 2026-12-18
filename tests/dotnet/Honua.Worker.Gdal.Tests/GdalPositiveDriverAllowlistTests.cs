// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalPositiveDriverAllowlistTests : IDisposable
{
    private const string GeoJson = """{"type":"FeatureCollection","features":[]}""";

    private readonly string _scratch = Path.Join(
        Path.GetTempPath(),
        "honua-gdal-positive-allowlist-" + Guid.NewGuid().ToString("N"));

    public GdalPositiveDriverAllowlistTests()
    {
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() => GdalCli.CleanupScratch(_scratch);

    [UnitTest]
    public void RegisteredDriverCatalog_ComputesPositiveSkipList_SkippingAllUnlistedDrivers()
    {
        var manifestPath = Path.Join(_scratch, "drivers.txt");
        File.WriteAllLines(manifestPath, ["GTiff", "PNG", "JPEG", "PDS", "PDS4", "ISIS3", "CustomImageDriver", "ESRI Shapefile"]);
        var catalog = GdalRegisteredDriverCatalog.LoadFromManifest(manifestPath);

        var skipped = GdalRegisteredDriverCatalog.ComputeSkipList(new GdalDriverSkipRequest
        {
            AllowedDrivers = ["GTiff", "PNG", "JPEG"],
            ExplicitSkipDrivers = [],
            VrtProbeMode = GdalVrtProbeMode.DisallowVrt,
            RegisteredDriversOverride = catalog,
        });

        skipped.Should().NotContain("GTiff");
        skipped.Should().NotContain("PNG");
        skipped.Should().NotContain("JPEG");
        skipped.Should().Contain("PDS");
        skipped.Should().Contain("PDS4");
        skipped.Should().Contain("ISIS3");
        skipped.Should().Contain("CustomImageDriver");
        skipped.Should().Contain("ESRI Shapefile");
        skipped.Should().Contain("VRT");
        skipped.Should().Contain("OGR_VRT");
        skipped.Should().Contain("GDALG");
    }

    [UnitTest]
    public void BuildEnvironment_EmitsCommaSeparatedGdalSkipAndOgrSkip_PreservingSpacedDriverNames()
    {
        using var scope = GdalDriverAllowlistScope.Allow("GTiff");
        var env = GdalRuntimeHardening.BuildEnvironment(new GdalHardeningOptions(), inputReferencesRemoteVsi: false);

        env.Should().ContainKey("GDAL_SKIP");
        env.Should().ContainKey("OGR_SKIP");
        env["GDAL_SKIP"].Should().Be(env["OGR_SKIP"]);

        var tokens = env["GDAL_SKIP"].Split(',', StringSplitOptions.RemoveEmptyEntries);
        tokens.Should().NotContain("GTiff");
        tokens.Should().Contain("PDS");
        tokens.Should().Contain("PDS4");
        tokens.Should().Contain("ISIS3");
        tokens.Should().Contain("VICAR");
        tokens.Should().Contain("VRT");
        tokens.Should().Contain("ESRI Shapefile");
        tokens.Should().Contain("MapInfo File");
    }

    [UnitTest]
    public void DriverAllowlistScope_NestsAndRestoresCleanly()
    {
        GdalDriverAllowlistScope.CurrentAllowedDrivers.Should().BeNull();

        using (GdalDriverAllowlistScope.Allow("GTiff", "GeoJSON"))
        {
            GdalDriverAllowlistScope.CurrentAllowedDrivers.Should().Equal("GTiff", "GeoJSON");

            using (GdalDriverAllowlistScope.Allow("GeoJSON"))
            {
                GdalDriverAllowlistScope.CurrentAllowedDrivers.Should().Equal("GeoJSON");
            }

            GdalDriverAllowlistScope.CurrentAllowedDrivers.Should().Equal("GTiff", "GeoJSON");
        }

        GdalDriverAllowlistScope.CurrentAllowedDrivers.Should().BeNull();
    }

    [UnitTest]
    public async Task AllEightRemainingToolFamilies_EnforcePositiveDriverAllowlistScope()
    {
        await AssertRasterToolScopeAsync(
            "gdaldem",
            runner => new GdalSurfaceJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalSurfaceJobExecutor>.Instance),
            GdalJobFactory.Job(GdalSurfaceJobExecutor.SlopeProcessId, ("source", GdalCli.RasterBase64("dem"))),
            expectedAllowed: ["GTiff", "PNG", "JPEG"],
            expectedSkipped: ["PDS", "PDS4", "ISIS3", "VRT", "GeoJSON", "ESRI Shapefile", "netCDF"]);

        await AssertRasterToolScopeAsync(
            "gdal_viewshed",
            runner => new GdalViewshedJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalViewshedJobExecutor>.Instance),
            GdalJobFactory.Job(
                GdalViewshedJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("observerX", "1"),
                ("observerY", "1")),
            expectedAllowed: ["GTiff", "PNG", "JPEG"],
            expectedSkipped: ["PDS", "ISIS3", "VRT", "GeoJSON", "ESRI Shapefile"]);

        await AssertRasterToolScopeAsync(
            "gdal_contour",
            runner => new GdalContourJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalContourJobExecutor>.Instance),
            GdalJobFactory.Job(
                GdalContourJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("interval", "10")),
            expectedAllowed: ["GTiff", "PNG", "JPEG", "GeoJSON"],
            expectedSkipped: ["PDS", "ISIS3", "VRT", "ESRI Shapefile", "OpenFileGDB"]);

        await AssertPolygonizeScopeAsync();
        await AssertCalcExecutorsScopeAsync();
        await AssertProximityDistanceScopeAsync();
        await AssertVectorToRasterToolsScopeAsync();
    }

    private async Task AssertPolygonizeScopeAsync()
    {
        var captured = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            captured[tool] = CaptureEffectiveSkipList();
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            var target = args.First(a => a.EndsWith(tool == "ogr2ogr" ? "valid.geojson" : "output.geojson", StringComparison.Ordinal));
            File.WriteAllText(target, GeoJson);
            return new GdalCommandResult { ExitCode = 0 };
        });

        var executor = new GdalPolygonizeJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalPolygonizeJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalPolygonizeJobExecutor.HandledProcessId,
            ("source", GdalCli.RasterBase64("dem")),
            ("connectedness", "8"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

        captured["gdal_polygonize.py"].Should().NotContain("GTiff").And.NotContain("GeoJSON");
        captured["gdal_polygonize.py"].Should().Contain("PDS").And.Contain("VRT").And.Contain("ESRI Shapefile");
        captured["ogr2ogr"].Should().NotContain("GeoJSON");
        captured["ogr2ogr"].Should().Contain("GTiff").And.Contain("PDS").And.Contain("OGR_VRT");
    }

    private async Task AssertCalcExecutorsScopeAsync()
    {
        await AssertRasterToolScopeAsync(
            "gdal_calc.py",
            runner => new GdalRasterReclassifyJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterReclassifyJobExecutor>.Instance),
            GdalJobFactory.Job(
                GdalRasterReclassifyJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("remap", "0..10:1")),
            expectedAllowed: ["GTiff", "PNG", "JPEG"],
            expectedSkipped: ["PDS", "VRT", "GeoJSON", "ESRI Shapefile"]);

        await AssertRasterToolScopeAsync(
            "gdal_calc.py",
            runner => new GdalRasterMapAlgebraJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance),
            GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", GdalCli.RasterBase64("dem")),
                ("expression", "A*2"),
                ("noData", "-9999")),
            expectedAllowed: ["GTiff", "PNG", "JPEG"],
            expectedSkipped: ["PDS", "VRT", "GeoJSON", "ESRI Shapefile"]);

        await AssertRasterToolScopeAsync(
            "gdal_calc.py",
            runner => new GdalRasterSpectralIndexJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance),
            GdalJobFactory.Job(
                GdalRasterSpectralIndexJobExecutor.HandledProcessId,
                ("index", "NDVI"),
                ("nir", GdalCli.RasterBase64("nir")),
                ("red", GdalCli.RasterBase64("red"))),
            expectedAllowed: ["GTiff", "PNG", "JPEG"],
            expectedSkipped: ["PDS", "VRT", "GeoJSON", "ESRI Shapefile"]);
    }

    private async Task AssertProximityDistanceScopeAsync()
    {
        IReadOnlyList<string>? skipped = null;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            skipped = CaptureEffectiveSkipList();
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("prox"));
            return new GdalCommandResult { ExitCode = 0 };
        });

        var executor = new GdalProximityJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalProximityJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalProximityJobExecutor.DistanceProcessId,
            ("source", GdalCli.RasterBase64("dem")));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

        var distanceCall = runner.Invocations.Single(i => i.Tool == "python3");
        distanceCall.Arguments.Should().ContainInOrder("--allowed-drivers", "GTiff,PNG,JPEG");
        skipped.Should().NotBeNull();
        skipped!.Should().NotContain("GTiff").And.NotContain("PNG").And.NotContain("JPEG");
        skipped.Should().Contain("PDS").And.Contain("VRT").And.Contain("GeoJSON");
    }

    private async Task AssertVectorToRasterToolsScopeAsync()
    {
        IReadOnlyList<string>? rasterizeSkipped = null;
        var rasterizeRunner = new FakeGdalCommandRunner((_, args, _) =>
        {
            rasterizeSkipped = CaptureEffectiveSkipList();
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("tif"));
            return new GdalCommandResult { ExitCode = 0 };
        });
        var rasterizeExecutor = new GdalRasterizeJobExecutor(
            rasterizeRunner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterizeJobExecutor>.Instance);
        var rasterizeJob = GdalJobFactory.Job(
            GdalRasterizeJobExecutor.HandledProcessId,
            ("source", GdalCli.Base64(GeoJson)),
            ("burnValue", "1"),
            ("width", "16"),
            ("height", "16"));

        var rasterizeResult = await rasterizeExecutor.ExecuteAsync(
            rasterizeJob, new RecordingJobExecutionContext(rasterizeJob.OperationId), default);
        rasterizeResult.Status.Should().Be(ExecutionJobStatus.Succeeded, rasterizeResult.ErrorMessage);
        rasterizeSkipped.Should().NotBeNull();
        rasterizeSkipped!.Should().NotContain("GeoJSON").And.NotContain("GTiff");
        rasterizeSkipped.Should().Contain("ESRI Shapefile").And.Contain("GPKG").And.Contain("OGR_VRT").And.Contain("PDS");

        IReadOnlyList<string>? gridSkipped = null;
        var gridRunner = new FakeGdalCommandRunner((_, args, _) =>
        {
            gridSkipped = CaptureEffectiveSkipList();
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("tif"));
            return new GdalCommandResult { ExitCode = 0 };
        });
        var gridExecutor = new GdalRasterInterpolateJobExecutor(
            gridRunner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterInterpolateJobExecutor>.Instance);
        var gridJob = GdalJobFactory.Job(
            GdalRasterInterpolateJobExecutor.IdwProcessId,
            ("points", GdalCli.Base64(GeoJson)),
            ("width", "16"),
            ("height", "16"));

        var gridResult = await gridExecutor.ExecuteAsync(
            gridJob, new RecordingJobExecutionContext(gridJob.OperationId), default);
        gridResult.Status.Should().Be(ExecutionJobStatus.Succeeded, gridResult.ErrorMessage);
        gridSkipped.Should().NotBeNull();
        gridSkipped!.Should().NotContain("GeoJSON").And.NotContain("GTiff");
        gridSkipped.Should().Contain("ESRI Shapefile").And.Contain("CSV").And.Contain("OGR_VRT").And.Contain("PDS");
    }

    [GdalCliFact("gdalinfo", "gdaldem")]
    [Protocol(Honua.TestKit.Constants.ProtocolNames.TestQuality)]
    [Operation(Honua.TestKit.Constants.Operations.TestInfrastructure)]
    public async Task RealGdal_JpegPdsPolyglot_IsRefusedUnderPositiveAllowlist()
    {
        var runner = new ProcessGdalCommandRunner(
            Microsoft.Extensions.Options.Options.Create(new GdalHardeningOptions()),
            Microsoft.Extensions.Options.Options.Create(new AwsS3Options()),
            Microsoft.Extensions.Options.Options.Create(new AzureBlobOptions()),
            NullLogger<ProcessGdalCommandRunner>.Instance);

        var pdsLabel = Encoding.ASCII.GetBytes(
            "PDS_VERSION_ID = PDS3\r\nRECORD_TYPE = FIXED_LENGTH\r\nRECORD_BYTES = 16\r\n^IMAGE = \"/etc/passwd\"\r\nEND\r\n");
        var polyglot = Path.Join(_scratch, "polyglot.tif");
        await File.WriteAllBytesAsync(polyglot, pdsLabel);

        var opts = new GdalWorkerOptions { ScratchRoot = _scratch };
        using var scope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
        var output = Path.Join(_scratch, "slope.tif");
        var result = await runner.RunAsync("gdaldem", ["slope", "-of", "GTiff", polyglot, output], _scratch, default);

        result.Succeeded.Should().BeFalse("PDS driver must be unregistered by positive GDAL_SKIP");
        File.Exists(output).Should().BeFalse();
    }

    private async Task AssertRasterToolScopeAsync(
        string expectedTool,
        Func<IGdalCommandRunner, Honua.Core.Features.ControlPlane.Abstractions.IProcessExecutor> executorFactory,
        ExecutionJobRecord job,
        string[] expectedAllowed,
        string[] expectedSkipped)
    {
        IReadOnlyList<string>? capturedSkip = null;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == expectedTool)
            {
                capturedSkip = CaptureEffectiveSkipList();
            }

            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("output"));
            return new GdalCommandResult { ExitCode = 0 };
        });

        var executor = executorFactory(runner);
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        capturedSkip.Should().NotBeNull($"{expectedTool} must have executed under an allowlist scope");
        foreach (var allowed in expectedAllowed)
        {
            capturedSkip!.Should().NotContain(allowed);
        }

        foreach (var skipped in expectedSkipped)
        {
            capturedSkip!.Should().Contain(skipped);
        }
    }

    private static string[] CaptureEffectiveSkipList()
        => GdalRuntimeHardening.BuildEnvironment(new GdalHardeningOptions(), inputReferencesRemoteVsi: false)["GDAL_SKIP"]
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
}
