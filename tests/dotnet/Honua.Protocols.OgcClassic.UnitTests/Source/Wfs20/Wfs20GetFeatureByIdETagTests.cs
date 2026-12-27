// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20GetFeatureByIdETagTests
{
    private const string GetFeatureByIdStoredQueryId = "urn:ogc:def:query:OGC-WFS::GetFeatureById";
    private const string CodeSpace = "https://example.test/ids";

    // protects=GetFeatureById emits the shared feature ETag from the served row without re-reading and excludes hidden and reserved GML attributes; fails_when=the stored query omits ETag, uses the DB-encoded GML path, re-reads, or hashes hidden or reserved attributes; no_claim=non-GML output formats
    [UnitTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleStoredQueryGetFeatureAsync_GetFeatureById_EmitsSharedETagAndStandaloneGml()
    {
        var servedRow = CreateSampleRow();
        var racingLaterRow = servedRow with { Attributes = servedRow.Attributes.SetItem("name", "concurrent-write") };
        var graph = Wfs20SingleFeatureETagTests.BuildGraph();
        var reader = CreateReader(servedRow, racingLaterRow);
        var (context, body) = await ExecuteByIdAsync(graph, reader, "cities.cities.1");

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        body.Should().NotContain("FeatureCollection");
        body.Should().Contain("<gml:description>standalone description</gml:description>");
        body.Should().Contain($"<gml:identifier codeSpace=\"{CodeSpace}\">ext-1</gml:identifier>");
        Orientation.IsCCW(ParseExteriorRing(body)).Should().BeTrue(body);

        var resource = graph.Resources.Single();
        context.Response.Headers.ETag.ToString().Should().Be(FeatureVersionToken.Compute(servedRow, resource));
        context.Response.Headers.ETag.ToString().Should().NotBe(FeatureVersionToken.Compute(racingLaterRow, resource));
        await reader.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
        await ((IGmlFeatureStore)reader).DidNotReceiveWithAnyArgs().QueryGmlAsync(default, default, default);
    }

    // protects=GetFeatureById returns 404 without an ETag when the row is absent; fails_when=a missing feature emits a stale or empty-row ETag; no_claim=managed stored queries
    [UnitTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task HandleStoredQueryGetFeatureAsync_MissingFeature_ReturnsNotFoundWithoutETag()
    {
        var reader = Substitute.For<IFeatureReader, IGmlFeatureStore>();
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(0, []));
        var (context, _) = await ExecuteByIdAsync(Wfs20SingleFeatureETagTests.BuildGraph(), reader, "cities.cities.99");

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        context.Response.Headers.ETag.Should().BeEmpty();
    }

    private static Feature CreateSampleRow()
    {
        var clockwise = new WKTReader().Read("POLYGON ((0 0, 0 2, 2 2, 2 0, 0 0))");
        return Feature.Create(
            1,
            clockwise.AsBinary(),
            ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 1L)
                .Add("name", "alpha")
                .Add("secret", "hidden-v1")
                .Add(FeatureMutationAttributes.WfsGmlDescriptionAttributeName, "standalone description")
                .Add(FeatureMutationAttributes.WfsGmlIdentifierAttributeName, "ext-1")
                .Add(FeatureMutationAttributes.WfsGmlIdentifierCodeSpaceAttributeName, CodeSpace));
    }

    private static IFeatureReader CreateReader(Feature servedRow, Feature racingLaterRow)
    {
        var reader = Substitute.For<IFeatureReader, IGmlFeatureStore>();
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [servedRow]));
        reader.GetAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<Feature?>(racingLaterRow));
        return reader;
    }

    private static async Task<(HttpContext Context, string Body)> ExecuteByIdAsync(
        MetadataV2Graph graph,
        IFeatureReader reader,
        string featureId)
    {
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var handler = Wfs20SingleFeatureETagTests.CreateHandler(reader, graphProvider, new Wfs20Options());
        var context = Wfs20SingleFeatureETagTests.CreateTestContext(graphProvider);
        var result = await handler.HandleStoredQueryGetFeatureAsync(
            context,
            GetFeatureByIdStoredQueryId,
            featureId: featureId,
            typeNames: null,
            outputFormat: null,
            count: null,
            cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    private static Coordinate[] ParseExteriorRing(string gmlBody)
    {
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        return XDocument.Parse(gmlBody).Descendants(gml + "posList").Single().Value.Split(' ')
            .Select(static ordinate => double.Parse(ordinate, CultureInfo.InvariantCulture))
            .Chunk(2)
            .Select(static pair => new Coordinate(pair[0], pair[1]))
            .ToArray();
    }
}
