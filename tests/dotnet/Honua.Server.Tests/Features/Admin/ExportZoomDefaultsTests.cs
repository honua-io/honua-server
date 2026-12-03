// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportZoomDefaultsTests
{
    private static readonly double[] MauiParcels = [-156.70, 20.57, -155.97, 21.03];
    private static readonly double[] World = [-180, -85, 180, 85];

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
    public void Choose_WorldExtent_OverviewsAtZoomOneAndFillsTheBudget()
    {
        var range = ExportZoomDefaults.Choose(new ExportZoomInputs { Bounds = World, MaxTiles = 500, Zooms = new ExportZoomBounds(0, 24) });

        range.MinZoom.Should().Be(1, "zoom 1 still shows the whole world in four tiles");
        range.MaxZoom.Should().Be(4, "zooms 1 to 4 hold 340 tiles and zoom 5 would pass 500");
    }

    [UnitTest]
    public void Choose_BudgetHoldsOnlyOneOverviewLevel_StepsUpAZoomToKeepTwoLevels()
    {
        var range = ExportZoomDefaults.Choose(new ExportZoomInputs { Bounds = World, MaxTiles = 5, Zooms = new ExportZoomBounds(0, 24) });

        range.Should().Be(new ExportZoomRange(0, 1), "zooms 0 and 1 hold five tiles");
    }

    [UnitTest]
    public void Choose_BudgetSmallerThanTwoLevels_StaysWithinTheBudget()
    {
        var range = ExportZoomDefaults.Choose(new ExportZoomInputs { Bounds = World, MaxTiles = 1, Zooms = new ExportZoomBounds(0, 24) });

        range.Should().Be(new ExportZoomRange(0, 0), "a range past the tile budget would fail the export");
    }

    [UnitTest]
    public void Complete_ExplicitMinZoomOnly_FitsTheBudgetFromThatMinimum()
    {
        var inputs = new ExportZoomInputs { Bounds = World, MaxTiles = 84, Zooms = new ExportZoomBounds(0, 24) };

        var (minZoom, maxZoom) = ExportZoomDefaults.Complete(0, null, inputs);

        minZoom.Should().Be(0);
        maxZoom.Should().Be(2, "zooms 0 to 2 hold 21 tiles and adding zoom 3 would pass 84");
    }

    [UnitTest]
    public void Complete_ExplicitMinZoomOnly_KeepsItAndChoosesADeeperMaxZoom()
    {
        var inputs = new ExportZoomInputs { Bounds = MauiParcels, MaxTiles = 5_000, Zooms = new ExportZoomBounds(0, 24) };

        var (minZoom, maxZoom) = ExportZoomDefaults.Complete(3, null, inputs);

        minZoom.Should().Be(3);
        maxZoom.Should().BeGreaterThan(3);
        Enumerable.Range(3, maxZoom!.Value - 2)
            .Sum(zoom => ExportZoomDefaults.TileCount(MauiParcels, zoom)).Should().BeLessThanOrEqualTo(5_000);
    }
}
