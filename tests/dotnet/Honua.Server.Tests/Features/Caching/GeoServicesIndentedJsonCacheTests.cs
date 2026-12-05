// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Admin.LayerSettingsTestHost;

namespace Honua.Server.Tests.Features.Caching;

[Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
[Operation(Operations.Metadata)]
public sealed class GeoServicesIndentedJsonCacheTests
{
    private const string IndentedProperty = "\n  \"";

    [IntegrationTheory]
    [InlineData("FeatureServer")]
    [InlineData("FeatureServer/0")]
    [InlineData("MapServer")]
    [InlineData("MapServer/0")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task Metadata_PjsonIsIndented_AndTheCompactDocumentStaysCompact(string resource)
    {
        await using var fixture = await StartAsync(Graph());
        using var client = fixture.CreateClient();
        var path = $"/rest/services/{ServiceName}/{resource}";

        var compact = await client.GetStringAsync($"{path}?f=json");
        var indented = await client.GetStringAsync($"{path}?f=pjson");
        var compactAgain = await client.GetStringAsync($"{path}?f=json");

        compact.Should().NotContain(IndentedProperty);
        indented.Should().Contain(IndentedProperty);
        compactAgain.Should().Be(compact);
    }
}
