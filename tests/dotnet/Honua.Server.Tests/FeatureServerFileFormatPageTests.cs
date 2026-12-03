// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests;

[Collection("Database.CoreEndpoints")]
[Protocol(ProtocolNames.FeatureServer)]
public sealed class FeatureServerFileFormatPageTests
{
    [IntegrationTheory]
    [InlineData("parquet")]
    [InlineData("arrow")]
    [InlineData("fgb")]
    [InlineData("geobuf")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_FileFormatWithoutPagingOverDefaultPage_RefusesInsteadOfTruncating(string format)
        => await WithMoreFeaturesThanOnePageAsync(async client =>
        {
            await AssertRefusedAsTruncatedAsync(client, $"where=1%3D1&f={format}");

            using var page = await client.GetAsync(
                $"{QueryPath}?where=1%3D1&f={format}&resultOffset=0&resultRecordCount=100");
            page.EnsureSuccessStatusCode();
            page.Content.Headers.ContentType!.MediaType.Should().NotContain("json",
                "an explicitly paged request still receives its page");
        });

    [IntegrationTheory]
    [InlineData("parquet")]
    [InlineData("arrow")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_DistinctValuesFileWithoutPagingOverDefaultPage_RefusesInsteadOfTruncating(string format)
        => await WithMoreFeaturesThanOnePageAsync(client =>
            AssertRefusedAsTruncatedAsync(client, $"where=1%3D1&outFields=objectid&returnDistinctValues=true&f={format}"));

    private const string QueryPath = "/rest/services/test/FeatureServer/0/query";

    private static async Task WithMoreFeaturesThanOnePageAsync(Func<HttpClient, Task> assert)
    {
        var fixture = new WebAppFixture().ConfigureServices(services =>
            services.PostConfigure<LimitsOptions>(options => options.Query.DefaultRecordCount = 100));
        await fixture.InitializeAsync();
        try
        {
            await fixture.EnsureLargeTestDatasetAsync();
            await assert(fixture.Client);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task AssertRefusedAsTruncatedAsync(HttpClient client, string queryString)
    {
        using var refused = await client.GetAsync($"{QueryPath}?{queryString}");
        refused.Content.Headers.ContentType!.MediaType.Should().Contain("json");
        using var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        var envelope = error.RootElement.GetProperty("error");
        envelope.GetProperty("code").GetInt32().Should().Be(400);
        envelope.GetRawText().Should().Contain("more than 100 features")
            .And.Contain("resultOffset")
            .And.Contain("/api/v1/admin/services/test/layers/0/export");
    }
}
