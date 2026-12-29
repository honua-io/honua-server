// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class WfsDeclaredEncodingTests
{
    private static WfsDeclaredEncoding Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return WfsDeclaredEncoding.Read(new MetadataV2Object
        {
            Extensions = new Dictionary<string, JsonElement> { ["wfs"] = document.RootElement.Clone() }
        });
    }

    [UnitTest]
    public void Read_ReturnsTheDeclaredNamespaceAndEncoding()
    {
        var declared = Read("""
            {"namespace":{"prefix":"cdf","uri":"http://www.opengis.net/cite/data"},
             "legacyEncoding":{"omitNullProperties":true,"geometryAfterAttributes":true,
               "hiddenFields":["objectid","name"],"gmlFields":["pointProperty"],"wfs10Schema":"<xsd/>",
               "wfs10BoundedBy":{"srsName":"EPSG:32615","coordinates":"0,0 1,1"}}}
            """);

        declared.NamespacePrefix.Should().Be("cdf");
        declared.NamespaceUri.Should().Be("http://www.opengis.net/cite/data");
        declared.OmitNullProperties.Should().BeTrue();
        declared.GeometryAfterAttributes.Should().BeTrue();
        declared.IsHidden("OBJECTID").Should().BeTrue();
        declared.IsHidden("string1").Should().BeFalse();
        declared.IsGmlField("pointProperty").Should().BeTrue();
        declared.Wfs10Schema.Should().Be("<xsd/>");
        declared.Wfs10BoundedBy.Should().Be(new WfsDeclaredBoundedBy("EPSG:32615", "0,0 1,1"));
    }

    [UnitTheory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"namespace\":\"cdf\",\"legacyEncoding\":[]}")]
    [InlineData("{\"namespace\":{\"prefix\":\"cdf\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"cdf\",\"uri\":\"not a uri\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"a b\",\"uri\":\"https://example.test/a\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"a:b\",\"uri\":\"https://example.test/a\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"gml\",\"uri\":\"https://example.test/a\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"WFS\",\"uri\":\"https://example.test/a\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"ex\",\"uri\":\"/rooted/path\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":\"ex\",\"uri\":\"https://example.test/\\u0001\"}}")]
    [InlineData("{\"namespace\":{\"prefix\":7,\"uri\":\"https://example.test/a\"}}")]
    public void Read_MalformedOrReservedNamespace_DeclaresNothing(string json)
        => Read(json).Should().BeSameAs(WfsDeclaredEncoding.None);

    [UnitTest]
    public void Read_MalformedEncodingMembers_AreIgnoredOneByOne()
    {
        var declared = Read("""
            {"legacyEncoding":{"omitNullProperties":"true","hiddenFields":[1,null,"  ","name"],"gmlFields":"x",
               "wfs10Schema":7,"wfs10BoundedBy":{"srsName":"EPSG:4326"}}}
            """);

        declared.NamespacePrefix.Should().BeNull();
        declared.OmitNullProperties.Should().BeFalse();
        declared.HiddenFields.Should().Equal("name");
        declared.GmlFields.Should().BeEmpty();
        declared.Wfs10Schema.Should().BeNull();
        declared.Wfs10BoundedBy.Should().BeNull();
    }

    [UnitTest]
    public void Read_ResourceWithoutExtension_DeclaresNothing()
        => WfsDeclaredEncoding.Read(new MetadataV2Object()).Should().BeSameAs(WfsDeclaredEncoding.None);

    [UnitTest]
    public void WithoutNamespace_DropsTheNamespaceSpecificSchemaAndKeepsTheEncoding()
    {
        var declared = Read("""{"namespace":{"prefix":"ext","uri":"https://example.test/a"},"legacyEncoding":{"omitNullProperties":true,"wfs10Schema":"<declared-schema/>"}}""")
            .WithoutNamespace();

        declared.NamespacePrefix.Should().BeNull();
        declared.NamespaceUri.Should().BeNull();
        declared.Wfs10Schema.Should().BeNull();
        declared.OmitNullProperties.Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_ZonelessStringDateTime_DoesNotAppendHostLocalOffset()
    {
        var handler = CreateDateTimeFeatureHandler();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 8080);
        using var body = new MemoryStream();
        context.Response.Body = body;

        var result = await handler.HandleGetFeatureAsync(
            context, "alpha:Events", null, "1", "0", null, null, null, null, null, null, null);
        await result.ExecuteAsync(context);

        var xml = Encoding.UTF8.GetString(body.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, xml);
        var doc = XDocument.Parse(xml);
        doc.Descendants().Single(el => el.Name.LocalName == "observed_at").Value.Should().Be("2026-06-15T12:00:00");
        doc.Descendants().Single(el => el.Name.LocalName == "zoned_at").Value.Should().Be("2026-06-15T12:00:00+02:00");
    }

    private static Wfs20Handler CreateDateTimeFeatureHandler()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-events", "Events",
                fields:
                [
                    new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Nullable = true },
                    new MetadataV2Field { Name = "zoned_at", Type = MetadataV2FieldType.DateTime, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("binding-events", "res-events", "test.events", storageLayerId: 1)
            .AddService("svc-alpha", "alpha", protocols: [MetadataV2ServiceProtocols.Wfs20],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("svc-alpha-events", "svc-alpha", "res-events", layerIndex: 1,
                storageBindingId: "binding-events", publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
        var attrs = ImmutableDictionary<string, object?>.Empty
            .Add("observed_at", "2026-06-15T12:00:00")
            .Add("zoned_at", "2026-06-15T12:00:00+02:00");
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature> { TotalCount = 1, Items = [Feature.Create(1, null, attrs)] });
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(call => call.Arg<UnifiedQuery>());
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(new FeatureQuery());

        var queryServices = new Wfs20QueryServices(
            reader,
            new TestMetadataV2GraphProvider(graph),
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            queryProcessor,
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }
}
