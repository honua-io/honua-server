// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportZoomDefaultsTests
{
    private static readonly double[] MauiParcels = [-156.70, 20.57, -155.97, 21.03];

    [UnitTest]
    public void Choose_CountyExtent_ReturnsARangeThatOverviewsTheLayerAndFitsMaxTiles()
    {
        var inputs = new ExportZoomInputs { Bounds = MauiParcels, MaxTiles = 5_000, Zooms = new ExportZoomBounds(0, 24) };

        var range = ExportZoomDefaults.Choose(inputs);

        range.MaxZoom.Should().BeGreaterThan(range.MinZoom, "one zoom level drops every feature smaller than half a tile unit");
        ExportZoomDefaults.TileCount(MauiParcels, range.MinZoom).Should().BeLessThanOrEqualTo(4);
        Enumerable.Range(range.MinZoom, range.MaxZoom - range.MinZoom + 1)
            .Sum(zoom => ExportZoomDefaults.TileCount(MauiParcels, zoom)).Should().BeLessThanOrEqualTo(5_000);
        range.MaxZoom.Should().BeGreaterThanOrEqualTo(12, "a county fits a street-level pyramid in 5,000 tiles");
    }

    [UnitTest]
    public void Choose_WorldExtent_StartsAtZoomZeroAndNeverReturnsASingleLevel()
    {
        double[] world = [-180, -85, 180, 85];

        var range = ExportZoomDefaults.Choose(new ExportZoomInputs { Bounds = world, MaxTiles = 1, Zooms = new ExportZoomBounds(0, 24) });

        range.MinZoom.Should().Be(1, "zoom 1 still shows the whole world in four tiles");
        range.MaxZoom.Should().Be(2);
    }

    [UnitTest]
    public void Complete_ExplicitMinZoomOnly_KeepsItAndChoosesADeeperMaxZoom()
    {
        var inputs = new ExportZoomInputs { Bounds = MauiParcels, MaxTiles = 5_000, Zooms = new ExportZoomBounds(0, 24) };

        var (minZoom, maxZoom) = ExportZoomDefaults.Complete(3, null, inputs);

        minZoom.Should().Be(3);
        maxZoom.Should().Be(ExportZoomDefaults.Choose(inputs).MaxZoom);
    }
}
