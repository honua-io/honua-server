// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
public sealed class WmsWmtsMixedProjectionCogExtentTests
{
    private const int StorageLayerId = 1;
    private const string ServiceName = "mixed-cog-svc";

    private static readonly RasterExtent UtmWestExtent = new()
    {
        XMin = 540_000,
        YMin = 4_170_000,
        XMax = 560_000,
        YMax = 4_190_000,
        Srid = 32610,
    };

    private static readonly (double MinLon, double MinLat, double MaxLon, double MaxLat) UtmWestWgs84 =
        (-122.55, 37.65, -122.30, 37.85);

    private static readonly RasterExtent EastMercatorExtent = new()
    {
        XMin = -8_250_000,
        YMin = 4_960_000,
        XMax = -8_220_000,
        YMax = 4_990_000,
        Srid = 3857,
    };

    private static readonly RasterExtent WestMercatorExtent = new()
    {
        XMin = -13_640_000,
        YMin = 4_530_000,
        XMax = -13_615_000,
        YMax = 4_560_000,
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

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task WmsGetCapabilities_MixedProjectionCogs_CoversBothNewestAndOlderProjections()
    {
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([Registration(id: 2, srid: 32610, UtmWestExtent), Registration(id: 1, srid: 3857, EastMercatorExtent)]);

        var transform = CreateUtmToWgs84Transform();
        await using var sp = BuildCapabilitiesServices(cogStore, transform);

        var (status, xml) = await ExecuteWmsCapabilitiesAsync(sp);

        status.Should().Be(StatusCodes.Status200OK);
        var (west, south, east, north) = ParseWmsGeographicBbox(xml);
        var (eastMinLon, _, eastMaxLon, eastMaxLat) = MercatorToWgs84(EastMercatorExtent);

        west.Should().BeApproximately(UtmWestWgs84.MinLon, 1e-4);
        south.Should().BeApproximately(UtmWestWgs84.MinLat, 1e-4);
        east.Should().BeGreaterThanOrEqualTo(eastMaxLon - 1e-4);
        north.Should().BeGreaterThanOrEqualTo(eastMaxLat - 1e-4);
        east.Should().BeGreaterThan(eastMinLon);
    }

    [UnitTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetCapabilities_MixedProjectionCogs_CoversBothNewestAndOlderProjections()
    {
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([Registration(id: 2, srid: 32610, UtmWestExtent), Registration(id: 1, srid: 3857, EastMercatorExtent)]);

        var transform = CreateUtmToWgs84Transform();
        await using var sp = BuildCapabilitiesServices(cogStore, transform);

        var (status, xml) = await ExecuteWmtsCapabilitiesAsync(sp);

        status.Should().Be(StatusCodes.Status200OK);
        var (west, south, east, north) = ParseWmtsWgs84Bbox(xml);
        var (_, _, eastMaxLon, eastMaxLat) = MercatorToWgs84(EastMercatorExtent);

        west.Should().BeApproximately(UtmWestWgs84.MinLon, 1e-4);
        south.Should().BeApproximately(UtmWestWgs84.MinLat, 1e-4);
        east.Should().BeGreaterThanOrEqualTo(eastMaxLon - 1e-4);
        north.Should().BeGreaterThanOrEqualTo(eastMaxLat - 1e-4);
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    public async Task TryResolveCogExtentAsync_Wgs84AndWebMercatorCogs_UnionsInMemoryWithoutExternalTransform()
    {
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([Registration(id: 2, srid: 4326, WestWgs84Extent), Registration(id: 1, srid: 3857, EastMercatorExtent)]);

        var services = new ServiceCollection().AddSingleton(cogStore).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var resolved = await OgcClassicRasterSupport.TryResolveCogExtentAsync(
            context, StorageLayerId, CancellationToken.None);

        resolved.Should().NotBeNull();
        var (_, _, eastMaxLon, eastMaxLat) = MercatorToWgs84(EastMercatorExtent);
        resolved!.Value.Srid.Should().Be(4326);
        resolved.Value.West.Should().BeApproximately(WestWgs84Extent.XMin, 1e-6);
        resolved.Value.South.Should().BeApproximately(WestWgs84Extent.YMin, 1e-6);
        resolved.Value.East.Should().BeGreaterThanOrEqualTo(eastMaxLon - 1e-4);
        resolved.Value.North.Should().BeGreaterThanOrEqualTo(eastMaxLat - 1e-4);
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task WmsAndWmtsGetCapabilities_SameProjectionCogs_AdvertiseFullNativeUnionWithoutExternalTransform()
    {
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([Registration(id: 2, srid: 3857, WestMercatorExtent), Registration(id: 1, srid: 3857, EastMercatorExtent)]);

        var transform = Substitute.For<ICoordinateTransformService>();
        await using var sp = BuildCapabilitiesServices(cogStore, transform);

        var (wmsStatus, wmsXml) = await ExecuteWmsCapabilitiesAsync(sp);
        var (wmtsStatus, wmtsXml) = await ExecuteWmtsCapabilitiesAsync(sp);

        wmsStatus.Should().Be(StatusCodes.Status200OK);
        wmtsStatus.Should().Be(StatusCodes.Status200OK);
        var (westLon, southLat, _, _) = MercatorToWgs84(WestMercatorExtent);
        var (_, _, eastLon, northLat) = MercatorToWgs84(EastMercatorExtent);

        var wmsBox = ParseWmsGeographicBbox(wmsXml);
        var wmtsBox = ParseWmtsWgs84Bbox(wmtsXml);
        wmsBox.West.Should().BeApproximately(westLon, 1e-4);
        wmsBox.South.Should().BeApproximately(southLat, 1e-4);
        wmsBox.East.Should().BeApproximately(eastLon, 1e-4);
        wmsBox.North.Should().BeApproximately(northLat, 1e-4);
        wmtsBox.West.Should().BeApproximately(westLon, 1e-4);
        wmtsBox.East.Should().BeApproximately(eastLon, 1e-4);
        await transform.DidNotReceiveWithAnyArgs()
            .TransformExtentAsync(default, default, default, default, default, default, default);
    }

    private static ICoordinateTransformService CreateUtmToWgs84Transform()
    {
        var transform = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012
        transform.TransformExtentAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(),
                32610, 4326, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<(double MinX, double MinY, double MaxX, double MaxY)?>(
                (UtmWestWgs84.MinLon, UtmWestWgs84.MinLat, UtmWestWgs84.MaxLon, UtmWestWgs84.MaxLat)));
#pragma warning restore CA2012
        return transform;
    }

    private static (double MinLon, double MinLat, double MaxLon, double MaxLat) MercatorToWgs84(RasterExtent extent)
    {
        var (minLon, minLat) = WebMercatorMath.WebMercatorToLonLat(extent.XMin, extent.YMin);
        var (maxLon, maxLat) = WebMercatorMath.WebMercatorToLonLat(extent.XMax, extent.YMax);
        return (minLon, minLat, maxLon, maxLat);
    }

    private static (double West, double South, double East, double North) ParseWmsGeographicBbox(string xml)
    {
        var doc = XDocument.Parse(xml);
        var box = doc.Descendants().Last(e => e.Name.LocalName == "EX_GeographicBoundingBox");
        return (
            double.Parse(box.Elements().First(e => e.Name.LocalName == "westBoundLongitude").Value, CultureInfo.InvariantCulture),
            double.Parse(box.Elements().First(e => e.Name.LocalName == "southBoundLatitude").Value, CultureInfo.InvariantCulture),
            double.Parse(box.Elements().First(e => e.Name.LocalName == "eastBoundLongitude").Value, CultureInfo.InvariantCulture),
            double.Parse(box.Elements().First(e => e.Name.LocalName == "northBoundLatitude").Value, CultureInfo.InvariantCulture));
    }

    private static (double West, double South, double East, double North) ParseWmtsWgs84Bbox(string xml)
    {
        var doc = XDocument.Parse(xml);
        var box = doc.Descendants().First(e => e.Name.LocalName == "WGS84BoundingBox");
        var lower = box.Elements().First(e => e.Name.LocalName == "LowerCorner").Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var upper = box.Elements().First(e => e.Name.LocalName == "UpperCorner").Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (
            double.Parse(lower[0], CultureInfo.InvariantCulture),
            double.Parse(lower[1], CultureInfo.InvariantCulture),
            double.Parse(upper[0], CultureInfo.InvariantCulture),
            double.Parse(upper[1], CultureInfo.InvariantCulture));
    }

    private static CogRegistration Registration(long id, int srid, RasterExtent extent) => new()
    {
        Id = id,
        LayerId = StorageLayerId,
        Name = $"cog-{id}",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "fixtures",
        ObjectKey = $"cog/{id}.tif",
        Metadata = new CogMetadata(
            512, 512, 3, "uint8", srid, "DEFLATE", 256, 256, [], extent, NoData: "0"),
        CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(id),
    };

    private static ServiceProvider BuildCapabilitiesServices(ICogStore cogStore, ICoordinateTransformService transform)
    {
        var (service, snapshot) = CreateRasterSnapshot();
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(ServiceName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ResourceValidationResult.Success(service, snapshot)));

        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>())
            .Returns(ValidationResult<string>.Success(ServiceName));

        var services = new ServiceCollection();
        services.AddLogging().AddOptions().AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(routeValidator);
        services.AddSingleton(resourceValidator);
        services.AddSingleton<IMetadataV2GraphProvider>(new StaticGraphProvider(snapshot));
        services.AddSingleton(Substitute.For<IFeatureReader>());
        services.AddSingleton(Substitute.For<ILayerStyleCatalog>());
        services.AddSingleton<IFilterExpressionService>(
            new FilterExpressionService(new FilterExpressionTranslator(Substitute.For<ISqlFilterTranslator>())));
        services.AddSingleton<ITileMatrixSetRegistry>(new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions()));
        services.AddSingleton<RasterRenderCapacityLimiter>();
        services.AddSingleton(cogStore);
        services.AddSingleton(transform);
        return services.BuildServiceProvider();
    }

    private static async Task<(int Status, string Xml)> ExecuteWmsCapabilitiesAsync(IServiceProvider sp)
    {
        var context = CreateCapabilitiesContext(sp, "/rest/services/" + ServiceName + "/MapServer/WMS", "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities");
        var result = await WmsRequestHandlers.HandleWms(context);
        return await ExecuteXmlResultAsync(context, result);
    }

    private static async Task<(int Status, string Xml)> ExecuteWmtsCapabilitiesAsync(IServiceProvider sp)
    {
        var context = CreateCapabilitiesContext(sp, "/rest/services/" + ServiceName + "/MapServer/WMTS", "?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetCapabilities");
        var result = await WmtsRequestHandlers.HandleWmts(context);
        return await ExecuteXmlResultAsync(context, result);
    }

    private static DefaultHttpContext CreateCapabilitiesContext(IServiceProvider sp, string path, string queryString)
    {
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = path;
        context.Request.RouteValues["serviceId"] = ServiceName;
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<(int Status, string Xml)> ExecuteXmlResultAsync(HttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static (MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot) CreateRasterSnapshot()
    {
        var dataset = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "ds-cog", Name = "imagery", Title = "Imagery" },
            Type = MetadataV2ObjectType.RasterDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-cog", Name = "bind-cog" },
            ObjectId = dataset.Metadata.Id,
            StorageLayerId = StorageLayerId,
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-cog", Name = ServiceName, Title = "Mixed COG Service" },
            Protocols = [ServiceProtocols.Wms, ServiceProtocols.Wmts],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
            Extensions = new Dictionary<string, JsonElement>
            {
                ["mapserver:drawingMode"] = JsonSerializer.SerializeToElement("cached"),
            },
        };
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-cog", Name = "imagery" },
            ServiceId = service.Metadata.Id,
            ObjectId = dataset.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = StorageLayerId,
            ServiceLocalId = "imagery",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var graph = new MetadataV2Graph
        {
            Services = [service],
            Resources = [dataset],
            StorageBindings = [binding],
            Publications = [layer],
        };
        return (service, new MetadataV2GraphSnapshot(graph, "\"v1\"", DateTimeOffset.UnixEpoch));
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
