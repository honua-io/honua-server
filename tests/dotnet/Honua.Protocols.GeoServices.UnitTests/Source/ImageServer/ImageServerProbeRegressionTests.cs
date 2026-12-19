// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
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
    public void EsriPolygonReader_OverflowCoordinate_ReturnsValidationErrorInsteadOfThrowing()
    {
        using var document = JsonDocument.Parse("""{"rings":[[[1e309,0],[1,0],[1,1],[1e309,0]]]}""");

        var parsed = ImageServerEsriPolygonReader.TryRead(
            document.RootElement, "AOI", out _, out var error);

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

    [UnitTest]
    public async Task MeasureHandler_OverflowPolygonCoordinate_ReturnsBadRequestInsteadOf500()
    {
        var store = Substitute.For<IRasterStore>();
        store.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns(CreateRaster(1, "dem"));
        var handler = new ImageServerMeasureHandler(store, NullLogger<ImageServerMeasureHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = "esriMensurationAreaAndPerimeter",
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = """{"rings":[[[1e309,0],[1,0],[1,1],[1e309,0]]]}""",
        };

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/measure", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(ImageServerTestFixtures.BuildGraphWithLayer(1));
            services.AddSingleton(maskSource);
        });

        var result = await handler.MeasureAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var payload = await JsonDocument.ParseAsync(context.Response.Body);
        var error = payload.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
        error.GetProperty("details").EnumerateArray().Select(static d => d.GetString())
            .Should().Contain(static detail => detail != null && detail.Contains("finite", StringComparison.OrdinalIgnoreCase));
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
