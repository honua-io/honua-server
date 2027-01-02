// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class WfsLegacyEndpointsTests
{
    [UnitTheory]
    [InlineData("DuckDB")]
    [InlineData("MySQL")]
    [InlineData("MariaDB")]
    public void Wfs11_GetCapabilities_ReadOnlyProvider_AdvertisesQueryOnly(string provider)
    {
        // These are the exact capability contracts returned by the shipping
        // DuckDB and MySQL/MariaDB feature readers registered in the WFS runtime.
        var capabilities = provider == "DuckDB"
            ? FeatureProviderCapabilities.ReadOnlyAnalytical
            : FeatureProviderCapabilities.ReadOnlyMySql;
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(capabilities);
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        var featureTypeList = XElement.Parse(content).Element(wfs + "FeatureTypeList")!;
        var operations = featureTypeList.Element(wfs + "Operations")!;
        operations.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query");
    }

    [UnitTest]
    public void Wfs11_GetCapabilities_UnknownReader_DoesNotAssumeWriteSupport()
    {
        var reader = Substitute.For<IFeatureReader>();
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        XElement.Parse(content).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query");
    }

    [UnitTest]
    public void Wfs11_GetCapabilities_UpdateOnlyProvider_DoesNotAdvertiseInsertOrDelete()
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(new FeatureProviderCapabilities
        {
            Edits = new FeatureProviderEditCapabilities { SupportsUpdate = true }
        });
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        XElement.Parse(content).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query", "Update");
    }

    [UnitTheory]
    [InlineData("DuckDB")]
    [InlineData("MySQL")]
    [InlineData("MariaDB")]
    public async Task Wfs10_GetCapabilities_ReadOnlyProvider_AdvertisesQueryOnly(string provider)
    {
        var capabilities = provider == "DuckDB"
            ? FeatureProviderCapabilities.ReadOnlyAnalytical
            : FeatureProviderCapabilities.ReadOnlyMySql;
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(capabilities);

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query");
    }

    [UnitTest]
    public async Task Wfs10_GetCapabilities_UnknownReader_DoesNotAssumeWriteSupport()
    {
        var reader = Substitute.For<IFeatureReader>();

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query");
    }

    [UnitTest]
    public async Task Wfs10_GetCapabilities_UpdateOnlyProvider_DoesNotAdvertiseInsertOrDelete()
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(new FeatureProviderCapabilities
        {
            Edits = new FeatureProviderEditCapabilities { SupportsUpdate = true }
        });

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query", "Update");
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task CreateLegacyWfsFailure_ServiceUnavailable_Returns503WithRetryAfter(string version)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var result = Wfs20Handler.CreateLegacyWfsFailure(
            version,
            new ServiceUnavailableException("Database query slot timed out.", retryAfterSeconds: 4),
            "Failed to process GetFeature request.");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("4");
        context.Response.Body.Position = 0;
        var xml = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        xml.Should().Contain("NoApplicableCode").And.NotContain("query slot");
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task HandleLegacyGetFeatureAsync_WithToken_PreservesTokenInSchemaLocation(string version)
    {
        var handler = CreateLegacyGetFeatureHandler();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gis.example");
        context.Request.QueryString = new QueryString($"?service=WFS&version={version}&request=GetFeature&token=legacy-secret");
        using var body = new MemoryStream();
        context.Response.Body = body;

        var result = await handler.HandleLegacyGetFeatureAsync(
            context, version, "alpha:Layer1", null, "1", null, null, null, null, null, null, null);
        await result.ExecuteAsync(context);

        var xml = Encoding.UTF8.GetString(body.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, xml);
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var schemaLocation = XDocument.Parse(xml).Root!.Attribute(xsi + "schemaLocation");
        schemaLocation.Should().NotBeNull();
        schemaLocation!.Value.Should().Contain("request=DescribeFeatureType").And.Contain("token=legacy-secret");
    }

    private static Wfs20Handler CreateLegacyGetFeatureHandler()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-layer-1", "Layer1", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-alpha", "alpha", protocols: [MetadataV2ServiceProtocols.Wfs20],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("svc-alpha-layer-1", "svc-alpha", "res-layer-1", layerIndex: 1,
                storageBindingId: "binding-layer-1", publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature> { TotalCount = 1, Items = [Feature.Create(1, null)] });
        return Wfs20HandlerTestFactory.CreateWithGraph(graph, reader);
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task HandleLegacyGetFeatureAsync_MultiQuerySameType_AppliesDistinctFilterPerQuery(string version)
    {
        var recordedQueries = new List<(int LayerId, FeatureQuery Query)>();
        var handler = CreateMultiLayerHandler(recordedQueries);
        var requestBody = $"""
            <wfs:GetFeature service="WFS" version="{version}"
                xmlns:wfs="http://www.opengis.net/wfs" xmlns:ogc="http://www.opengis.net/ogc">
              <wfs:Query typeName="cities"><ogc:Filter><ogc:PropertyIsEqualTo>
                <ogc:PropertyName>name</ogc:PropertyName><ogc:Literal>Honolulu</ogc:Literal>
              </ogc:PropertyIsEqualTo></ogc:Filter></wfs:Query>
              <wfs:Query typeName="cities"><ogc:Filter><ogc:PropertyIsEqualTo>
                <ogc:PropertyName>name</ogc:PropertyName><ogc:Literal>Hilo</ogc:Literal>
              </ogc:PropertyIsEqualTo></ogc:Filter></wfs:Query>
            </wfs:GetFeature>
            """;

        var (status, body) = await PostWfsXmlAsync(handler, requestBody);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("Honolulu").And.Contain("Hilo");
        recordedQueries.Select(q => q.Query.SqlFilter?.Sql).Should().Contain("name = 'Honolulu'");
        recordedQueries.Select(q => q.Query.SqlFilter?.Sql).Should().Contain("name = 'Hilo'");
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task HandleLegacyGetFeatureAsync_MultiQueryCrossType_AppliesDistinctFilterSortAndSrsPerQuery(string version)
    {
        var recordedQueries = new List<(int LayerId, FeatureQuery Query)>();
        var handler = CreateMultiLayerHandler(recordedQueries);
        var requestBody = $"""
            <wfs:GetFeature service="WFS" version="{version}"
                xmlns:wfs="http://www.opengis.net/wfs" xmlns:ogc="http://www.opengis.net/ogc">
              <wfs:Query typeName="cities" srsName="EPSG:3857">
                <ogc:Filter><ogc:PropertyIsEqualTo>
                  <ogc:PropertyName>population</ogc:PropertyName><ogc:Literal>350000</ogc:Literal>
                </ogc:PropertyIsEqualTo></ogc:Filter>
                <ogc:SortBy><ogc:SortProperty>
                  <ogc:PropertyName>population</ogc:PropertyName><ogc:SortOrder>DESC</ogc:SortOrder>
                </ogc:SortProperty></ogc:SortBy>
              </wfs:Query>
              <wfs:Query typeName="parks" srsName="EPSG:4326">
                <ogc:Filter><ogc:PropertyIsEqualTo>
                  <ogc:PropertyName>title</ogc:PropertyName><ogc:Literal>Diamond Head</ogc:Literal>
                </ogc:PropertyIsEqualTo></ogc:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        var (status, body) = await PostWfsXmlAsync(handler, requestBody);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("Honolulu").And.Contain("Diamond Head");
        var cityQuery = recordedQueries.First(q => q.LayerId == 1).Query;
        var parkQuery = recordedQueries.First(q => q.LayerId == 2).Query;
        (cityQuery.SqlFilter?.Sql).Should().Be("population = '350000'");
        cityQuery.OrderBy.Should().NotBeNull();
        cityQuery.OrderBy!.Value.Should().ContainSingle(clause => clause.Field == "population" && !clause.Ascending);
        cityQuery.OutputSrid.Should().Be(3857);
        (parkQuery.SqlFilter?.Sql).Should().Be("title = 'Diamond Head'");
        parkQuery.OrderBy!.Value.Should().ContainSingle("a query without SortBy keeps the default key order")
            .Which.Field.Should().Be("objectid");
        parkQuery.OutputSrid.Should().Be(4326);
    }

    private static async Task<(int Status, string Body)> PostWfsXmlAsync(Wfs20Handler handler, string xmlBody)
    {
        await using var services = new ServiceCollection()
            .AddLogging().AddOptions().AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var bytes = Encoding.UTF8.GetBytes(xmlBody);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();

        var result = await Wfs20DispatcherEndpoint.HandleWfsRequest(
            context, handler, NullLogger<Wfs20Endpoints.Wfs20EndpointsLog>.Instance);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static Wfs20Handler CreateMultiLayerHandler(List<(int LayerId, FeatureQuery Query)> recordedQueries)
    {
        var reader = CreateMultiLayerReader(recordedQueries);
        var sql = Substitute.For<ISqlFilterTranslator>();
        sql.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.Arg<FilterExpression>() is BinaryExpression { Left: PropertyReference prop, Right: Literal lit }
                ? new SqlFragment($"{prop.PropertyName} = '{lit.Value}'", [])
                : new SqlFragment("1 = 1", []));

        var graphProvider = new StaticGraphProvider(BuildMultiLayerSnapshot());
        var translator = new FilterExpressionTranslator(sql);
        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            new FilterExpressionService(translator),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            new QueryProcessor(translator, reader, NullLogger<QueryProcessor>.Instance, graphProvider),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }

    private static IFeatureReader CreateMultiLayerReader(List<(int LayerId, FeatureQuery Query)> recordedQueries)
    {
        var pointWkb = new WKBWriter().Write(new Point(-157.8583, 21.3069));
        var honolulu = CreateFeature(1, pointWkb, ("objectid", 1L), ("name", "Honolulu"), ("population", 350000));
        var hilo = CreateFeature(2, pointWkb, ("objectid", 2L), ("name", "Hilo"), ("population", 45000));
        var park = CreateFeature(10, pointWkb, ("objectid", 10L), ("title", "Diamond Head"));
        ImmutableArray<Feature> Match(int layerId, FeatureQuery query)
        {
            var sqlText = query.SqlFilter?.Sql ?? string.Empty;
            if (layerId == 2)
            {
                return sqlText.Contains("Diamond Head", StringComparison.Ordinal) ? [park] : [];
            }

            return sqlText.Contains("Hilo", StringComparison.Ordinal)
                ? [hilo]
                : sqlText.Contains("Honolulu", StringComparison.Ordinal) || sqlText.Contains("350000", StringComparison.Ordinal)
                    ? [honolulu]
                    : [honolulu, hilo];
        }

        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult((long)Match(call.Arg<int>(), call.Arg<FeatureQuery>()).Length));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var items = Match(call.Arg<int>(), call.Arg<FeatureQuery>());
                recordedQueries.Add((call.Arg<int>(), call.Arg<FeatureQuery>()));
                return Task.FromResult(new QueryResult<Feature> { Items = items, TotalCount = items.Length });
            });
        return reader;
    }

    private static Feature CreateFeature(long id, byte[] wkb, params (string Key, object? Value)[] fields)
        => new()
        {
            Id = id,
            Geometry = wkb,
            Attributes = fields.ToImmutableDictionary(f => f.Key, f => f.Value)
        };

    private static MetadataV2GraphSnapshot BuildMultiLayerSnapshot()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "default", Title = "Default" },
            Protocols = [MetadataV2ServiceProtocols.Wfs20],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
        };
        var cities = CreateLayerTuple("cities", 1, ["objectid", "name", "population"]);
        var parks = CreateLayerTuple("parks", 2, ["objectid", "title"]);
        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [cities.Resource, parks.Resource],
                StorageBindings = [cities.Binding, parks.Binding],
                Publications = [cities.Publication, parks.Publication]
            },
            "\"test\"",
            DateTimeOffset.UtcNow);
    }

    private static (MetadataV2Object Resource, MetadataV2StorageBinding Binding, MetadataV2Layer Publication) CreateLayerTuple(
        string name, int storageLayerId, string[] fieldNames)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{name}", Name = name, Title = name },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = active,
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
            },
            SchemaFields =
            [
                .. fieldNames.Select(field => new MetadataV2Field
                {
                    Name = field,
                    Type = field is "objectid" or "population" ? MetadataV2FieldType.Integer : MetadataV2FieldType.String
                }),
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
            ]
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"bind-{name}", Name = $"bind-{name}" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = storageLayerId,
            Status = active
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = name, Name = name },
            ServiceId = "svc-1",
            ResourceId = resource.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = storageLayerId,
            ServiceLocalId = name,
            Status = active
        };
        return (resource, binding, publication);
    }

    private static string[] ReadWfs10OperationNames(string xml)
    {
        XNamespace wfs = "http://www.opengis.net/wfs";
        return XElement.Parse(xml).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements()
            .Select(element => element.Name.LocalName)
            .ToArray();
    }

    private static async Task<string> CreateWfs10CapabilitiesAsync(IFeatureReader reader)
    {
        var graphProvider = new StaticGraphProvider(
            new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"test\"", DateTimeOffset.UtcNow));
        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        var handler = Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
        return await handler.HandleLegacyGetCapabilitiesAsync(new DefaultHttpContext(), "1.0.0", "https://owned.example/wfs");
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
