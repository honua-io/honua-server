// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wcs20;

public sealed class Wcs20ScalingAndSubsetTests
{
    private static readonly CrsDefinition Crs84 = new("CRS:84", 4326, AxisOrder.EastNorth, true);

    [UnitTest]
    public void ScaleFactor_FollowsOgc12039MultiplicativeSemantics()
    {
        Wcs20Handler.TryResolveScaling(Query("SCALEFACTOR", "0.5"), 64, 32, out var downW, out var downH, out _).Should().BeTrue();
        downW.Should().Be(32);
        downH.Should().Be(16);

        Wcs20Handler.TryResolveScaling(Query("SCALEFACTOR", "2"), 64, 32, out var upW, out var upH, out _).Should().BeTrue();
        upW.Should().Be(128);
        upH.Should().Be(64);
    }

    [UnitTest]
    public void ScaleAxes_FollowsOgc12039PerAxisMultiplicativeSemantics()
    {
        var query = Query("SCALEAXES", "x(0.5),y(2)");

        Wcs20Handler.TryResolveScaling(query, 64, 64, out var width, out var height, out _).Should().BeTrue();

        width.Should().Be(32);
        height.Should().Be(128);
    }

    [UnitTest]
    public void ScaleExtent_WithEqualBounds_SelectsOneCell()
    {
        var query = Query("SCALEEXTENT", "x(5,5),y(0,9)");

        Wcs20Handler.TryResolveScaling(query, 64, 64, out var width, out var height, out _).Should().BeTrue();

        width.Should().Be(1);
        height.Should().Be(10);
    }

    [UnitTest]
    public void ScaleExtent_WithHighBelowLow_IsInvalidExtent()
    {
        var query = Query("SCALEEXTENT", "x(6,5),y(0,9)");

        Wcs20Handler.TryResolveScaling(query, 64, 64, out _, out _, out var error).Should().BeFalse();

        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidExtent);
    }

    [UnitTest]
    public void Subset_WithStarLimits_ExtendsToTheCoverageEdge()
    {
        var subsets = new StringValues(["Long(*,-122.4)", "Lat(37.75,*)"]);

        Wcs20Handler.TryParseSubsetEnvelope(subsets, CreateRaster(), Crs84, out var envelope, out _).Should().BeTrue();

        envelope.MinX.Should().BeApproximately(-122.5, 1e-9);
        envelope.MaxX.Should().BeApproximately(-122.4, 1e-9);
        envelope.MinY.Should().BeApproximately(37.75, 1e-9);
        envelope.MaxY.Should().BeApproximately(37.84, 1e-9);
    }

    [UnitTheory]
    [InlineData("Long(NaN,*)")]
    [InlineData("Long(*)")]
    [InlineData("Long(-122.4,-Infinity)")]
    public void Subset_WithInvalidLimit_IsInvalidSubsetting(string subset)
    {
        var subsets = new StringValues([subset, "Lat(37.75,37.8)"]);

        Wcs20Handler.TryParseSubsetEnvelope(subsets, CreateRaster(), Crs84, out _, out var error).Should().BeFalse();

        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidSubsetting);
    }

    [UnitTest]
    public void Subset_WithRepeatedAxisAndMissingLimit_IsInvalidAxisLabel()
    {
        var subsets = new StringValues(["Long(-122.5,-122.4)", "Lon(,-122.4)"]);

        Wcs20Handler.TryParseSubsetEnvelope(subsets, CreateRaster(), Crs84, out _, out var error).Should().BeFalse();

        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
    }

    [UnitTest]
    public void Subset_WithStarLimitInNonNativeCrs_IsInvalidSubsetting()
    {
        var webMercator = new CrsDefinition("EPSG:3857", 3857, AxisOrder.EastNorth, false);
        var subsets = new StringValues(["E(*,-13620000)", "N(4540000,4550000)"]);

        Wcs20Handler.TryParseSubsetEnvelope(subsets, CreateRaster(), webMercator, out _, out var error).Should().BeFalse();

        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidSubsetting);
    }

    [UnitTest]
    public void SelectAdditionalDimensionAxes_NewestFirstListing_PrefersLowestRegistrationId()
    {
        var newest = NewZarrRegistration(id: 20, axisName: "pressure");
        var oldest = NewZarrRegistration(id: 10, axisName: "elevation");

        var axes = Wcs20Handler.SelectAdditionalDimensionAxes([newest, oldest]);

        axes.Should().ContainSingle(axis => axis.Name == "elevation");
    }

    [UnitTest]
    public void CoverageOutputLimitErrors_DistinguishPerAxisAndTotalPixelBudget()
    {
        var query = Query("SCALESIZE", "x(5000),y(4000)");

        var axisError = Wcs20Handler.CreateCoverageAxisTooLargeError(query);
        var pixelError = Wcs20Handler.CreateCoveragePixelBudgetExceededError(query);

        axisError.Locator.Should().Be(Wcs20Utilities.Parameters.ScaleSize);
        axisError.Detail.Should().Contain("per-axis limit");
        pixelError.Locator.Should().Be(Wcs20Utilities.Parameters.ScaleSize);
        pixelError.Detail.Should().Contain("total limit").And.NotContain("per-axis");
    }

    private static ZarrRegistration NewZarrRegistration(long id, string axisName)
        => new()
        {
            Id = id,
            LayerId = 42,
            Name = $"store-{id}",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "test-bucket",
            RootPath = $"store-{id}.zarr",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new ZarrStoreMetadata(
                ZarrFormat: ZarrFormatVersion.V2,
                Srid: 4326,
                Extent: new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
                Arrays: [],
                PrimaryVariable: "temperature",
                SpatialXDimension: "x",
                SpatialYDimension: "y",
                TemporalDimension: null,
                Axes: [new ZarrAxis(axisName, 3, [0, 1, 2], 0, 2)])
        };

    private static RasterInfo CreateRaster()
        => new()
        {
            Id = 1,
            LayerId = 0,
            Name = "star-limit-raster",
            Width = 64,
            Height = 64,
            BandCount = 1,
            Srid = 4326,
            PixelType = "32BF",
            Extent = new RasterExtent { XMin = -122.5, YMin = 37.7, XMax = -122.35, YMax = 37.84, Srid = 4326 }
        };

    private static QueryCollection Query(string key, string value)
        => new(new Dictionary<string, StringValues> { [key] = value });
}
