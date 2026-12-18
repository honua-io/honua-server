// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class WfsWmsStorageBoundReadTests
{
    private const string ExactFeatureRequest =
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}";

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
