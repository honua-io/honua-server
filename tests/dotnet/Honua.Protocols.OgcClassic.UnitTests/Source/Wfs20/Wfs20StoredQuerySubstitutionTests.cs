// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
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
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20StoredQuerySubstitutionTests
{
    private const string SinglePassFilterXml =
        """
        <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
          <fes:And>
            <fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>${first}</fes:Literal></fes:PropertyIsEqualTo>
            <fes:PropertyIsEqualTo><fes:ValueReference>region</fes:ValueReference><fes:Literal>${second}</fes:Literal></fes:PropertyIsEqualTo>
          </fes:And>
        </fes:Filter>
        """;

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task StoredQuery_FirstParameterContainsSecondPlaceholder_DoesNotExpandSecondOrder()
    {
        FilterExpression? translated = null;
        var handler = CreateHandler(expression => translated = expression);
        var storedQueries = new InMemoryWfsStoredQueryStore();
        var definition = CreateDefinition();
        await storedQueries.TryCreateAsync(
            new WfsStoredQueryEntry(
                new WfsStoredQueryKey("__global__", definition.Id),
                Wfs20Handler.SerializeStoredQueryDefinition(definition)),
            CancellationToken.None);

        await using var services = CreateServices(storedQueries);
        var context = CreateContext(services, "?first=${second}&second=INJECTED");

        var result = await handler.HandleStoredQueryGetFeatureAsync(
            context,
            definition.Id,
            featureId: null,
            typeNames: null,
            outputFormat: "application/geo+json",
            count: null,
            cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        translated.Should().NotBeNull();
        CollectLiterals(translated!).Should().Equal("${second}", "INJECTED");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task StoredQuery_NoParametersSupplied_ReturnsMissingParameterValue()
    {
        var (status, body, translated) = await ExecuteManagedStoredQueryAsync(string.Empty);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        body.Should().Contain("locator=\"first\"");
        body.Should().Contain("first");
        translated.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task StoredQuery_SubsetOfParametersSupplied_ReturnsMissingParameterValueForOmittedParameter()
    {
        var (status, body, translated) = await ExecuteManagedStoredQueryAsync("?first=Honolulu");

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        body.Should().Contain("locator=\"second\"");
        body.Should().Contain("second");
        translated.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task StoredQueryGetPropertyValue_ParameterOmitted_ReturnsMissingParameterValue()
    {
        var (status, body, translated) = await ExecuteManagedStoredQueryAsync(
            "?first=Honolulu",
            static (handler, context, storedQueryId) => handler.HandleStoredQueryGetPropertyValueAsync(
                context,
                new StoredQueryGetPropertyValueRequest
                {
                    StoredQueryId = storedQueryId,
                    ValueReference = "name",
                    ValueReferenceSpecified = true
                }));

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"MissingParameterValue\"").And.Contain("locator=\"second\"");
        translated.Should().BeNull();
    }

    private static Task<(int Status, string Body, FilterExpression? Translated)> ExecuteManagedStoredQueryAsync(
        string queryString)
        => ExecuteManagedStoredQueryAsync(
            queryString,
            static (handler, context, storedQueryId) => handler.HandleStoredQueryGetFeatureAsync(
                context,
                storedQueryId,
                featureId: null,
                typeNames: null,
                outputFormat: "application/geo+json",
                count: null,
                cancellationToken: CancellationToken.None));

    private static async Task<(int Status, string Body, FilterExpression? Translated)> ExecuteManagedStoredQueryAsync(
        string queryString,
        Func<Wfs20Handler, HttpContext, string, Task<IResult>> execute)
    {
        FilterExpression? translated = null;
        var handler = CreateHandler(expression => translated = expression);
        var storedQueries = new InMemoryWfsStoredQueryStore();
        var definition = CreateDefinition();
        await storedQueries.TryCreateAsync(
            new WfsStoredQueryEntry(
                new WfsStoredQueryKey("__global__", definition.Id),
                Wfs20Handler.SerializeStoredQueryDefinition(definition)),
            CancellationToken.None);

        await using var services = CreateServices(storedQueries);
        var context = CreateContext(services, queryString);
        var result = await execute(handler, context, definition.Id);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync(), translated);
    }

    private static Wfs20Handler.StoredQueryDefinition CreateDefinition() => new(
        Id: "urn:test:single-pass",
        Title: "Single pass test",
        Abstract: null,
        ReturnFeatureTypes: "cities",
        Language: "urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression",
        QueryTypeNames: "cities",
        FilterXml: SinglePassFilterXml,
        Parameters:
        [
            new Wfs20Handler.StoredQueryParameter("first", "xsd:string"),
            new Wfs20Handler.StoredQueryParameter("second", "xsd:string")
        ]);

    internal static List<string?> CollectLiterals(FilterExpression expression)
    {
        var literals = new List<string?>();
        switch (expression)
        {
            case BinaryExpression binary:
                literals.AddRange(CollectLiterals(binary.Left));
                literals.AddRange(CollectLiterals(binary.Right));
                break;
            case Literal literal:
                literals.Add(literal.Value?.ToString());
                break;
        }

        return literals;
    }

    internal static ServiceProvider CreateServices(IWfsStoredQueryStore storedQueries)
        => new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddValidationServices()
            .AddSingleton(storedQueries)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();

    private static DefaultHttpContext CreateContext(IServiceProvider services, string queryString)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }

    internal static Wfs20Handler CreateHandler(Action<FilterExpression> onTranslate)
    {
        var sql = Substitute.For<ISqlFilterTranslator>();
        sql.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                onTranslate(call.Arg<FilterExpression>());
                return new SqlFragment("1 = 1", []);
            });
        var translator = new FilterExpressionTranslator(sql);
        var reader = CreateReader();
        var graphProvider = new StaticGraphProvider(CreateSnapshot());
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

    private static IFeatureReader CreateReader()
    {
        var feature = new Feature
        {
            Id = 1,
            Geometry = null,
            Attributes = ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 1L)
                .Add("name", "${second}")
                .Add("region", "INJECTED")
        };
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1L));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new QueryResult<Feature> { Items = [feature], TotalCount = 1 }));
        return reader;
    }

    private static MetadataV2GraphSnapshot CreateSnapshot()
    {
        var resource = CreateResource();
        var service = CreateService();
        var binding = CreateBinding(resource.Metadata.Id);
        var publication = CreatePublication(service.Metadata.Id, resource.Metadata.Id, binding.Metadata.Id);
        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [resource],
                StorageBindings = [binding],
                Publications = [publication]
            },
            "\"test\"",
            DateTimeOffset.UtcNow);
    }

    private static MetadataV2Object CreateResource() => new()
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
            new MetadataV2Field { Name = "region", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
        ]
    };

    private static MetadataV2Service CreateService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "default", Title = "Default" },
        Protocols = [ServiceProtocols.Wfs20],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
    };

    private static MetadataV2StorageBinding CreateBinding(string resourceId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "binding-1", Name = "binding-1" },
        ResourceId = resourceId,
        StorageLayerId = 1,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
    };

    private static MetadataV2Layer CreatePublication(string serviceId, string resourceId, string bindingId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "cities", Name = "cities" },
        ServiceId = serviceId,
        ResourceId = resourceId,
        StorageBindingId = bindingId,
        LayerIndex = 1,
        ServiceLocalId = "cities",
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
    };

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
