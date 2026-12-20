// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class AuditWave21GdalTests
{
    private const string ScratchSuite = "honua-gdal-audit-w21-test";

    private const string ValidGdalinfo =
        """{"driverShortName":"GTiff","size":[4,4],"bands":[{"band":1,"type":"Float32","block":[4,4]}]}""";

    [UnitTest]
    public async Task ZonalStatistics_NonFiniteDerivedVariance_EmitsNullInsteadOfThrowing()
    {
        const string statsJson =
            """{"bands":[{"band":1,"minimum":1,"maximum":1e200,"mean":1e200,"stdDev":1e200,"validCount":1e200}]}""";
        var runner = new FakeGdalCommandRunner((tool, args, workDir) => tool switch
        {
            "gdalinfo" => new GdalCommandResult { ExitCode = 0, StandardOutput = ValidGdalinfo },
            "gdalwarp" => WriteFakeOutput(args[^1]),
            "python3" => new GdalCommandResult { ExitCode = 0, StandardOutput = statsJson },
            _ => new GdalCommandResult { ExitCode = 1, StandardError = tool },
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterZonalStatisticsJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterZonalStatisticsJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterZonalStatisticsJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("zones", CreateSinglePolygonCollectionBase64()),
                ("statistics", "mean,sum,variance"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(GdalCli.DecodeDataUri(context.Artifacts[0])));
            var zone = doc.RootElement.GetProperty("zones")[0];
            zone.GetProperty("variance").ValueKind.Should().Be(JsonValueKind.Null);
            zone.GetProperty("sum").ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task ZonalStatistics_NonIntegerBandNumber_SkipsZoneInsteadOfThrowingFormatException()
    {
        const string statsJson = """{"bands":[{"band":1.5,"minimum":1,"validCount":4}]}""";
        var runner = new FakeGdalCommandRunner((tool, args, workDir) => tool switch
        {
            "gdalinfo" => new GdalCommandResult { ExitCode = 0, StandardOutput = ValidGdalinfo },
            "gdalwarp" => WriteFakeOutput(args[^1]),
            "python3" => new GdalCommandResult { ExitCode = 0, StandardOutput = statsJson },
            _ => new GdalCommandResult { ExitCode = 1, StandardError = tool },
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterZonalStatisticsJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterZonalStatisticsJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterZonalStatisticsJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("zones", CreateSinglePolygonCollectionBase64()),
                ("statistics", "min"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(GdalCli.DecodeDataUri(context.Artifacts[0])));
            doc.RootElement.GetProperty("zones")[0].GetProperty("min").ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public void RasterStatistics_MissingOrNonIntegerBandAndOverflowDouble_DoesNotThrow()
    {
        const string gdalinfo =
            """{"bands":[{"band":1.5},{"band":1,"type":"Float32"}]}""";
        const string counts =
            """{"bands":[{"missing":true},{"band":1.5,"validCount":1},{"band":1,"validCount":2,"minimum":1e309,"maximum":5.0}]}""";

        var act = () => GdalRasterStatisticsJobExecutor.ProjectStatisticsScalar(gdalinfo, null, counts);

        var json = act.Should().NotThrow().Subject;
        using var doc = JsonDocument.Parse(json);
        var band = doc.RootElement.GetProperty("bands")[0];
        band.GetProperty("max").GetDouble().Should().Be(5.0);
        band.TryGetProperty("min", out _).Should().BeFalse();
    }

    [UnitTest]
    public void RasterHistogram_NonIntegerBandAndOverflowDouble_DoesNotThrow()
    {
        const string gdalinfo =
            """{"bands":[{"band":1.5},{"band":1,"histogram":{"min":1e309,"max":10.0,"buckets":[1,2]}}]}""";

        var act = () => GdalRasterStatisticsJobExecutor.ProjectHistogramScalar(gdalinfo, null);

        var json = act.Should().NotThrow().Subject;
        using var doc = JsonDocument.Parse(json);
        var band = doc.RootElement.GetProperty("bands")[0];
        band.GetProperty("max").GetDouble().Should().Be(10.0);
        band.TryGetProperty("min", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task RasterClip_ExistingMaskScriptInWorkspace_OverwritesAndSucceeds()
    {
        var runner = new FakeGdalCommandRunner((tool, args, workDir) => tool switch
        {
            "gdalinfo" => new GdalCommandResult { ExitCode = 0, StandardOutput = ValidGdalinfo },
            "gdalwarp" => WriteFakeOutput(args[^1]),
            "python3" => WriteFakeOutput(args[^1]),
            _ => new GdalCommandResult { ExitCode = 1, StandardError = tool },
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterClipJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterClipJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterClipJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("boundary", CreatePolygonWkbBase64()));
            var workspace = Path.Join(scratch, job.OperationId);
            Directory.CreateDirectory(workspace);
            await File.WriteAllTextAsync(Path.Join(workspace, "gdal_cutline_mask.py"), "stale");
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static GdalCommandResult WriteFakeOutput(string outputPath)
    {
        File.WriteAllBytes(outputPath, Encoding.UTF8.GetBytes("fake-tif"));
        return new GdalCommandResult { ExitCode = 0 };
    }

    private static string CreatePolygonWkbBase64()
    {
        var polygon = CreateUnitPolygon();
        return Convert.ToBase64String(new WKBWriter().Write(polygon));
    }

    private static string CreateSinglePolygonCollectionBase64()
    {
        var geometryJson = new GeoJsonWriter().Write(CreateUnitPolygon());
        var collection = $$"""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"id":1},"geometry":{{geometryJson}}}]}""";
        return GdalCli.Base64(collection);
    }

    private static Polygon CreateUnitPolygon() => new GeometryFactory().CreatePolygon(
    [
        new Coordinate(0, 0),
        new Coordinate(1, 0),
        new Coordinate(1, 1),
        new Coordinate(0, 1),
        new Coordinate(0, 0),
    ]);
}
