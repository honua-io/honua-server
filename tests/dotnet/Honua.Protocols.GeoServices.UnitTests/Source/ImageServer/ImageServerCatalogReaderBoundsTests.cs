// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source.ImageServer;

public sealed class ImageServerCatalogReaderBoundsTests
{
    [UnitTest]
    public async Task ReadAsync_WithWhereClauseOverScanLimit_ReadsBoundedRowsAndRefusesPartialAnswer()
    {
        RasterCatalogQuery? captured = null;
        var store = Substitute.For<IRasterStore>();
        store.QueryCatalogAsync(1, Arg.Any<RasterCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<RasterCatalogQuery>();
                return new RasterCatalogPage
                {
                    Rasters = [CreateRaster(1, "tile-a"), CreateRaster(2, "tile-b")],
                    TotalCount = 50,
                    RowsScanned = 2
                };
            });
        store.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>());

        var reader = new ImageServerCatalogReader(store, new ImageServerCatalogFilterEvaluator());
        var read = () => reader.ReadAsync(
            1,
            new ImageServerCatalogQuery
            {
                Where = "Name = 'tile-a'",
                Limit = 10,
                MaxScanLimit = 2
            },
            CancellationToken.None);

        await read.Should().ThrowAsync<ImageServerCatalogScanLimitException>();
        captured.Should().NotBeNull();
        captured!.Limit.Should().Be(2, "where clauses must never remove the provider LIMIT and read the full catalog");
        captured.IncludeTotalCount.Should().BeTrue();
    }

    [UnitTest]
    public async Task ReadAsync_WithOrderByFields_EnforcesBoundedProviderLimit()
    {
        RasterCatalogQuery? captured = null;
        var store = Substitute.For<IRasterStore>();
        store.QueryCatalogAsync(1, Arg.Any<RasterCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<RasterCatalogQuery>();
                return new RasterCatalogPage
                {
                    Rasters = [CreateRaster(2, "b"), CreateRaster(1, "a")],
                    TotalCount = 2,
                    RowsScanned = 2
                };
            });
        store.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>());

        var reader = new ImageServerCatalogReader(store, new ImageServerCatalogFilterEvaluator());
        var page = await reader.ReadAsync(
            1,
            new ImageServerCatalogQuery
            {
                OrderBy = [new ImageServerCatalogOrderBy("Name", Descending: false)],
                Limit = 10,
                MaxScanLimit = 250
            },
            CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Limit.Should().Be(250, "orderByFields must never remove the provider LIMIT");
        page.Items.Select(static i => i.Name).Should().Equal("a", "b");
        page.ExceededTransferLimit.Should().BeFalse();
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
