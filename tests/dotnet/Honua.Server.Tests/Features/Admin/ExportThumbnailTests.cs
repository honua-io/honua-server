// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportThumbnailTests
{
    private static readonly double[] Bounds = [-157.9, 21.3, -157.8, 21.4];

    [UnitTheory]
    [InlineData(null, "#CAD9E9")] // the default fill, 25% #2D69A5 over white
    [InlineData("{\"version\":8,\"layers\":[{\"id\":\"f\",\"type\":\"fill\",\"paint\":{\"fill-color\":\"#FF0000\",\"fill-opacity\":1}}]}", "#FF0000")]
    public void Render_PolygonOverItsExtent_DrawsTheLayerStyleAtTheCentre(string? style, string expectedHex)
    {
        var png = ExportThumbnail.Render(new ExportThumbnailSource([Square()], Bounds, MetadataV2GeometryType.Polygon), style);

        using var bitmap = SKBitmap.Decode(png);
        bitmap.Width.Should().Be(ExportThumbnail.Size);
        bitmap.Height.Should().Be(ExportThumbnail.Size);
        var centre = bitmap.GetPixel(ExportThumbnail.Size / 2, ExportThumbnail.Size / 2);
        centre.Should().NotBe(SKColors.White, "the polygon covers the centre of its own extent");
        var expected = SKColor.Parse(expectedHex);
        Math.Abs(centre.Red - expected.Red).Should().BeLessThan(0x80);
        Math.Abs(centre.Green - expected.Green).Should().BeLessThan(0x80);
        Math.Abs(centre.Blue - expected.Blue).Should().BeLessThan(0x80);
        bitmap.GetPixel(2, 2).Should().Be(SKColors.White, "the padding around the extent stays empty");
    }

    [UnitTest]
    public void SquareMercatorExtent_SinglePoint_KeepsAMinimumSpan()
    {
        var extent = ExportThumbnail.SquareMercatorExtent([-157.85, 21.35, -157.85, 21.35]);

        (extent.MaxX - extent.MinX).Should().BeApproximately(1000, 0.001);
        (extent.MaxY - extent.MinY).Should().BeApproximately(1000, 0.001);
    }

    [UnitTest]
    public void Sample_LargeCapture_KeepsTheCapAndSpansTheWholeList()
    {
        var features = Enumerable.Range(0, ExportThumbnail.MaxFeatures * 3)
            .Select(id => Square() with { Id = id }).ToArray();

        var sample = ExportThumbnail.Sample(features);

        sample.Should().HaveCount(ExportThumbnail.MaxFeatures);
        sample[0].Id.Should().Be(0);
        sample[^1].Id.Should().BeGreaterThan(features.Length - 4);
    }

    [UnitTest]
    public async Task CaptureTally_PointsSharingOneLatitude_ReturnsValidDegenerateExtent()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var wkb = new WKBWriter();
        Feature[] points =
        [
            new() { Id = 1, Geometry = wkb.Write(factory.CreatePoint(new Coordinate(-157.9, 21.3))), Attributes = ImmutableDictionary<string, object?>.Empty },
            new() { Id = 2, Geometry = wkb.Write(factory.CreatePoint(new Coordinate(-157.8, 21.3))), Attributes = ImmutableDictionary<string, object?>.Empty }
        ];
        var fields = new ExportFields
        {
            Declared = [],
            Hidden = [],
            TileFields = ["objectid"],
            ParquetFields = ["objectid"],
            ObjectIdField = "objectid",
            IdentityField = "objectid",
            Stable = false
        };
        var tally = new ExportCaptureTally(fields, points.Length);

        var observed = 0;
        await foreach (var _ in tally.ObserveAsync(ToAsync(points), CancellationToken.None))
        {
            observed++;
        }

        observed.Should().Be(2);

        var (bounds, geometryTypes) = tally.Extent();
        bounds.Should().Equal([-157.9, 21.3, -157.8, 21.3]);
        geometryTypes.Should().Equal(["Point"]);
    }

    [UnitTest]
    public async Task CaptureTally_ExactDecimal_IsANumberOnlyForTheThumbnail()
    {
        var fields = new ExportFields
        {
            Declared = [],
            ExactDecimals = ["zone"],
            Hidden = [],
            TileFields = ["zone"],
            ParquetFields = ["zone"],
            ObjectIdField = "zone",
            IdentityField = "zone",
            Stable = false
        };
        var stored = Square() with { Attributes = ImmutableDictionary<string, object?>.Empty.Add("zone", "12.00") };
        var tally = new ExportCaptureTally(fields, 1);

        await foreach (var captured in tally.ObserveAsync(ToAsync([stored]), CancellationToken.None))
        {
            captured.Attributes["zone"].Should().Be("12.00");
        }

        tally.ThumbnailFeatures.Should().ContainSingle().Which.Attributes["zone"].Should().Be(12.00m);
    }

    private static async IAsyncEnumerable<Feature> ToAsync(IEnumerable<Feature> features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }

    private static Feature Square()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon([
            new Coordinate(-157.9, 21.3), new Coordinate(-157.8, 21.3), new Coordinate(-157.8, 21.4),
            new Coordinate(-157.9, 21.4), new Coordinate(-157.9, 21.3)]);
        return new Feature { Id = 1, Geometry = new WKBWriter().Write(polygon), Attributes = ImmutableDictionary<string, object?>.Empty };
    }
}
