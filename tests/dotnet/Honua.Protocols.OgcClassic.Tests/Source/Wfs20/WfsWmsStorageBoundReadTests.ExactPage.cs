// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class WfsWmsStorageBoundReadTests
{
    private const string ExactFeatureRequest =
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}";

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactSingleResourceGeoJson_SharesGmlVersionWithoutReadingTheRowAgain()
    {
        const string request = $"{ExactFeatureRequest}&RESOURCEID={ServiceName}.{TypeName}.1&COUNT=1";
        using var gml = await _fixture.Client.GetAsync(request);
        gml.EnsureSuccessStatusCode();
        gml.Headers.ETag.Should().NotBeNull();

        using var listener = CaptureCommands();
        using var json = await _fixture.Client.GetAsync(
            $"{request}&OUTPUTFORMAT=application/geo%2Bjson", HttpCompletionOption.ResponseHeadersRead);
        json.EnsureSuccessStatusCode();
        json.Headers.ETag.Should().Be(gml.Headers.ETag);
        var length = json.Content.Headers.ContentLength;
        var bytes = await json.Content.ReadAsByteArrayAsync();
        length.Should().Be(bytes.Length);
        using var page = JsonDocument.Parse(bytes);
        var root = page.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(1);
        root.GetProperty("features")[0].GetProperty("properties").GetProperty("name").GetString().Should().Be(Marker);
        _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal) &&
                !sql.Contains("SELECT COUNT(", StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle("the version must describe the same snapshot as the JSON body");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactGeometryOnlyResource_OmitsFullFeatureVersion()
    {
        using var response = await _fixture.Client.GetAsync(
            $"{ExactFeatureRequest}&RESOURCEID={ServiceName}.{TypeName}.1&COUNT=1&OUTPUTFORMAT=application/json&PROPERTYNAME=geom");
        response.EnsureSuccessStatusCode();
        using var page = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var feature = page.RootElement.GetProperty("features")[0];
        feature.GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        feature.GetProperty("properties").TryGetProperty("name", out _).Should().BeFalse();
        response.Headers.ETag.Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData("application/json", "application/json", "")]
    [InlineData("application/geo%2Bjson", "application/geo+json", "&PROPERTYNAME=name")]
    [InlineData("application/json", "application/json", "&SRSNAME=EPSG:3857")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactPointPage_AnnouncesLengthAndMatchesOverflowFallback(
        string format, string mediaType, string projection)
    {
        await SeedExactPageOverflowAsync();
        var query = $"{ExactFeatureRequest}&OUTPUTFORMAT={format}{projection}";
        using var response = await _fixture.Client.GetAsync($"{query}&COUNT=2", HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be(mediaType);
        var length = response.Content.Headers.ContentLength;
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var page = JsonDocument.Parse(bytes);
        var root = page.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(3);
        root.GetProperty("numberReturned").GetInt32().Should().Be(2);
        AssertProjectedPage(root.GetProperty("features"), projection);
        root.GetProperty("timeStamp").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero);
        var link = root.GetProperty("links").EnumerateArray().Single();
        link.GetProperty("rel").GetString().Should().Be("next");
        link.GetProperty("type").GetString().Should().Be(mediaType);
        link.GetProperty("href").GetString().Should().Contain("STARTINDEX=2");

        using var listener = CaptureCommands();
        using var overflow = await _fixture.Client.GetAsync($"{query}&COUNT=100", HttpCompletionOption.ResponseHeadersRead);
        overflow.EnsureSuccessStatusCode();
        overflow.Content.Headers.ContentLength.Should().BeNull();
        using var fallback = JsonDocument.Parse(await overflow.Content.ReadAsByteArrayAsync());
        var reference = fallback.RootElement;
        reference.GetProperty("numberMatched").GetInt64().Should().Be(3);
        reference.GetProperty("numberReturned").GetInt32().Should().Be(3);
        reference.TryGetProperty("links", out _).Should().BeFalse();
        var rows = reference.GetProperty("features");
        rows[2].GetProperty("properties").GetProperty("name").GetString()!.Length.Should().Be(300_000);
        JsonElement.DeepEquals(root.GetProperty("features")[0], rows[0]).Should().BeTrue();
        JsonElement.DeepEquals(root.GetProperty("features")[1], rows[1]).Should().BeTrue();
        (root.TryGetProperty("crs", out var crs) ? crs.GetRawText() : null)
            .Should().Be(reference.TryGetProperty("crs", out var expected) ? expected.GetRawText() : null);
        _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal)).Should().ContainSingle();
        length.Should().Be(bytes.Length, "a bounded exact page has a known size before sending");
    }

    private static void AssertProjectedPage(JsonElement features, string projection)
    {
        features[0].GetProperty("id").GetString().Should().Be($"{ServiceName}.{TypeName}.1");
        var first = features[0].GetProperty("properties");
        var second = features[1].GetProperty("properties");
        if (projection == "&PROPERTYNAME=name")
        {
            first.TryGetProperty("observed", out _).Should().BeFalse();
            second.TryGetProperty("observed", out _).Should().BeFalse();
            return;
        }

        first.GetProperty("observed").GetString().Should().Be("2024-02-29T22:30:00Z");
        second.GetProperty("observed").GetString().Should().Be("2024-02-29T22:30:00.1234000Z");
    }

    private async Task SeedExactPageOverflowAsync()
    {
        var schema = _fixture.CurrentSchema!;
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            ALTER TABLE {SourceTable} ALTER COLUMN geom DROP NOT NULL;
            ALTER TABLE {SourceTable} ADD COLUMN observed timestamptz;
            UPDATE {SourceTable} SET observed = '2024-03-01T00:30:00+02:00' WHERE objectid = 1;
            UPDATE {SourceTable} SET observed = '2024-03-01T00:30:00.1234+02:00' WHERE objectid = 2;
            UPDATE {SourceTable} SET geom = ST_SetSRID(ST_MakePoint(10.123456789, 20.987654321), 4326)
            WHERE objectid = 1;
            UPDATE {SourceTable} SET geom = NULL WHERE objectid = 2;
            INSERT INTO {SourceTable} (objectid, name, geom)
            VALUES (3, repeat('x', 300000), ST_SetSRID(ST_MakePoint(10, 20), 4326));
            """;
        await command.ExecuteNonQueryAsync();
        var graph = BuildSourceTableGraph(schema);
        var resource = graph.Resources.Single();
        var observed = new MetadataV2Field { Name = "observed", Type = MetadataV2FieldType.TimestampOffset };
        var timed = resource with { SchemaFields = [.. resource.SchemaFields, observed] };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Resources = [timed] }, schema: schema);
    }

    [IntegrationTheory]
    [InlineData("application/json")]
    [InlineData("application/geo%2Bjson")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactPointPageWithGzip_PreservesEncodedLengthAndContents(string format)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ExactFeatureRequest}&COUNT=1&OUTPUTFORMAT={format}");
        request.Headers.AcceptEncoding.ParseAdd("gzip");
        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentEncoding.Should().Contain("gzip");
        var length = response.Content.Headers.ContentLength;
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (length.HasValue)
        {
            length.Should().Be(bytes.Length, "any announced length must describe the compressed bytes");
        }

        using var stream = new MemoryStream(bytes);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var page = await JsonDocument.ParseAsync(gzip);
        var root = page.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(2);
        root.GetProperty("numberReturned").GetInt32().Should().Be(1);
        root.GetProperty("features")[0].GetProperty("properties").GetProperty("name").GetString().Should().Be(Marker);
        root.GetProperty("links").EnumerateArray().Single().GetProperty("rel").GetString().Should().Be("next");
    }

    [IntegrationTheory]
    [InlineData("application/json")]
    [InlineData("application/geo%2Bjson")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactFirstViewportPage_ReadsOnceAndPreservesNextLink(string format)
    {
        using var listener = CaptureCommands();
        using var page = JsonDocument.Parse(await ReadAsync(
            $"{ExactFeatureRequest}&COUNT=1&BBOX=-21,-11,21,11&OUTPUTFORMAT={format}"));

        var root = page.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(2);
        root.GetProperty("numberReturned").GetInt32().Should().Be(1);
        var first = root.GetProperty("features")[0];
        first.GetProperty("id").GetString().Should().Be($"{ServiceName}.{TypeName}.1");
        first.GetProperty("properties").GetProperty("name").GetString().Should().Be(Marker);
        var position = first.GetProperty("geometry").GetProperty("coordinates");
        position[0].GetDouble().Should().Be(10);
        position[1].GetDouble().Should().Be(20);
        var next = root.GetProperty("links").EnumerateArray().Single();
        next.GetProperty("rel").GetString().Should().Be("next");
        var href = next.GetProperty("href").GetString()!;
        href.Should().Contain("STARTINDEX=1");
        _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Contain("COUNT(*) FROM matched");

        using var continuation = JsonDocument.Parse(await ReadAsync(href));
        var second = continuation.RootElement;
        second.GetProperty("numberMatched").GetInt64().Should().Be(2);
        second.GetProperty("features")[0].GetProperty("id").GetString().Should().Be($"{ServiceName}.{TypeName}.2");
        second.GetProperty("links").EnumerateArray().Single().GetProperty("rel").GetString().Should().Be("prev");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactShortFirstPage_UsesReturnedRowsForTotal()
    {
        using var listener = CaptureCommands();
        using var page = JsonDocument.Parse(await ReadAsync(
            $"{ExactFeatureRequest}&COUNT=100&OUTPUTFORMAT=application/json"));

        var root = page.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(2);
        root.GetProperty("numberReturned").GetInt32().Should().Be(2);
        root.TryGetProperty("links", out _).Should().BeFalse();
        _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().NotContainEquivalentOf("COUNT(");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactHits_ReadsOnlyCount()
    {
        using var listener = CaptureCommands();
        var root = XDocument.Parse(await ReadAsync(WindowQuery + "&RESULTTYPE=hits")).Root!;
        ((string?)root.Attribute("numberMatched")).Should().Be("1");
        ((string?)root.Attribute("numberReturned")).Should().Be("0");
        root.Elements().Should().BeEmpty();
        _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().ContainEquivalentOf("SELECT COUNT(*)::bigint FROM")
            .And.NotContainEquivalentOf("FROM matched");
    }
}
