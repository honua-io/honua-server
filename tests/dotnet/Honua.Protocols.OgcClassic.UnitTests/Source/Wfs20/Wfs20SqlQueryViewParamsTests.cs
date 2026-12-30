// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20SqlQueryViewParamsTests
{
    private readonly ISqlFilterTranslator _sql = Substitute.For<ISqlFilterTranslator>();

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_ValidViewParams_BindsTypedSqlQueryParameters()
    {
        FeatureQuery? captured = null;
        var handler = CreateHandler(query => captured = query);

        var (status, body) = await ExecuteGetFeatureAsync(handler, "VIEWPARAMS=min_pop:50000;region:oahu");

        status.Should().Be(StatusCodes.Status200OK, body);
        captured.Should().NotBeNull();
        captured!.Value.SqlQueryParameters.Should().NotBeNull();
        captured.Value.SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("50000");
        captured.Value.SqlQueryParameters.GetValueOrDefault("region").Should().Be("oahu");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_OmittedViewParams_ResolvesDeclaredDefaultsAndDoesNotLeakPriorRequest()
    {
        var capturedQueries = new List<FeatureQuery>();
        var handler = CreateHandler(capturedQueries.Add);

        var (firstStatus, firstBody) = await ExecuteGetFeatureAsync(handler, "VIEWPARAMS=min_pop:75000;region:maui");
        var (secondStatus, secondBody) = await ExecuteGetFeatureAsync(handler, queryString: null);

        firstStatus.Should().Be(StatusCodes.Status200OK, firstBody);
        secondStatus.Should().Be(StatusCodes.Status200OK, secondBody);
        capturedQueries.Should().HaveCount(4);
        capturedQueries[0].SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("75000");
        capturedQueries[1].SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("75000");
        capturedQueries[2].SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("100");
        capturedQueries[2].SqlQueryParameters!.GetValueOrDefault("region").Should().Be("all");
        capturedQueries[3].SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("100");
        capturedQueries[3].SqlQueryParameters!.GetValueOrDefault("region").Should().Be("all");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_InvalidViewParams_ReturnsInvalidParameterValueExceptionReport()
    {
        var readerCalled = false;
        var handler = CreateHandler(_ => readerCalled = true);

        var (status, body) = await ExecuteGetFeatureAsync(handler, "VIEWPARAMS=min_pop:not-an-int");

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("ExceptionReport")
            .And.Contain("InvalidParameterValue")
            .And.Contain("viewparams");
        readerCalled.Should().BeFalse();

        var (dupStatus, dupBody) = await ExecuteGetFeatureAsync(
            handler, "VIEWPARAMS=min_pop:100&VIEWPARAMS=min_pop:200");
        dupStatus.Should().Be(StatusCodes.Status400BadRequest, dupBody);
        dupBody.Should().Contain("InvalidParameterValue").And.Contain("viewparams");
        readerCalled.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_ViewParams_IsPreservedOnPagingLinks()
    {
        var handler = CreateHandler(_ => { }, totalCount: 5);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "VIEWPARAMS=min_pop:50000");

        var result = await handler.HandleGetFeatureAsync(
            context, "cities", null, "1", null, null, null, null, null, null, null, "hits", CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("next=\"")
            .And.Contain("VIEWPARAMS=min_pop%3A50000");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_ValidViewParams_BindsTypedSqlQueryParameters()
    {
        FeatureQuery? captured = null;
        var handler = CreateHandler(query => captured = query);

        var (status, body) = await ExecuteGetPropertyValueAsync(handler, "VIEWPARAMS=min_pop:50000;region:oahu");

        status.Should().Be(StatusCodes.Status200OK, body);
        captured.Should().NotBeNull();
        captured!.Value.SqlQueryParameters.Should().NotBeNull();
        captured.Value.SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("50000");
        captured.Value.SqlQueryParameters.GetValueOrDefault("region").Should().Be("oahu");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_InvalidAndDuplicateViewParams_ReturnsInvalidParameterValueExceptionReport()
    {
        var readerCalled = false;
        var handler = CreateHandler(_ => readerCalled = true);

        var (status, body) = await ExecuteGetPropertyValueAsync(handler, "VIEWPARAMS=min_pop:not-an-int");

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("ExceptionReport")
            .And.Contain("InvalidParameterValue")
            .And.Contain("viewparams");
        readerCalled.Should().BeFalse();

        var (dupStatus, dupBody) = await ExecuteGetPropertyValueAsync(
            handler, "VIEWPARAMS=min_pop:100&VIEWPARAMS=min_pop:200");
        dupStatus.Should().Be(StatusCodes.Status400BadRequest, dupBody);
        dupBody.Should().Contain("InvalidParameterValue").And.Contain("viewparams");
        readerCalled.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_ViewParams_IsPreservedOnPagingLinks()
    {
        var handler = CreateHandler(_ => { }, totalCount: 5);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "VIEWPARAMS=min_pop:50000");

        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, null, "1", null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("next=\"")
            .And.Contain("VIEWPARAMS=min_pop%3A50000");
    }

    [UnitTheory]
    [InlineData("min_pop:50000", "50000")]
    [InlineData("", "70000")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("POST /wfs")]
    public async Task GetPropertyValue_FormPost_UsesFormViewParamsUnlessBlank(string formViewParams, string expectedMinimum)
    {
        FeatureQuery? captured = null;
        var handler = CreateHandler(query => captured = query);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "VIEWPARAMS=min_pop:70000");
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new FormCollection(new Dictionary<string, StringValues> { ["VIEWPARAMS"] = formViewParams });

        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        captured!.Value.SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be(expectedMinimum);
    }

    private static async Task<(int Status, string Body)> ExecuteGetPropertyValueAsync(
        Wfs20Handler handler,
        string? queryString)
    {
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, queryString);
        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, "application/geo+json", null, null, null, null, null, null, null, null, CancellationToken.None);
        return await ExecuteResultAsync(context, result);
    }

    private Wfs20Handler CreateHandler(Action<FeatureQuery> onQuery, long totalCount = 1)
    {
        var reader = CreateCapturingReader(onQuery, totalCount);
        var graphProvider = new StaticGraphProvider(CreateSqlQuerySnapshot());
        var translator = new FilterExpressionTranslator(_sql);
        var queryProcessor = new QueryProcessor(translator, reader, NullLogger<QueryProcessor>.Instance, graphProvider);

        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            new FilterExpressionService(translator),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            queryProcessor,
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());

        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }

    private static IFeatureReader CreateCapturingReader(Action<FeatureQuery> onQuery, long totalCount)
    {
        var feature = new Feature
        {
            Id = 1,
            Geometry = new WKBWriter().Write(new Point(-157.858, 21.307)),
            Attributes = ImmutableDictionary<string, object?>.Empty
                .Add("name", "Honolulu")
                .Add("population", 350000)
        };

        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onQuery(call.Arg<FeatureQuery>());
                return Task.FromResult(totalCount);
            });
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onQuery(call.Arg<FeatureQuery>());
                return Task.FromResult(new QueryResult<Feature> { Items = [feature], TotalCount = 1 });
            });
        return reader;
    }

    private static MetadataV2GraphSnapshot CreateSqlQuerySnapshot()
    {
        var resource = CreateCitiesResource();
        var service = CreateWfsService();
        var binding = CreateSqlQueryBinding(resource.Metadata.Id);
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "cities", Name = "cities" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 1,
            ServiceLocalId = "cities",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };

        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [resource],
                StorageBindings = [binding],
                Publications = [publication]
            },
            "\"sqlq-test\"",
            DateTimeOffset.UtcNow);
    }

    private static MetadataV2Object CreateCitiesResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "cities", Title = "Cities" },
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
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
            ]
        };

    private static MetadataV2Service CreateWfsService()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "default", Title = "Default" },
            Protocols = [ServiceProtocols.Wfs20],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
        };

    private static MetadataV2StorageBinding CreateSqlQueryBinding(string resourceId)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-1", Name = "binding-1" },
            ResourceId = resourceId,
            StorageLayerId = 1,
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT objectid, name, population, shape FROM cities WHERE population >= %min_pop% AND (%region% = 'all' OR region = %region%)",
                Parameters =
                [
                    new SqlQueryParameterDefinition { Name = "min_pop", DataType = SqlQueryParameterType.Int, DefaultValue = "100" },
                    new SqlQueryParameterDefinition { Name = "region", DataType = SqlQueryParameterType.Text, DefaultValue = "all", ValidationPattern = "[a-z]+" }
                ]
            },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };

    private static async Task<(int Status, string Body)> ExecuteGetFeatureAsync(
        Wfs20Handler handler,
        string? queryString)
    {
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, queryString);
        var result = await handler.HandleGetFeatureAsync(
            context, "cities", "application/geo+json", null, null, null, null, null, null, null, null, null, CancellationToken.None);
        return await ExecuteResultAsync(context, result);
    }

    private static ServiceProvider CreateWfsHttpServices()
        => new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();

    private static DefaultHttpContext CreateWfsHttpContext(IServiceProvider services, string? queryString)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        if (!string.IsNullOrEmpty(queryString))
        {
            context.Request.QueryString = new QueryString("?" + queryString);
        }

        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<(int Status, string Body)> ExecuteResultAsync(HttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
