// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class CsvFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnrelatedXBeforeLatLon_PairsLonWithLatAndPreservesX()
    {
        var csv = """
            id,x,lat,lon
            1,5,21.3,-157.8
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        var feature = features.Should().ContainSingle().Subject;
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-157.8, 1e-6);
        point.Y.Should().BeApproximately(21.3, 1e-6);
        feature.Attributes["x"].Should().Be("5");
        feature.Attributes.Exists("lat").Should().BeFalse();
        feature.Attributes.Exists("lon").Should().BeFalse();
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_NonNumericXBeforeLatLon_PairsLonWithLatAndPreservesX()
    {
        var csv = """
            id,x,lat,lon
            1,code-a,21.3,-157.8
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        var feature = features.Should().ContainSingle().Subject;
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-157.8, 1e-6);
        point.Y.Should().BeApproximately(21.3, 1e-6);
        feature.Attributes["x"].Should().Be("code-a");
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnrelatedYBeforeLonLat_PairsLonWithLatAndPreservesY()
    {
        var csv = """
            id,y,lon,lat
            1,99,-157.8,21.3
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        var feature = features.Should().ContainSingle().Subject;
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-157.8, 1e-6);
        point.Y.Should().BeApproximately(21.3, 1e-6);
        feature.Attributes["y"].Should().Be("99");
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(2248, 1420000d, 590000d)]
    [InlineData(4269, -76.61, 39.29)]
    [InlineData(6318, -76.61, 39.29)]
    [InlineData(null, -76.61, 39.29)]
    public async Task ReadStreamingAsync_TwoCompletePairs_ReadsThePairThatMatchesTheSourceCrs(int? sourceSrid, double x, double y)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "X,Y,NAME,LATITUDE,LONGITUDE\n1420000,590000,A,39.29,-76.61"));
        var options = sourceSrid is { } srid ? new CsvImportOptions { CoordinateColumnSrid = srid } : new CsvImportOptions();

        var features = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(
            stream, delimiterOverride: null, diagnostics: null, options, CancellationToken.None))
        {
            features.Add(feature);
        }

        var point = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(x, 1e-6);
        point.Y.Should().BeApproximately(y, 1e-6);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("id,x,lat")]
    [InlineData("id,lon,y")]
    public async Task ReadStreamingAsync_OnlyAMixedPair_StillReadsPoints(string header)
    {
        var (features, _) = await ReadAllAsync($"{header}\n1,-157.8,21.3");

        var point = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-157.8, 1e-6);
        point.Y.Should().BeApproximately(21.3, 1e-6);
    }
}
