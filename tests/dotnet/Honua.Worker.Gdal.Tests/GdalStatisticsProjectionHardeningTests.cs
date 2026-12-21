// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalStatisticsProjectionHardeningTests
{
    private const string ScratchSuite = "honua-gdal-projection-test";

    private const string MalformedBandsGdalinfo =
        """{"bands":[{"band":1.5,"minimum":0},{"minimum":0},{"band":2,"type":"Byte","minimum":1,"maximum":9,"mean":4,"stdDev":2,"histogram":{"min":0,"max":9,"buckets":[1,2]}}]}""";

    [UnitTest]
    public void ProjectStatisticsScalar_BandEntriesWithoutAnIntegerIndex_AreSkipped()
    {
        const string counts = """{"bands":[{"band":1.5},{"validCount":3},{"band":2,"validCount":5}]}""";

        var scalar = GdalRasterStatisticsJobExecutor.ProjectStatisticsScalar(MalformedBandsGdalinfo, bandFilter: null, counts);

        BandIndexes(scalar).Should().Equal(2);
    }

    [UnitTest]
    public void ProjectHistogramScalar_BandEntriesWithoutAnIntegerIndex_AreSkipped()
    {
        var scalar = GdalRasterStatisticsJobExecutor.ProjectHistogramScalar(MalformedBandsGdalinfo, bandFilter: null);

        BandIndexes(scalar).Should().Equal(2);
    }

    [UnitTest]
    public void ProjectHistogramScalar_BoundThatOverflows_IsLeftOut()
    {
        const string gdalinfo = """{"bands":[{"band":1,"histogram":{"min":1e309,"max":9,"buckets":[1]}}]}""";

        var scalar = GdalRasterStatisticsJobExecutor.ProjectHistogramScalar(gdalinfo, bandFilter: null);

        scalar.Should().NotContain("\"min\"").And.Contain("\"max\":9");
    }

    [UnitTest]
    public void ExtractZoneStatistics_FractionalBandAndOverflowingPercent_ReadAsMissing()
    {
        const string statistics = """{"bands":[{"band":1.5,"mean":7},{"band":1,"mean":3,"validPercent":1e309}]}""";

        var stats = GdalRasterZonalStatisticsJobExecutor.ExtractZoneStatistics(
            statistics, band: 1, new HashSet<string>(["mean", "count"], StringComparer.OrdinalIgnoreCase));

        stats["mean"].Should().Be(3);
        stats["count"].Should().BeNull();
        stats.Should().ContainKey("validPercent").WhoseValue.Should().BeNull();
    }

    [UnitTest]
    public void BuildScalar_DerivedStatisticThatOverflows_IsWrittenAsNull()
    {
        var requested = new HashSet<string>(["stddev", "variance"], StringComparer.OrdinalIgnoreCase);
        var stats = GdalRasterZonalStatisticsJobExecutor.ExtractZoneStatistics(
            """{"bands":[{"band":1,"stdDev":1e200}]}""", band: 1, requested);
        var rows = new List<GdalRasterZonalStatisticsJobExecutor.ZonalRow> { new(0, "zone-0", stats, SkipReason: null) };

        var scalar = GdalRasterZonalStatisticsJobExecutor.BuildScalar(band: 1, requested, rows);

        using var document = JsonDocument.Parse(scalar);
        var zone = document.RootElement.GetProperty("zones")[0];
        zone.ToString().Should().Contain("\"variance\":null").And.Contain("\"stddev\":1E+200");
    }

    [UnitTest]
    public async Task RasterClip_RetryOverAWorkspaceThatKeptTheMaskScript_Succeeds()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("fake-clipped-tif"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var executor = new GdalRasterClipJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterClipJobExecutor>.Instance);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterClipJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-input-raster")),
                ("boundary", Convert.ToBase64String(new WKBWriter().Write(UnitSquare()))));
            var workspace = GdalScratch.CreateWorkspace(scratch, job.OperationId);
            await File.WriteAllTextAsync(Path.Join(workspace, "gdal_cutline_mask.py"), "# left by an earlier attempt");

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static Polygon UnitSquare() => new GeometryFactory().CreatePolygon(
    [
        new Coordinate(0, 0),
        new Coordinate(10, 0),
        new Coordinate(10, 10),
        new Coordinate(0, 10),
        new Coordinate(0, 0),
    ]);

    private static int[] BandIndexes(string scalar)
    {
        using var document = JsonDocument.Parse(scalar);
        return document.RootElement.GetProperty("bands").EnumerateArray()
            .Select(band => band.GetProperty("band").GetInt32())
            .ToArray();
    }
}
