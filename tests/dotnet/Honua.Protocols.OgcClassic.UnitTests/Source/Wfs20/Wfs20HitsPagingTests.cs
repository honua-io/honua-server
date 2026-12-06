// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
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
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20HitsPagingTests
{
    private const string FeatureTypeName = "honua:svc-alpha-layer-1";

    private sealed record HitsPagingQuery(
        string? Count = null,
        string? StartIndex = null,
        string? ResultType = null,
        string TypeNames = FeatureTypeName);

    [UnitTheory]
    [InlineData(1L, 1)]
    [InlineData(5L, 1)]
    [InlineData(5L, 2)]
    public async Task HandleGetFeatureAsync_HitsWithMatches_IncludesFirstPageNextLinkAndOmitsPrevious(
        long totalMatched,
        int count)
    {
        var handler = CreateHandler(totalMatched, count);
        using var services = CreateServiceProvider();

        var countText = count.ToString(CultureInfo.InvariantCulture);
        var hitsXml = await ExecuteGetFeatureXmlAsync(
            handler,
            services,
            new HitsPagingQuery(Count: countText, ResultType: "hits"));
        var root = hitsXml.Root!;

        root.Attribute("numberMatched")?.Value.Should().Be(totalMatched.ToString(CultureInfo.InvariantCulture));
        root.Attribute("numberReturned")?.Value.Should().Be("0");
        root.Attribute("previous").Should().BeNull();

        var nextHref = root.Attribute("next")?.Value;
        nextHref.Should().NotBeNullOrWhiteSpace();
        var query = QueryHelpers.ParseQuery(new Uri(nextHref!).Query);
        query["STARTINDEX"].ToString().Should().Be("0");
        query["COUNT"].ToString().Should().Be(countText);
        query.ContainsKey("RESULTTYPE").Should().BeFalse();

        // Following the advertised `next` link fetches the first page of actual results.
        var firstPageXml = await ExecuteGetFeatureXmlAsync(
            handler,
            services,
            new HitsPagingQuery(Count: query["COUNT"].ToString(), StartIndex: query["STARTINDEX"].ToString()));
        firstPageXml.Root!.Attribute("numberReturned")?.Value.Should().Be(countText);
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_HitsWithZeroMatches_OmitsPagingLinks()
    {
        var handler = CreateHandler(totalMatched: 0, pageSize: 1);
        using var services = CreateServiceProvider();

        var hitsXml = await ExecuteGetFeatureXmlAsync(
            handler,
            services,
            new HitsPagingQuery(Count: "1", ResultType: "hits"));
        var root = hitsXml.Root!;

        root.Attribute("numberMatched")?.Value.Should().Be("0");
        root.Attribute("numberReturned")?.Value.Should().Be("0");
        root.Attribute("next").Should().BeNull();
        root.Attribute("previous").Should().BeNull();
    }

    [UnitTheory]
    [InlineData("0", "2", "svc-alpha-layer-1.1,svc-alpha-layer-1.2")]
    [InlineData("2", "8", "svc-alpha-layer-1.3")]
    public async Task HandleGetFeatureAsync_StreamingReader_ReturnsOnlyPlannedRows(
        string offset, string count, string expectedIds)
    {
        var reader = CreateStreamingReader();
        using var services = CreateServiceProvider();
        var xml = await ExecuteGetFeatureXmlAsync(CreateHandler(reader), services,
            new HitsPagingQuery(Count: count, StartIndex: offset));

        AssertPage(xml, "3", expectedIds);
        await reader.Received(1).CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_PageSpanningTypes_StreamsInRequestedOrder()
    {
        var reader = CreateStreamingReader();
        using var services = CreateServiceProvider();
        var xml = await ExecuteGetFeatureXmlAsync(CreateHandler(reader), services,
            new HitsPagingQuery(Count: "3", StartIndex: "1",
                TypeNames: $"honua:svc-alpha-layer-2,{FeatureTypeName}"));

        AssertPage(xml, "5", "svc-alpha-layer-2.2,svc-alpha-layer-1.1,svc-alpha-layer-1.2");
        await reader.Received(1).CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.Received(1).CountAsync(2, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_NativeAndStreamingReader_UsesNativeGml()
    {
        var reader = Substitute.For<IFeatureReader, IGmlFeatureStore, IStreamingFeatureStore>();
        reader.CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        var native = (IGmlFeatureStore)reader;
        var feature = GmlFeature.Create(42, null, ImmutableDictionary<string, object?>.Empty);
        native.QueryGmlAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<GmlFeature>.Create(1, [feature]));
        using var services = CreateServiceProvider();

        var xml = await ExecuteGetFeatureXmlAsync(CreateHandler(reader), services, new HitsPagingQuery(Count: "1"));

        AssertPage(xml, "1", "svc-alpha-layer-1.42");
        await native.Received(1).QueryGmlAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private static void AssertPage(XDocument xml, string matched, string expectedIds)
    {
        var ids = expectedIds.Split(',');
        var root = xml.Root!;
        ((string?)root.Attribute("numberMatched")).Should().Be(matched);
        ((string?)root.Attribute("numberReturned")).Should().Be(ids.Length.ToString(CultureInfo.InvariantCulture));
        xml.Descendants().Attributes(XName.Get("id", Wfs20Utilities.GmlNamespace))
            .Select(attribute => attribute.Value).Should().Equal(ids);
    }

    private static IFeatureReader CreateStreamingReader()
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();
        var layerSizes = new Dictionary<int, int> { [1] = 3, [2] = 2 };
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => (long)layerSizes[call.Arg<int>()]);
        ((IStreamingFeatureStore)reader).StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<FeatureQuery>();
                return Enumerable.Range(1, layerSizes[call.Arg<int>()])
                    .Skip(query.Offset!.Value)
                    .Take(query.Limit!.Value)
                    .Select(id => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty))
                    .ToAsyncEnumerable();
            });
        return reader;
    }

    private static async Task<XDocument> ExecuteGetFeatureXmlAsync(
        Wfs20Handler handler,
        IServiceProvider services,
        HitsPagingQuery query)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 8080);
        using var body = new MemoryStream();
        context.Response.Body = body;

        var result = await handler.HandleGetFeatureAsync(
            context,
            typeNames: query.TypeNames,
            outputFormat: null,
            count: query.Count,
            startIndex: query.StartIndex,
            sortBy: null,
            bbox: null,
            filter: null,
            resourceId: null,
            propertyName: null,
            srsName: null,
            resultType: query.ResultType);
        await result.ExecuteAsync(context);

        var bodyText = Encoding.UTF8.GetString(body.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, bodyText);
        return XDocument.Parse(bodyText);
    }

    private static ServiceProvider CreateServiceProvider()
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();

    private static Wfs20Handler CreateHandler(long totalMatched, int pageSize)
        => CreateHandler(CreateFeatureReader(totalMatched, pageSize));

    private static Wfs20Handler CreateHandler(IFeatureReader reader)
    {
        var queryServices = new Wfs20QueryServices(
            reader,
            Substitute.For<IGmlFeatureStore>(),
            new TestMetadataV2GraphProvider(CreateGraph()),
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            CreateQueryProcessor(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());

        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }

    private static IFeatureReader CreateFeatureReader(long totalMatched, int pageSize)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(totalMatched);

        var items = Enumerable.Range(1, (int)Math.Min(totalMatched, pageSize))
            .Select(id => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty))
            .ToImmutableArray();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = totalMatched,
                Items = items,
                HasMoreResults = totalMatched > items.Length
            });
        return reader;
    }

    private static MetadataV2Graph CreateGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-layer-1", "Layer1", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddResource("res-layer-2", "Layer2", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("binding-layer-2", "res-layer-2", "test.layers.2", storageLayerId: 2)
            .AddService("svc-alpha", "alpha", protocols: [MetadataV2ServiceProtocols.Wfs20],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("svc-alpha-layer-1", "svc-alpha", "res-layer-1", layerIndex: 1,
                storageBindingId: "binding-layer-1", publicationType: MetadataV2LayerType.OgcCollection)
            .AddPublication("svc-alpha-layer-2", "svc-alpha", "res-layer-2", layerIndex: 2,
                storageBindingId: "binding-layer-2", publicationType: MetadataV2LayerType.OgcCollection)
            .Build();

    private static IQueryProcessor CreateQueryProcessor()
    {
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.Arg<UnifiedQuery>());
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(new FeatureQuery());
        return queryProcessor;
    }
}
