// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Protocol(TestProtocols.Wmts10)]
public sealed class WmtsCogTileOutageTests
{
    private const int StorageLayerId = 10;
    private const string PublicationId = "pub-cog";

    [UnitTest]
    [Operation(Operations.Wmts)]
    public async Task RenderRasterTileAsync_CogStorageOutage_ReturnsUncached503ExceptionReport()
    {
        var resolver = Substitute.For<ICogTileResolver>();
        resolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(null, false) { ReadFailed = true });
        var context = CreateContext(resolver);

        var result = await OgcClassicRasterSupport.RenderRasterTileAsync(context, CreateRequest(), CancellationToken.None);

        result.Error.Should().NotBeNull("a storage outage must not return a transparent tile");
        await result.Error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("could not be read");
    }

    [UnitTest]
    [Operation(Operations.Wmts)]
    public async Task RenderRasterTileAsync_FirstCogFailsSecondAnswers_ReturnsTileBytes()
    {
        byte[] tileBytes = [1, 2, 3, 4];
        var resolver = Substitute.For<ICogTileResolver>();
        resolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(
                new RasterResult { Data = tileBytes, ContentType = "image/png", Width = 256, Height = 256 },
                false)
            {
                ReadFailed = true,
            });
        var context = CreateContext(resolver);

        var result = await OgcClassicRasterSupport.RenderRasterTileAsync(context, CreateRequest(), CancellationToken.None);

        result.Error.Should().BeNull();
        result.ImageBytes.Should().Equal(tileBytes);
    }

    private static OgcClassicRasterSupport.RasterTileRequest CreateRequest() => new()
    {
        StorageLayerId = StorageLayerId,
        PublicationId = PublicationId,
        Snapshot = CreateSnapshot(),
        TileMatrix = 0,
        TileRow = 0,
        TileCol = 0,
        BuiltInGrid = TileGridKind.WebMercatorQuad,
    };

    private static DefaultHttpContext CreateContext(ICogTileResolver resolver)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(resolver)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/rest/services/svc-cog/MapServer/WMTS";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static MetadataV2GraphSnapshot CreateSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Services = [CreateService()],
            Resources = [CreateResource()],
            StorageBindings = [CreateBinding()],
            Publications = [CreatePublication()],
        };
        return new MetadataV2GraphSnapshot(graph, "\"wmts-cog-outage\"", DateTimeOffset.UtcNow);
    }

    private static MetadataV2Service CreateService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "svc-cog", Name = "svc-cog" },
        Protocols = [ServiceProtocols.ImageServer],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Object CreateResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-cog", Name = "res-cog" },
        Type = MetadataV2ObjectType.RasterDataset,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        StorageBindingIds = ["bind-cog"],
        PrimaryStorageBindingId = "bind-cog",
    };

    private static MetadataV2StorageBinding CreateBinding() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "bind-cog", Name = "bind-cog" },
        ObjectId = "res-cog",
        StorageType = MetadataV2StorageType.RelationalTable,
        Locator = "bind-cog",
        StorageLayerId = StorageLayerId,
    };

    private static MetadataV2Layer CreatePublication() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = PublicationId, Name = PublicationId },
        ServiceId = "svc-cog",
        ObjectId = "res-cog",
        StorageBindingId = "bind-cog",
        LayerTypeValue = MetadataV2LayerType.WmtsLayer,
        IsPrimary = true,
        LayerIndex = 0,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };
}
