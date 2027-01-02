// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalPositiveDriverAllowlistTests : IDisposable
{
    private const string GeoJson = """{"type":"FeatureCollection","features":[]}""";

    private static readonly string ShapefileDriver =
        GdalVectorDriverAllowlist.ResolveDriversForPath("input.shp")[0];

    private readonly string _scratch = Path.Join(
        Path.GetTempPath(),
        "honua-gdal-positive-allowlist-" + Guid.NewGuid().ToString("N"));

    private readonly record struct RasterToolScopeCase
    {
        public required string ExpectedTool { get; init; }
        public required Func<IGdalCommandRunner, IProcessExecutor> ExecutorFactory { get; init; }
        public required ExecutionJobRecord Job { get; init; }
        public required string[] ExpectedAllowed { get; init; }
        public required string[] ExpectedSkipped { get; init; }
    }

    public GdalPositiveDriverAllowlistTests()
    {
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() => GdalCli.CleanupScratch(_scratch);

    [UnitTest]
    public void RegisteredDriverCatalog_ComputesPositiveSkipList_SkippingAllUnlistedDrivers()
    {
        var manifestPath = Path.Join(_scratch, "drivers.txt");
        File.WriteAllLines(manifestPath, ["GTiff", "PNG", "JPEG", "PDS", "PDS4", "ISIS3", "CustomImageDriver", ShapefileDriver]);
        var catalog = GdalRegisteredDriverCatalog.LoadFromManifest(manifestPath);

        var skipped = GdalRegisteredDriverCatalog.ComputeSkipList(new GdalDriverSkipRequest
        {
            AllowedDrivers = ["GTiff", "PNG", "JPEG"],
            ExplicitSkipDrivers = [],
            VrtProbeMode = GdalVrtProbeMode.DisallowVrt,
            RegisteredDriversOverride = catalog,
        });

        skipped.Should().NotContain("GTiff").And.NotContain("PNG").And.NotContain("JPEG");
        skipped.Should().Contain("PDS").And.Contain("PDS4").And.Contain("ISIS3")
            .And.Contain("CustomImageDriver").And.Contain(ShapefileDriver);
        skipped.Should().NotContain("Memory");
    }

    [UnitTest]
    public void BuildEnvironment_EmitsCommaSeparatedGdalSkip_PreservingSpacedDriverNamesAndExcludingMemoryAlias()
    {
        using var scope = GdalDriverAllowlistScope.Allow("GTiff");
        var options = new GdalHardeningOptions();
        options.SkipDrivers.Add("Memory");
        var env = GdalRuntimeHardening.BuildEnvironment(options, inputReferencesRemoteVsi: false);

        env.Should().ContainKey("GDAL_SKIP");
        env.Should().NotContainKey("OGR_SKIP");

        var tokens = env["GDAL_SKIP"].Split(',', StringSplitOptions.RemoveEmptyEntries);
        tokens.Should().NotContain("GTiff").And.NotContain("Memory");
        tokens.Should().Contain("PDS").And.Contain("PDS4").And.Contain("ISIS3")
            .And.Contain("VICAR").And.Contain("VRT").And.Contain(ShapefileDriver).And.Contain("MapInfo File");
    }

    [UnitTest]
    public void EffectiveSkipDrivers_IntersectsActiveScopeWithConfiguredAllowedDrivers()
    {
        var hardening = new GdalHardeningOptions { AllowedDrivers = ["GTiff"] };
        var workerOptions = new GdalWorkerOptions();

        using var scope = GdalDriverAllowlistScope.AllowRasterRead(workerOptions);
        var skipped = GdalRuntimeHardening.EffectiveSkipDrivers(hardening);

        skipped.Should().NotContain("GTiff");
        skipped.Should().Contain("PNG").And.Contain("JPEG").And.Contain("PDS").And.Contain("VRT");

        var vrtProbeSkipped = GdalRuntimeHardening.EffectiveSkipDriversForVrtOutputProbe(hardening);
        vrtProbeSkipped.Should().NotContain("GTiff").And.NotContain("VRT");
        vrtProbeSkipped.Should().Contain("PNG").And.Contain("JPEG");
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
        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdaldem",
            ExecutorFactory = runner => new GdalSurfaceJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalSurfaceJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalSurfaceJobExecutor.SlopeProcessId, ("source", GdalCli.RasterBase64("dem"))),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG"],
            ExpectedSkipped = ["PDS", "PDS4", "ISIS3", "VRT", "GeoJSON", ShapefileDriver, "netCDF"],
        });

        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdal_viewshed",
            ExecutorFactory = runner => new GdalViewshedJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalViewshedJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalViewshedJobExecutor.HandledProcessId, ("source", GdalCli.RasterBase64("dem")), ("observerX", "1"), ("observerY", "1")),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG"],
            ExpectedSkipped = ["PDS", "ISIS3", "VRT", "GeoJSON", ShapefileDriver],
        });

        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdal_contour",
            ExecutorFactory = runner => new GdalContourJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalContourJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalContourJobExecutor.HandledProcessId, ("source", GdalCli.RasterBase64("dem")), ("interval", "10")),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG", "GeoJSON"],
            ExpectedSkipped = ["PDS", "ISIS3", "VRT", ShapefileDriver, "OpenFileGDB"],
        });

        await AssertPolygonizeScopeAsync();
        await AssertCalcExecutorsScopeAsync();
        await AssertProximityDistanceScopeAsync();
        await AssertRasterizeScopeAsync();
        await AssertGridScopeAsync();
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
        captured["gdal_polygonize.py"].Should().Contain("PDS").And.Contain("VRT").And.Contain(ShapefileDriver);
        captured["ogr2ogr"].Should().NotContain("GeoJSON");
        captured["ogr2ogr"].Should().Contain("GTiff").And.Contain("PDS").And.Contain("OGR_VRT");
    }

    private async Task AssertCalcExecutorsScopeAsync()
    {
        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdal_calc.py",
            ExecutorFactory = runner => new GdalRasterReclassifyJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterReclassifyJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalRasterReclassifyJobExecutor.HandledProcessId, ("source", GdalCli.RasterBase64("dem")), ("remap", "0..10:1")),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG"],
            ExpectedSkipped = ["PDS", "VRT", "GeoJSON", ShapefileDriver],
        });

        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdal_calc.py",
            ExecutorFactory = runner => new GdalRasterMapAlgebraJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalRasterMapAlgebraJobExecutor.HandledProcessId, ("sources", GdalCli.RasterBase64("dem")), ("expression", "A*2"), ("dataType", "Float32"), ("noData", "-9999")),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG"],
            ExpectedSkipped = ["PDS", "VRT", "GeoJSON", ShapefileDriver],
        });

        await AssertRasterToolScopeAsync(new RasterToolScopeCase
        {
            ExpectedTool = "gdal_calc.py",
            ExecutorFactory = runner => new GdalRasterSpectralIndexJobExecutor(runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance),
            Job = GdalJobFactory.Job(GdalRasterSpectralIndexJobExecutor.HandledProcessId, ("index", "NDVI"), ("nir", GdalCli.RasterBase64("nir")), ("red", GdalCli.RasterBase64("red"))),
            ExpectedAllowed = ["GTiff", "PNG", "JPEG"],
            ExpectedSkipped = ["PDS", "VRT", "GeoJSON", ShapefileDriver],
        });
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
        var job = GdalJobFactory.Job(GdalProximityJobExecutor.DistanceProcessId, ("source", GdalCli.RasterBase64("dem")));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

        var distanceCall = runner.Invocations.Single(i => i.Tool == "python3");
        distanceCall.Arguments.Should().ContainInOrder("--allowed-drivers", "GTiff,PNG,JPEG");
        skipped.Should().NotBeNull();
        skipped!.Should().NotContain("GTiff").And.NotContain("PNG").And.NotContain("JPEG");
        skipped.Should().Contain("PDS").And.Contain("VRT").And.Contain("GeoJSON");
    }

    private async Task AssertRasterizeScopeAsync()
    {
        IReadOnlyList<string>? skipped = null;
        var runner = new FakeGdalCommandRunner((_, args, _) =>
        {
            skipped = CaptureEffectiveSkipList();
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("tif"));
            return new GdalCommandResult { ExitCode = 0 };
        });
        var executor = new GdalRasterizeJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterizeJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalRasterizeJobExecutor.HandledProcessId,
            ("source", GdalCli.Base64(GeoJson)),
            ("burnValue", "1"),
            ("width", "16"),
            ("height", "16"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        skipped.Should().NotBeNull();
        skipped!.Should().NotContain("GeoJSON").And.NotContain("GTiff");
        skipped.Should().Contain(ShapefileDriver).And.Contain("GPKG").And.Contain("OGR_VRT").And.Contain("PDS");
    }

    private async Task AssertGridScopeAsync()
    {
        IReadOnlyList<string>? skipped = null;
        var runner = new FakeGdalCommandRunner((_, args, _) =>
        {
            skipped = CaptureEffectiveSkipList();
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("tif"));
            return new GdalCommandResult { ExitCode = 0 };
        });
        var executor = new GdalRasterInterpolateJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterInterpolateJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalRasterInterpolateJobExecutor.IdwProcessId,
            ("points", GdalCli.Base64(GeoJson)),
            ("zField", "value"),
            ("width", "16"),
            ("height", "16"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        skipped.Should().NotBeNull();
        skipped!.Should().NotContain("GeoJSON").And.NotContain("GTiff");
        skipped.Should().Contain(ShapefileDriver).And.Contain("CSV").And.Contain("OGR_VRT").And.Contain("PDS");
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

        var polyglotBytes = BuildJpegWithPdsComment(
            "PDS_VERSION_ID = PDS3\r\nRECORD_TYPE = FIXED_LENGTH\r\nRECORD_BYTES = 16\r\n^IMAGE = \"/etc/passwd\"\r\nEND\r\n");
        var polyglot = Path.Join(_scratch, "polyglot.jpg");
        await File.WriteAllBytesAsync(polyglot, polyglotBytes);

        var opts = new GdalWorkerOptions { ScratchRoot = _scratch };
        using var scope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff");
        var output = Path.Join(_scratch, "slope.tif");
        var result = await runner.RunAsync("gdaldem", ["slope", "-of", "GTiff", polyglot, output], _scratch, default);

        result.Succeeded.Should().BeFalse("PDS driver must be unregistered by positive GDAL_SKIP");
        File.Exists(output).Should().BeFalse();
    }

    private static byte[] BuildJpegWithPdsComment(string pdsLabel)
    {
        var comment = Encoding.ASCII.GetBytes(pdsLabel);
        var bytes = new byte[2 + 2 + 2 + comment.Length + 2];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xFE;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), (ushort)(comment.Length + 2));
        comment.CopyTo(bytes, 6);
        bytes[^2] = 0xFF;
        bytes[^1] = 0xD9;
        return bytes;
    }

    private async Task AssertRasterToolScopeAsync(RasterToolScopeCase testCase)
    {
        IReadOnlyList<string>? capturedSkip = null;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == testCase.ExpectedTool)
            {
                capturedSkip = CaptureEffectiveSkipList();
            }

            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("output"));
            return new GdalCommandResult { ExitCode = 0 };
        });

        var executor = testCase.ExecutorFactory(runner);
        var result = await executor.ExecuteAsync(testCase.Job, new RecordingJobExecutionContext(testCase.Job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        capturedSkip.Should().NotBeNull($"{testCase.ExpectedTool} must have executed under an allowlist scope");
        foreach (var allowed in testCase.ExpectedAllowed)
        {
            capturedSkip!.Should().NotContain(allowed);
        }

        foreach (var skipped in testCase.ExpectedSkipped)
        {
            capturedSkip!.Should().Contain(skipped);
        }
    }

    private static string[] CaptureEffectiveSkipList()
        => GdalRuntimeHardening.BuildEnvironment(new GdalHardeningOptions(), inputReferencesRemoteVsi: false)["GDAL_SKIP"]
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
}
