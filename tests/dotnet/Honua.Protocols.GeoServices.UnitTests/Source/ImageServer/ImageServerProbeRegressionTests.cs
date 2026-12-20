// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source.ImageServer;

public sealed class ImageServerProbeRegressionTests
{
    [UnitTest]
    public async Task ReadAsync_InMemoryPageWithMaxIntOffset_DoesNotOverflowExceededTransferLimit()
    {
        var store = CreateCatalogStore([CreateRaster(1, "tile-a"), CreateRaster(2, "tile-b")], totalCount: 2);
        var reader = new ImageServerCatalogReader(store, new ImageServerCatalogFilterEvaluator());

        var page = await reader.ReadAsync(
            1,
            new ImageServerCatalogQuery { Where = "1=1", Offset = int.MaxValue, Limit = 10, MaxScanLimit = 100 },
            CancellationToken.None);

        page.Items.Should().BeEmpty();
        page.ExceededTransferLimit.Should().BeFalse();
    }

    [UnitTest]
    public async Task ReadAsync_PushdownPageWithMaxIntOffset_DoesNotOverflowExceededTransferLimit()
    {
        var store = CreateCatalogStore([CreateRaster(1, "tile-a")], totalCount: 1);
        var reader = new ImageServerCatalogReader(store, new ImageServerCatalogFilterEvaluator());

        var page = await reader.ReadAsync(
            1,
            new ImageServerCatalogQuery { Offset = int.MaxValue, Limit = 10, MaxScanLimit = 100 },
            CancellationToken.None);

        page.ExceededTransferLimit.Should().BeFalse();
    }

    [UnitTest]
    public void PolygonReader_OverflowCoordinate_ReturnsValidationErrorInsteadOfThrowing()
    {
        var parsed = ImageServerVolumeGeometries.TryParse(
            """[{"rings":[[[1e309,0],[1,0],[1,1],[1e309,0]]]}]""",
            "esriGeometryPolygon",
            4326,
            out _,
            out var error);

        parsed.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void GeometryHelpers_TryGetEnvelope_OverflowPolygonCoordinate_ReturnsFalse()
    {
        var parsed = ImageServerGeometryHelpers.TryGetEnvelope(
            """{"rings":[[[1e309,0],[1,0],[1,1],[1e309,0]]]}""",
            out _,
            out var error);

        parsed.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void GeometryHelpers_TryGetSamplePoints_OverflowPolygonCoordinate_ReturnsFalse()
    {
        var parsed = ImageServerGeometryHelpers.TryGetSamplePoints(
            """{"rings":[[[1e309,0],[1,0],[1,1],[1e309,0]]]}""",
            out _,
            out var error);

        parsed.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    private static IRasterStore CreateCatalogStore(RasterInfo[] rasters, long totalCount)
    {
        var store = Substitute.For<IRasterStore>();
        store.QueryCatalogAsync(1, Arg.Any<RasterCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterCatalogPage
            {
                Rasters = rasters,
                TotalCount = totalCount,
                RowsScanned = rasters.Length
            });
        store.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>());
        return store;
    }

    private static RasterInfo CreateRaster(long id, string name) => new()
    {
        Id = id,
        LayerId = 1,
        Name = name,
        Width = 256,
        Height = 256,
        BandCount = 3,
        PixelType = "U8",
        Srid = 4326,
        Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 10, YMax = 10, Srid = 4326 },
        CreatedAt = DateTime.UnixEpoch
    };
}
