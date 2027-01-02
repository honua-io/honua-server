// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20HitsPagingTests
{
    private const string FeatureTypeName = "alpha:Layer1";

    private sealed record HitsPagingQuery(
        string? Count = null,
        string? StartIndex = null,
        string? ResultType = null);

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

    [UnitTest]
    public async Task HandleGetFeatureAsync_GeoJsonCountAboveCap_IncludesNextLinkAtCapAndCapabilitiesAdvertisesCountMax()
    {
        var handler = CreateHandler(totalMatched: 12_000, pageSize: 2);
        using var services = CreateServiceProvider();

        using var firstPage = await ExecuteGetFeatureJsonAsync(
            handler,
            services,
            new HitsPagingQuery(Count: "20000", StartIndex: "0"));
        var links = firstPage.RootElement.GetProperty("links").EnumerateArray().ToArray();
        var nextHref = links.Single(link => link.GetProperty("rel").GetString() == "next")
            .GetProperty("href").GetString();
        nextHref.Should().NotBeNullOrWhiteSpace();
        var nextQuery = QueryHelpers.ParseQuery(new Uri(nextHref!).Query);
        nextQuery["COUNT"].ToString().Should().Be("10000");
        nextQuery["STARTINDEX"].ToString().Should().Be("10000");
        nextQuery["OUTPUTFORMAT"].ToString().Should().Be(Wfs20Utilities.OutputFormats.GeoJson);

        using var secondPage = await ExecuteGetFeatureJsonAsync(
            handler,
            services,
            new HitsPagingQuery(Count: nextQuery["COUNT"].ToString(), StartIndex: nextQuery["STARTINDEX"].ToString()));
        var secondLinks = secondPage.RootElement.GetProperty("links").EnumerateArray().ToArray();
        secondLinks.Should().NotContain(link => link.GetProperty("rel").GetString() == "next");
        var prevHref = secondLinks.Single(link => link.GetProperty("rel").GetString() == "prev")
            .GetProperty("href").GetString();
        QueryHelpers.ParseQuery(new Uri(prevHref!).Query)["STARTINDEX"].ToString().Should().Be("0");

        var capContext = new DefaultHttpContext { RequestServices = services };
        capContext.Request.Scheme = "http";
        capContext.Request.Host = new HostString("localhost", 8080);
        var capabilities = await handler.HandleGetCapabilitiesAsync(
            capContext,
            acceptVersions: null,
            requestedSections: null,
            baseUrl: "http://localhost:8080");
        capabilities.OperationsMetadata!.Constraints!.Single(c => c.Name == "CountDefault").DefaultValue.Should().Be("1000");
        capabilities.OperationsMetadata!.Constraints!.Single(c => c.Name == "CountMax").DefaultValue.Should().Be("10000");
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_CanceledAfterPageRead_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        ((IPagedFeatureReader)reader).QueryPageAsync(1, Arg.Any<FeatureQuery>(), cancellation.Token)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromResult(PagedQueryResult<Feature>.Create([Feature.Create(1, null)]));
            });
        var handler = CreateHandler(reader, new Wfs20Options
        {
            NumberMatchedPolicy = Wfs20NumberMatchedPolicy.UnknownWhenExpensive
        });
        using var services = CreateServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 8080);

        var request = () => handler.HandleGetFeatureAsync(
            context, FeatureTypeName, Wfs20Utilities.OutputFormats.GeoJson, "1", "0",
            null, null, null, null, null, null, null, cancellation.Token);

        await request.Should().ThrowAsync<OperationCanceledException>()
            .Where(ex => ex.CancellationToken == cancellation.Token);
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_WithToken_PreservesTokenInPagingLinksAndSchemaLocation()
    {
        var handler = CreateHandler(totalMatched: 3, pageSize: 1);
        using var services = CreateServiceProvider();

        var gmlContext = new DefaultHttpContext { RequestServices = services };
        gmlContext.Request.Scheme = "https";
        gmlContext.Request.Host = new HostString("gis.example");
        gmlContext.Request.QueryString = new QueryString("?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&token=pager-secret");
        using var gmlBody = new MemoryStream();
        gmlContext.Response.Body = gmlBody;

        var gmlResult = await handler.HandleGetFeatureAsync(
            gmlContext, FeatureTypeName, null, "1", "1", null, null, null, null, null, null, null);
        await gmlResult.ExecuteAsync(gmlContext);

        var gmlDoc = XDocument.Parse(Encoding.UTF8.GetString(gmlBody.ToArray()));
        var nextHref = gmlDoc.Root!.Attribute("next")?.Value;
        var prevHref = gmlDoc.Root!.Attribute("previous")?.Value;
        nextHref.Should().NotBeNullOrWhiteSpace();
        prevHref.Should().NotBeNullOrWhiteSpace();
        nextHref!.Count(static c => c == '?').Should().Be(1);
        prevHref!.Count(static c => c == '?').Should().Be(1);
        QueryHelpers.ParseQuery(new Uri(nextHref).Query)["token"].ToString().Should().Be("pager-secret");
        QueryHelpers.ParseQuery(new Uri(prevHref).Query)["token"].ToString().Should().Be("pager-secret");
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var schemaLocation = gmlDoc.Root.Attribute(xsi + "schemaLocation");
        schemaLocation.Should().NotBeNull();
        schemaLocation!.Value.Should().Contain("token=pager-secret");
    }

    [UnitTest]
    public async Task HandleGetPropertyValueAsync_WithToken_PreservesTokenInPagingLinks()
    {
        var handler = CreateHandler(totalMatched: 3, pageSize: 1);
        using var services = CreateServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gis.example");
        context.Request.QueryString = new QueryString("?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetPropertyValue&token=value-secret");
        using var body = new MemoryStream();
        context.Response.Body = body;

        var result = await handler.HandleGetPropertyValueAsync(
            context, FeatureTypeName, "name", true, null, "1", "1", null, null, null, null);
        await result.ExecuteAsync(context);

        var xml = Encoding.UTF8.GetString(body.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, xml);
        var doc = XDocument.Parse(xml);
        var nextHref = doc.Root!.Attribute("next")?.Value;
        var prevHref = doc.Root!.Attribute("previous")?.Value;
        nextHref.Should().NotBeNullOrWhiteSpace();
        prevHref.Should().NotBeNullOrWhiteSpace();
        nextHref!.Count(static c => c == '?').Should().Be(1);
        prevHref!.Count(static c => c == '?').Should().Be(1);
        QueryHelpers.ParseQuery(new Uri(nextHref).Query)["token"].ToString().Should().Be("value-secret");
        QueryHelpers.ParseQuery(new Uri(prevHref).Query)["token"].ToString().Should().Be("value-secret");
    }

    [UnitTest]
    public async Task HandleGetFeatureAsync_MultiQueryWithToken_PreservesTokenInPagingLinks()
    {
        var handler = CreateHandler(totalMatched: 2, pageSize: 1);
        using var services = CreateServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gis.example");
        context.Request.QueryString = new QueryString("?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&token=multi-secret");
        context.Items[Wfs20DispatcherEndpoint.ParsedXmlQueriesItemKey] = new Wfs20XmlQueryParameters[]
        {
            new(FeatureTypeName, null, null, null, null),
            new(FeatureTypeName, null, null, null, null),
        };
        using var body = new MemoryStream();
        context.Response.Body = body;

        var result = await handler.HandleGetFeatureAsync(
            context, FeatureTypeName, null, "1", "1", null, null, null, null, null, null, null);
        await result.ExecuteAsync(context);

        var doc = XDocument.Parse(Encoding.UTF8.GetString(body.ToArray()));
        var nextHref = doc.Root!.Attribute("next")?.Value;
        var prevHref = doc.Root.Attribute("previous")?.Value;
        nextHref.Should().NotBeNullOrWhiteSpace();
        prevHref.Should().NotBeNullOrWhiteSpace();
        QueryHelpers.ParseQuery(new Uri(nextHref!).Query)["token"].ToString().Should().Be("multi-secret");
        QueryHelpers.ParseQuery(new Uri(prevHref!).Query)["token"].ToString().Should().Be("multi-secret");
    }

    private static async Task<JsonDocument> ExecuteGetFeatureJsonAsync(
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
            FeatureTypeName,
            Wfs20Utilities.OutputFormats.GeoJson,
            query.Count,
            query.StartIndex,
            null,
            null,
            null,
            null,
            null,
            null,
            query.ResultType);
        await result.ExecuteAsync(context);

        var bodyText = Encoding.UTF8.GetString(body.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, bodyText);
        return JsonDocument.Parse(bodyText);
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
            typeNames: FeatureTypeName,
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
        => CreateHandler(CreateFeatureReader(totalMatched, pageSize), new Wfs20Options());

    private static Wfs20Handler CreateHandler(IFeatureReader reader, Wfs20Options options)
        => Wfs20HandlerTestFactory.CreateWithGraph(CreateGraph(), reader, options);

    private static IFeatureReader CreateFeatureReader(long totalMatched, int pageSize)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(totalMatched);

        var items = Enumerable.Range(1, (int)Math.Min(totalMatched, pageSize))
            .Select(id => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("name", $"Feature {id}")))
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
            .AddResource("res-layer-1", "Layer1",
                fields: [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-alpha", "alpha", protocols: [MetadataV2ServiceProtocols.Wfs20],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("svc-alpha-layer-1", "svc-alpha", "res-layer-1", layerIndex: 1,
                storageBindingId: "binding-layer-1", publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
}
