// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Services;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerSoapRouteBindingTests
{
    private const int StorageLayerId = 7;

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("""<GetFields xmlns="http://www.esri.com/schemas/ArcGIS/10.8" />""")]
    [InlineData("""<GetCatalogItems xmlns="http://www.esri.com/schemas/ArcGIS/10.8"><QueryFilter><WhereClause>1=1</WhereClause></QueryFilter></GetCatalogItems>""")]
    public async Task SoapOperation_SecondaryPublicationWithStricterMasks_AppliesSecondaryMasks(string operationXml)
    {
        var (graph, maskSource, rasterStore, resolver) = CreateSharedStorageLayerFixture();
        var context = CreateSoapContext(operationXml, graph, maskSource, rasterStore, resolver);

        var result = await ImageServerSoapEndpoints.HandlePostSoapImageServer(
            "svc-b", context, resolver, rasterStore, exportHandler: null!, NullLogger<ImageServerSoapLog>.Instance);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        var document = await XDocument.LoadAsync(context.Response.Body, LoadOptions.None, CancellationToken.None);
        var fieldNames = document.Descendants()
            .Where(element => element.Name.LocalName == "Name")
            .Select(element => element.Value)
            .ToArray();
        fieldNames.Should().Contain("OBJECTID");
        fieldNames.Should().NotContain("Name");
    }

    private static (
        TestMetadataV2GraphProvider Graph,
        IFieldMaskSource MaskSource,
        IRasterStore RasterStore,
        IImageServerLayerResolver Resolver)
        CreateSharedStorageLayerFixture()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-a", "layer-a", MetadataV2ObjectType.RasterDataset)
            .AddResource("res-b", "layer-b", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-a", "res-a", "test.rasters", storageLayerId: StorageLayerId)
            .AddStorageBinding("binding-b", "res-b", "test.rasters", storageLayerId: StorageLayerId)
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.ImageServer])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "pub-a",
                "svc-a",
                "res-a",
                storageBindingId: "binding-a",
                layerIndex: 0,
                isPrimary: true,
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .AddPublication(
                "pub-b",
                "svc-b",
                "res-b",
                storageBindingId: "binding-b",
                layerIndex: 0,
                isPrimary: false,
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var resource = callInfo.Arg<MetadataV2Object>();
                return resource.Metadata.Id == "res-b"
                    ? ImmutableArray.Create("Name")
                    : ImmutableArray<string>.Empty;
            });

        var raster = ImageServerTestFixtures.CreateWorldRgbRasterInfo();
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([raster]);
        rasterStore.QueryRastersAsync(StorageLayerId, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([raster]);
        rasterStore.QueryCatalogAsync(StorageLayerId, Arg.Any<RasterCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterCatalogPage
            {
                Rasters = [raster],
                TotalCount = 1,
                RowsScanned = 1,
                RowsReturned = 1
            });
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>());

        var resolution = new ImageServerLayerResolution(StorageLayerId, "pub-b", 0, null) { ServiceId = "svc-b" };
        var resolver = Substitute.For<IImageServerLayerResolver>();
        resolver.ResolveFirstAccessibleLayerAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(resolution);
        resolver.ValidatePublicationAsync(default!, default!, default, default, default!, default, default)
            .ReturnsForAnyArgs(resolution);

        return (graph, maskSource, rasterStore, resolver);
    }

    private static DefaultHttpContext CreateSoapContext(
        string operationXml,
        TestMetadataV2GraphProvider graph,
        IFieldMaskSource maskSource,
        IRasterStore rasterStore,
        IImageServerLayerResolver resolver)
    {
        var catalogReader = new ImageServerCatalogReader(
            rasterStore,
            new ImageServerCatalogFilterEvaluator(),
            transformService: null);
        var catalogHandler = new ImageServerCatalogQueryHandler(
            graph,
            catalogReader,
            maskSource,
            NullLogger<ImageServerCatalogQueryHandler>.Instance);

        var context = ImageServerTestFixtures.CreateContext("/services/svc-b/ImageServer", services =>
        {
            services.AddSingleton<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>(graph);
            services.AddSingleton(maskSource);
            services.AddSingleton(rasterStore);
            services.AddSingleton(resolver);
            services.AddSingleton(catalogHandler);
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        context.Request.ContentType = "text/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"""
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
              <soap:Body>{operationXml}</soap:Body>
            </soap:Envelope>
            """));
        return context;
    }
}
