// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerDistinctFilePageTests
{
    [IntegrationTheory]
    [InlineData("parquet")]
    [InlineData("arrow")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task Query_UnpagedFileFormatWithReturnDistinctValuesAndNoOutFields_RefusesTruncation(string format)
    {
        await using var fixture = new WebAppFixture()
            .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, configBuilder) =>
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Limits:Query:DefaultRecordCount"] = "100",
                    ["Limits:Query:MaxRecordCount"] = "100"
                })));
        await fixture.InitializeAsync();
        await fixture.EnsureLargeTestDatasetAsync();

        var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?where=1%3D1&f={format}&returnDistinctValues=true");

        await response.AssertGeoServicesErrorAsync(400);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Result exceeds one page");
    }
}
