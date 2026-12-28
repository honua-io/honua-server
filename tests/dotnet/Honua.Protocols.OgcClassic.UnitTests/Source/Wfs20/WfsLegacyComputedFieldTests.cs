// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class WfsLegacyComputedFieldTests
{
    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task HandleLegacyGetFeatureAsync_EvaluatesComputedFields(string version)
    {
        var handler = CreateHandler();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("owned.example");
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleLegacyGetFeatureAsync(
            context, version, "parcels", null, null, null, null, null, null, null, null, null, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        var xml = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, xml);
        var doc = XDocument.Parse(xml);
        var total = doc.Descendants().Single(e => e.Name.LocalName == "total");
        total.Value.Should().Be("14");
    }

    private static Wfs20Handler CreateHandler()
    {
        var feature = new Feature
        {
            Id = 1,
            Geometry = new WKBWriter().Write(new Point(-157.8583, 21.3069)),
            Attributes = ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 1L)
                .Add("qty", 7)
        };

        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1L));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new QueryResult<Feature> { Items = [feature], TotalCount = 1 }));

        var graphProvider = new TestMetadataV2GraphProvider(BuildGraph());
        var translator = new FilterExpressionTranslator(Substitute.For<ISqlFilterTranslator>());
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

    private static MetadataV2Graph BuildGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-1",
                "parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "$feature.qty * 2" },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                spatial: new MetadataV2ObjectSpatial
                {
                    GeometryType = MetadataV2GeometryType.Point,
                    PrimaryGeometryField = "shape",
                    SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
                })
            .AddStorageBinding("binding-1", "res-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-1", "default", protocols: [ServiceProtocols.Wfs20], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication(
                "parcels",
                "svc-1",
                "res-1",
                layerIndex: 1,
                storageBindingId: "binding-1")
            .Build();
}
