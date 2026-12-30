// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20SingleFeatureETagTests
{
    private const string GeometryField = "geom";
    private const string ComputedField = "twice_id";

    [UnitTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleGetFeatureAsync_SingleResourceId_HashesServedSnapshotWithoutReReading()
    {
        var servedRow = Feature.Create(
            1,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 1L)
                .Add("name", "before")
                .Add("secret", "hidden-v1"));
        var racingLaterRow = servedRow with
        {
            Attributes = servedRow.Attributes.SetItem("name", "after-concurrent-write")
        };

        var (handler, reader, graphProvider) = CreateHandlerAndReader(servedRow, racingLaterRow);
        var context = CreateTestContext(graphProvider);
        var result = await ExecuteSingleResourceGetFeatureAsync(handler, context);

        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);

        var hiddenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "secret" };
        context.Response.Headers.ETag.ToString().Should().Be(FeatureVersionToken.Compute(servedRow, hiddenFields));
        context.Response.Headers.ETag.ToString().Should().NotBe(FeatureVersionToken.Compute(racingLaterRow, hiddenFields));
        await reader.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
    }

    [UnitTheory]
    [InlineData("exact")]
    [InlineData("first-page")]
    [InlineData("paged")]
    [InlineData("encoded")]
    [InlineData("encoded-page")]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleGetFeatureAsync_ProjectedAliases_ExposesOnlyRequestedValuesWithoutETag(string path)
    {
        var graph = BuildAliasedGraph();
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var reads = new List<MetadataV2Layer?>();
        var reader = CreateAliasedReader(path, reads);
        var handler = CreateHandler(reader, graphProvider, new Wfs20Options
        {
            NumberMatchedPolicy = path is "paged" or "encoded-page"
                ? Wfs20NumberMatchedPolicy.UnknownWhenExpensive
                : Wfs20NumberMatchedPolicy.Exact
        });
        var context = CreateTestContext(graphProvider);

        var result = await ExecuteSingleResourceGetFeatureAsync(
            handler, context, new RequestedShape("application/json") { PropertyName = "city,amount,blocked,copy,geometry" });
        await result.ExecuteAsync(context);
        var publication = graph.Publications.Single();
        reads.Should().NotBeEmpty().And.OnlyContain(layer => layer == publication);
        await AssertReadPathAsync(reader, path);
        LayerDefinitionFilterScope.Current.Should().BeNull();
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);

        using var json = JsonDocument.Parse(body);
        var feature = json.RootElement.GetProperty("features")[0];
        feature.GetProperty("id").GetString().Should().Be("cities.cities.1");
        feature.GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        var properties = feature.GetProperty("properties");
        properties.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("city", "amount", "blocked", "copy");
        properties.GetProperty("city").GetString().Should().Be("Maui");
        properties.GetProperty("amount").GetDouble().Should().Be(8);
        properties.GetProperty("blocked").ValueKind.Should().Be(JsonValueKind.Null);
        properties.GetProperty("copy").ValueKind.Should().Be(JsonValueKind.Null);
        context.Response.Headers.ETag.ToString().Should().BeEmpty();
    }

    private static async Task AssertReadPathAsync(IFeatureReader reader, string path)
    {
        var expectedCounts = path is "exact" or "encoded" ? 1 : 0;
        await reader.ReceivedWithAnyArgs(expectedCounts).CountAsync(default, default, default);
        switch (path)
        {
            case "first-page":
                await reader.ReceivedWithAnyArgs(1).QueryAsync(default, default, default);
                break;
            case "exact" or "paged":
                await ((IPagedFeatureReader)reader).ReceivedWithAnyArgs(1).QueryPageAsync(default, default, default);
                break;
            case "encoded":
                await ((IGeoJsonFeatureStore)reader).ReceivedWithAnyArgs(1).QueryGeoJsonAsync(default, default, default);
                break;
            case "encoded-page":
                await ((IPagedGeoJsonFeatureStore)reader).ReceivedWithAnyArgs(1).QueryGeoJsonPageAsync(default, default, default);
                break;
        }
    }

    private static IFeatureReader CreateAliasedReader(string path, List<MetadataV2Layer?> reads)
    {
        T RecordRead<T>(T value)
        {
            reads.Add(LayerDefinitionFilterScope.Current);
            return value;
        }

        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("name", "Maui").Add("qty", 4L).Add("secret", 42L).Add("total", -1L).Add("blocked", 42L);
        IFeatureReader reader;
        if (path is "encoded" or "encoded-page")
        {
            reader = Substitute.For<IFeatureReader, IGeoJsonFeatureStore, IPagedGeoJsonFeatureStore>();
            var row = EncodedGeoJsonFeature.Create(1, """{"type":"Point","coordinates":[1,2]}""", attributes);
            ((IGeoJsonFeatureStore)reader).QueryGeoJsonAsync(default, default, default)
                .ReturnsForAnyArgs(_ => RecordRead(QueryResult<EncodedGeoJsonFeature>.Create(1, [row])));
            ((IPagedGeoJsonFeatureStore)reader).QueryGeoJsonPageAsync(default, default, default)
                .ReturnsForAnyArgs(_ => RecordRead(PagedQueryResult<EncodedGeoJsonFeature>.Create([row])));
        }
        else
        {
            reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
            ((IPagedFeatureReader)reader).PrefersExactFirstPage(Arg.Any<FeatureQuery>()).Returns(path == "first-page");
            var row = Feature.Create(1, new NetTopologySuite.Geometries.Point(1, 2).AsBinary(), attributes);
            reader.QueryAsync(default, default, default).ReturnsForAnyArgs(_ => RecordRead(QueryResult<Feature>.Create(1, [row])));
            ((IPagedFeatureReader)reader).QueryPageAsync(default, default, default)
                .ReturnsForAnyArgs(_ => RecordRead(PagedQueryResult<Feature>.Create([row])));
        }

        reader.CountAsync(default, default, default).ReturnsForAnyArgs(_ => RecordRead(1L));
        return reader;
    }

    private static MetadataV2Graph BuildAliasedGraph()
    {
        var graph = BuildGraph();
        var resource = graph.Resources.Single();
        return graph with
        {
            Resources =
            [
                resource with
                {
                    Spatial = new MetadataV2ObjectSpatial
                    {
                        GeometryType = MetadataV2GeometryType.Point,
                        SpatialReference = MetadataV2SpatialReference.Wgs84
                    },
                    SchemaFields =
                    [
                        .. resource.SchemaFields,
                        new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer },
                        new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "$feature.qty * 2" },
                        new MetadataV2Field { Name = "blocked", Type = MetadataV2FieldType.String, Expression = "$feature.secret" },
                        new MetadataV2Field { Name = "copy", Type = MetadataV2FieldType.String, Expression = "$feature.blocked" }
                    ]
                }
            ],
            Publications =
            [
                graph.Publications.Single() with
                {
                    FieldAliases = new Dictionary<string, string> { ["name"] = "city", ["total"] = "amount" }
                }
            ]
        };
    }

    // protects=GML written from a stored row turns the exterior ring counter-clockwise and carries the row's ETag; fails_when=the stored winding reaches the client or the tag is missing; no_claim=GML the database encodes
    [UnitTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleGetFeatureAsync_StoredClockwisePolygonAsGml_WritesACounterClockwiseExterior()
    {
        var clockwise = new WKTReader().Read("POLYGON ((0 0, 0 2, 2 2, 2 0, 0 0))");
        var row = Feature.Create(1, clockwise.AsBinary(), ImmutableDictionary<string, object?>.Empty.Add("objectid", 1L));

        var (context, body) = await GetSingleFeatureAsync(row, new RequestedShape("application/gml+xml; version=3.2"));

        XNamespace gml = "http://www.opengis.net/gml/3.2";
        var ring = XDocument.Parse(body).Descendants(gml + "posList").Single().Value.Split(' ')
            .Select(static ordinate => double.Parse(ordinate, CultureInfo.InvariantCulture))
            .Chunk(2).Select(static pair => new Coordinate(pair[0], pair[1])).ToArray();
        Orientation.IsCCW(ring).Should().BeTrue(body);
        context.Response.Headers.ETag.ToString().Should().Be(FeatureVersionToken.Compute(row));
    }

    // protects=a response without the feature's attributes carries no feature ETag; fails_when=a geometry-only read hashes the missing attributes into a tag no other protocol agrees with; no_claim=requests that name attributes
    [UnitTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleGetFeatureAsync_GeometryOnly_SendsNoETag()
    {
        var row = Feature.Create(1, new Point(1, 2).AsBinary(), ImmutableDictionary<string, object?>.Empty);

        var (context, _) = await GetSingleFeatureAsync(row, new RequestedShape("application/json") { PropertyName = GeometryField });

        context.Response.Headers.ETag.Should().BeEmpty();
    }

    // protects=a response that shows only a computed field carries no feature ETag; fails_when=reading every field to compute it makes the response count as the whole feature
    [UnitTheory]
    [InlineData("application/json")]
    [InlineData("application/gml+xml; version=3.2")]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleGetFeatureAsync_ComputedFieldOnly_SendsNoETag(string outputFormat)
    {
        var row = Feature.Create(1, new Point(1, 2).AsBinary(), ImmutableDictionary<string, object?>.Empty.Add("objectid", 1L));

        var (context, _) = await GetSingleFeatureAsync(row, new RequestedShape(outputFormat) { PropertyName = ComputedField });

        context.Response.Headers.ETag.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleLegacyGetFeatureAsync_EvaluatesComputedField(string version)
    {
        var row = Feature.Create(7, new Point(1, 2).AsBinary(), ImmutableDictionary<string, object?>.Empty.Add("objectid", 7L));
        var (handler, _, graphProvider) = CreateHandlerAndReader(row, row);
        var context = CreateTestContext(graphProvider);
        var result = await handler.HandleLegacyGetFeatureAsync(
            context,
            version,
            typeNames: "cities:cities",
            outputFormat: null,
            maxFeatures: null,
            sortBy: null,
            bbox: null,
            filter: null,
            featureId: null,
            propertyName: null,
            srsName: null,
            resultType: null,
            cancellationToken: CancellationToken.None);

        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain($"<cities:{ComputedField}>14</cities:{ComputedField}>");
    }

    private sealed record RequestedShape(string OutputFormat)
    {
        public string? PropertyName { get; init; }
    }

    private static async Task<(HttpContext Context, string Body)> GetSingleFeatureAsync(Feature row, RequestedShape shape)
    {
        var (handler, _, graphProvider) = CreateHandlerAndReader(row, row);
        var context = CreateTestContext(graphProvider);
        var result = await ExecuteSingleResourceGetFeatureAsync(handler, context, shape);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        return (context, body);
    }

    private static Task<IResult> ExecuteSingleResourceGetFeatureAsync(
        Wfs20Handler handler, HttpContext context, RequestedShape? shape = null) =>
        handler.HandleGetFeatureAsync(
            context,
            typeNames: "cities:cities",
            outputFormat: shape?.OutputFormat ?? "application/json",
            count: null,
            startIndex: null,
            resultType: null,
            sortBy: null,
            bbox: null,
            filter: null,
            resourceId: "cities.cities.1",
            propertyName: shape?.PropertyName,
            srsName: null,
            cancellationToken: CancellationToken.None);

    private static (Wfs20Handler Handler, IFeatureReader Reader, IMetadataV2GraphProvider GraphProvider)
        CreateHandlerAndReader(Feature servedRow, Feature racingLaterRow)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(default, default, default).ReturnsForAnyArgs(1L);
        reader.QueryAsync(default, default, default)
            .ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [servedRow]));
        reader.GetAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult<Feature?>(racingLaterRow));

        var graphProvider = new TestMetadataV2GraphProvider(BuildGraph());
        return (CreateHandler(reader, graphProvider, new Wfs20Options()), reader, graphProvider);
    }

    internal static Wfs20Handler CreateHandler(
        IFeatureReader reader,
        IMetadataV2GraphProvider graphProvider,
        Wfs20Options options)
    {
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(static call => call.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(static call => new FeatureQuery
            {
                ObjectIds = call.ArgAt<UnifiedQuery>(0).ObjectIds,
                OutFields = call.ArgAt<UnifiedQuery>(0).OutFields,
                Limit = 100
            });

        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            queryProcessor,
            Options.Create(options),
            Substitute.For<IConfiguration>());
        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }

    internal static DefaultHttpContext CreateTestContext(IMetadataV2GraphProvider graphProvider)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(Options.Create(new LimitsOptions()))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")],
            "Test"));
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        context.Response.Body = new MemoryStream();
        return context;
    }

    internal static MetadataV2Graph BuildGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-layer-1",
                "cities",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field
                    {
                        Name = "objectid",
                        Type = MetadataV2FieldType.Integer,
                        Nullable = false,
                        SemanticRoles = ["id.primary"]
                    },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                    new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true },
                    new MetadataV2Field { Name = ComputedField, Type = MetadataV2FieldType.Double, Expression = "$feature.objectid * 2" },
                    new MetadataV2Field { Name = GeometryField, Type = MetadataV2FieldType.Geometry, Nullable = true }
                ],
                spatial: new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon })
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                "svc-cities-layer-1",
                "svc-cities",
                "res-layer-1",
                layerIndex: 1,
                storageBindingId: "binding-layer-1",
                publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
}
