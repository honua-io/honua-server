// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Protocol(TestProtocols.Wmts10)]
public sealed class WmtsAccessDeniedMappingTests
{
    private const string LayerName = "test-service:parcels";
    private const string SecretFieldName = "secret_note";

    [UnitTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task HandleWmts_GetFeatureInfo_WhenReaderRefusesAccess_Returns403XmlReport()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<QueryResult<Feature>>(new ResourceAccessDeniedException()));
        await using var sp = BuildWmtsServices(new WmtsTestSetup { Reader = reader });

        var (status, contentType, body) = await ExecuteWmtsAsync(sp, FeatureInfoQuery("application/json"));

        status.Should().Be(StatusCodes.Status403Forbidden);
        contentType.Should().Contain("xml");
        body.Should().Contain("AccessDenied");
    }

    [UnitTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task HandleWmts_GetCapabilities_WhenFieldMaskRefusesLayer_OmitsRefusedLayer()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException()));
        await using var sp = BuildWmtsServices(new WmtsTestSetup { Reader = CreateSampleReader(), FieldMasks = masks });

        var (status, contentType, body) = await ExecuteWmtsAsync(
            sp, "?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetCapabilities");

        status.Should().Be(StatusCodes.Status200OK);
        contentType.Should().Contain("xml");
        body.Should().NotContain($"<ows:Identifier>{LayerName}</ows:Identifier>");
    }

    [UnitTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task HandleWmts_GetFeatureInfo_WhenFieldMaskHidesField_OmitsMaskedAttribute()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray.Create(SecretFieldName)));
        await using var sp = BuildWmtsServices(new WmtsTestSetup { Reader = CreateSampleReader(), FieldMasks = masks });

        var (status, contentType, body) = await ExecuteWmtsAsync(sp, FeatureInfoQuery("application/json"));

        status.Should().Be(StatusCodes.Status200OK);
        contentType.Should().Contain("json");
        body.Should().Contain("Honolulu");
        body.Should().NotContain(SecretFieldName);
        body.Should().NotContain("classified-value");
    }

    private sealed class WmtsTestSetup
    {
        public required IFeatureReader Reader { get; init; }
        public IFieldMaskSource? FieldMasks { get; init; }
    }

    private static string FeatureInfoQuery(string infoFormat)
        => "?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetFeatureInfo&LAYER=" + LayerName
            + "&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad"
            + "&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=" + infoFormat;

    private static IFeatureReader CreateSampleReader()
    {
        var pointWkb = new WKBWriter().Write(new Point(0, 0));
        var feature = new Feature
        {
            Id = 1,
            Geometry = pointWkb,
            Attributes = ImmutableDictionary<string, object?>.Empty
                .Add("name", "Honolulu")
                .Add(SecretFieldName, "classified-value")
        };
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new QueryResult<Feature> { Items = [feature], TotalCount = 1 }));
        return reader;
    }

    private static ServiceProvider BuildWmtsServices(WmtsTestSetup setup)
    {
        var (service, snapshot) = CreateSnapshot();
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("test-service", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ResourceValidationResult.Success(service, snapshot)));

        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>())
            .Returns(ValidationResult<string>.Success("test-service"));

        var services = new ServiceCollection();
        services.AddLogging().AddOptions().AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(routeValidator);
        services.AddSingleton(resourceValidator);
        services.AddSingleton<IMetadataV2GraphProvider>(new StaticGraphProvider(snapshot));
        services.AddSingleton(setup.Reader);
        services.AddSingleton<ITileMatrixSetRegistry>(new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions()));
        services.AddSingleton<RasterRenderCapacityLimiter>();
        if (setup.FieldMasks is not null)
        {
            services.AddSingleton(setup.FieldMasks);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<(int Status, string ContentType, string Body)> ExecuteWmtsAsync(
        IServiceProvider serviceProvider,
        string queryString)
    {
        var context = new DefaultHttpContext { RequestServices = serviceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/rest/services/test-service/MapServer/WMTS";
        context.Request.RouteValues["serviceId"] = "test-service";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();

        var result = await WmtsRequestHandlers.HandleWmts(context);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, context.Response.ContentType ?? string.Empty, await reader.ReadToEndAsync());
    }

    private static (MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot) CreateSnapshot()
    {
        var queryable = JsonSerializer.SerializeToElement(true);
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels", Title = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = SecretFieldName, Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
            ],
            Extensions = new Dictionary<string, JsonElement> { ["wmts:queryable"] = queryable }
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "test-service", Title = "Test Service" },
            Protocols = ["Wmts"],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
            Extensions = new Dictionary<string, JsonElement> { ["mapserver:drawingMode"] = JsonSerializer.SerializeToElement("cached") }
        };
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = 1,
            ServiceLocalId = "parcels",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var graph = new MetadataV2Graph { Services = [service], Resources = [resource], Publications = [layer] };
        return (service, new MetadataV2GraphSnapshot(graph, "\"test\"", DateTimeOffset.UtcNow));
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
