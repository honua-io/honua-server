// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
[Operation(Operations.Query)]
public sealed class PublishedLayerODataNumberTests(PublishedLayerScopeMatrixFixture fixture) : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    [IntegrationTheory]
    [Protocol(TestProtocols.ODataV4)]
    [Endpoint("GET /odata/Features({layerId})")]
    [InlineData("layer rows", "/odata/Features({layer})?$top=1000")]
    [InlineData("rows by layer filter", "/odata/Features?$filter=LayerId eq {layer}&$top=1000")]
    [InlineData("counted rows", "/odata/Features({layer})?$count=true&$top=1000")]
    [InlineData("search", "/odata/Features({layer})/$search?$search=scope")]
    public async Task LayerNumber_DatasetPublishedWithAndWithoutAFilter_IsTheOneThatLeadsToTheLayer(string surface, string url)
    {
        LayerNumbers(await ReadAsync(url, LayerView.Unfiltered)).Should().Equal([0], surface);
        LayerNumbers(await ReadAsync(url, LayerView.Filtered)).Should().Equal([PublishedLayerScopeMatrixFixture.FilteredIndex], surface);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.ODataV4)]
    [Endpoint("GET /odata/Layers({layerId})")]
    [InlineData(LayerView.Unfiltered, 0)]
    [InlineData(LayerView.Filtered, PublishedLayerScopeMatrixFixture.FilteredIndex)]
    public async Task LayerEntity_DatasetPublishedWithAndWithoutAFilter_HasTheNumberThatLeadsToTheLayer(LayerView view, int number)
    {
        using var layer = JsonDocument.Parse(await ReadAsync("/odata/Layers({layer})", view));

        layer.RootElement.GetProperty("Id").GetInt32().Should().Be(number);
    }

    private static int[] LayerNumbers(string body)
    {
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.GetProperty("value").EnumerateArray().Select(static row => row.GetProperty("LayerId").GetInt32()).Distinct()];
    }

    private async Task<string> ReadAsync(string template, LayerView view)
        => await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await fixture.App.CreateAdminClient().GetAsync(fixture.Address(template, view)));
}
