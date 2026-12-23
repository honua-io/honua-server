// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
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

        var graphProvider = BuildGraphProvider();
        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            queryProcessor,
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        return (Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>()), reader, graphProvider);
    }

    private static DefaultHttpContext CreateTestContext(IMetadataV2GraphProvider graphProvider)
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

    private static TestMetadataV2GraphProvider BuildGraphProvider()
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
            .BuildProvider();
}
