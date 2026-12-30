// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.Soap;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerMixedProjectionCogExtentTests
{
    private const int LayerId = 1;

    private static readonly RasterExtent UtmWestExtent = new()
    {
        XMin = 540_000,
        YMin = 4_170_000,
        XMax = 560_000,
        YMax = 4_190_000,
        Srid = 32610,
    };

    private static readonly RasterExtent UtmWestInMercator = new()
    {
        XMin = -13_640_000,
        YMin = 4_530_000,
        XMax = -13_615_000,
        YMax = 4_560_000,
        Srid = 3857,
    };

    private static readonly RasterExtent EastMercatorExtent = new()
    {
        XMin = -8_250_000,
        YMin = 4_960_000,
        XMax = -8_220_000,
        YMax = 4_990_000,
        Srid = 3857,
    };

    private static readonly RasterExtent WestWgs84Extent = new()
    {
        XMin = -122.5,
        YMin = 37.6,
        XMax = -122.3,
        YMax = 37.8,
        Srid = 4326,
    };

    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ICogStore _cogStore = Substitute.For<ICogStore>();
    private readonly TestMetadataV2GraphProvider _graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
    private readonly ImageServerMetadataHandler _handler;

    public ImageServerMixedProjectionCogExtentTests()
    {
        _rasterStore.ListRastersAsync(LayerId, Arg.Any<CancellationToken>()).Returns(Array.Empty<RasterInfo>());
        var multidimensional = Substitute.For<IImageServerMultidimensionalInfoBuilder>();
        multidimensional.BuildAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((ImageServerMultidimensionalInfo?)null);
        _handler = new ImageServerMetadataHandler(
            _graph, _rasterStore, multidimensional, NullLogger<ImageServerMetadataHandler>.Instance);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_MixedProjectionCogs_CoversBothNewestAndOlderProjections()
    {
        var newestUtm = Registration(id: 2, srid: 32610, UtmWestExtent);
        var olderMercator = Registration(id: 1, srid: 3857, EastMercatorExtent);
        _cogStore.ListByLayerAsync(LayerId, Arg.Any<CancellationToken>()).Returns([newestUtm, olderMercator]);

        var footprint = Substitute.For<ICogFootprintTransformer>();
        footprint.TransformFootprintAsync(
                Arg.Is<RasterExtent>(e => e.Srid == 32610),
                3857,
                Arg.Any<CancellationToken>())
            .Returns(UtmWestInMercator);

        var result = await _handler.GetServiceInfoAsync(
            CreateContext(services => services.AddSingleton(footprint)), LayerId);

        var info = result.Should().BeOfType<JsonHttpResult<ImageServerServiceInfo>>().Which.Value!;
        info.SpatialReference.Wkid.Should().Be(3857);
        info.Extent.XMin.Should().Be(UtmWestInMercator.XMin);
        info.Extent.YMin.Should().Be(UtmWestInMercator.YMin);
        info.Extent.XMax.Should().Be(EastMercatorExtent.XMax);
        info.Extent.YMax.Should().Be(EastMercatorExtent.YMax);
        info.FullExtent!.XMin.Should().Be(UtmWestInMercator.XMin);
        info.FullExtent.XMax.Should().Be(EastMercatorExtent.XMax);
        info.PixelSizeX.Should().BeGreaterThan(0);
        info.PixelSizeY.Should().BeGreaterThan(0);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task SoapGetServiceInfo_MixedProjectionCogs_CoversAllScannedProjections()
    {
        var newestWgs84 = Registration(id: 2, srid: 4326, WestWgs84Extent);
        var olderMercator = Registration(id: 1, srid: 3857, EastMercatorExtent);
        _cogStore.ListByLayerAsync(LayerId, Arg.Any<CancellationToken>()).Returns([newestWgs84, olderMercator]);

        var context = CreateSoapContext();
        var resolver = new MetadataV2ImageServerLayerResolver(new ResourceValidator(_graph), _graph, _rasterStore);
        var result = await ImageServerSoapEndpoints.HandlePostSoapImageServer(
            "image-svc-1", context, resolver, _rasterStore, exportHandler: null!, NullLogger<ImageServerSoapLog>.Instance);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        var doc = await XDocument.LoadAsync(context.Response.Body, LoadOptions.None, CancellationToken.None);
        var extent = doc.Descendants().First(e => e.Name.LocalName == "Extent");
        var xMin = double.Parse(extent.Elements().First(e => e.Name.LocalName == "XMin").Value, CultureInfo.InvariantCulture);
        var xMax = double.Parse(extent.Elements().First(e => e.Name.LocalName == "XMax").Value, CultureInfo.InvariantCulture);
        var eastLon = WebMercatorMath.WebMercatorToLonLat(EastMercatorExtent.XMax, EastMercatorExtent.YMax).Lon;

        xMin.Should().BeApproximately(WestWgs84Extent.XMin, 1e-6);
        xMax.Should().BeGreaterThanOrEqualTo(eastLon - 1e-4);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_SameProjectionCogs_PreservesNativeExtentWithoutTransforming()
    {
        var westMercator = Registration(id: 2, srid: 3857, UtmWestInMercator);
        var eastMercator = Registration(id: 1, srid: 3857, EastMercatorExtent);
        _cogStore.ListByLayerAsync(LayerId, Arg.Any<CancellationToken>()).Returns([westMercator, eastMercator]);

        var transformService = Substitute.For<ICoordinateTransformService>();
        var result = await _handler.GetServiceInfoAsync(
            CreateContext(services => services.AddSingleton(transformService)), LayerId);

        var info = result.Should().BeOfType<JsonHttpResult<ImageServerServiceInfo>>().Which.Value!;
        info.SpatialReference.Wkid.Should().Be(3857);
        info.Extent.XMin.Should().Be(UtmWestInMercator.XMin);
        info.Extent.YMin.Should().Be(UtmWestInMercator.YMin);
        info.Extent.XMax.Should().Be(EastMercatorExtent.XMax);
        info.Extent.YMax.Should().Be(EastMercatorExtent.YMax);
        await transformService.DidNotReceiveWithAnyArgs()
            .TransformExtentAsync(default, default, default, default, default, default, default);
    }

    private static CogRegistration Registration(long id, int srid, RasterExtent extent) => new()
    {
        Id = id,
        LayerId = LayerId,
        Name = $"cog-{id}",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "fixtures",
        ObjectKey = $"cog/{id}.tif",
        Metadata = new CogMetadata(
            512, 512, 3, "uint8", srid, "DEFLATE", 256, 256, [], extent, NoData: "0"),
        CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(id),
    };

    private DefaultHttpContext CreateContext(Action<IServiceCollection>? configure = null)
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer", services =>
        {
            var masks = Substitute.For<IFieldMaskSource>();
            masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
                .Returns(ImmutableArray<string>.Empty);
            services.AddLogging();
            services.AddOptions();
            services.AddValidationServices();
            services.AddSingleton(masks);
            services.AddSingleton<IMetadataV2GraphProvider>(_graph);
            services.AddSingleton(_rasterStore);
            services.AddSingleton(_cogStore);
            services.Configure<ImageServerTileMetadataOptions>(_ => { });
            configure?.Invoke(services);
        });

    private DefaultHttpContext CreateSoapContext()
    {
        var context = CreateContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        context.Request.Path = "/services/image-svc-1/ImageServer";
        context.Request.ContentType = "text/xml";
        var soap = $"""
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
              <soap:Body><GetServiceInfo xmlns="{GeoServicesSoapNamespaces.Current}" /></soap:Body>
            </soap:Envelope>
            """;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(soap));
        return context;
    }
}
