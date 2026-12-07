// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataKeysetPagingEndpointTests : IAsyncLifetime
{
    private const int TestLayerId = 0;
    private const int SeededFeatureCount = 15;
    private const int MaxPageSize = 4;
    private const int MaxOffset = 5;

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("OData:MaxPageSize", MaxPageSize.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Limits:Query:MaxOffset", MaxOffset.ToString(CultureInfo.InvariantCulture));
        });

    public async Task InitializeAsync()
    {
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("?$top=5000")]
    [InlineData("?$count=true")]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId}) follow nextLink past MaxOffset")]
    public async Task NextLink_DefaultOrderPastMaxOffset_ReachesEveryFeature(string query)
    {
        var pages = await FollowAsync($"/odata/Features({TestLayerId}){query}");

        var ids = pages.SelectMany(page => page.Ids).ToList();
        ids.Should().HaveCount(SeededFeatureCount).And.OnlyHaveUniqueItems().And.BeInAscendingOrder();
        pages.Should().HaveCount(4);
        pages.Take(3).Should().OnlyContain(page => page.NextLink!.Contains("$skiptoken=", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId}) keyset nextLink count")]
    public async Task NextLink_WithCount_FirstPageReportsTotal()
    {
        using var response = await _fixture.Client.GetAsync($"/odata/Features({TestLayerId})?$count=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("@odata.count").GetInt64().Should().Be(SeededFeatureCount);
    }

    [IntegrationTest]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId})?$skiptoken={keyset}&$orderby=...")]
    public async Task KeysetToken_WithChangedOrderBy_ReturnsBadRequest()
    {
        var pages = await FollowAsync($"/odata/Features({TestLayerId})", maxPages: 1);
        var nextLink = ToRelative(pages[0].NextLink!);

        using var response = await _fixture.Client.GetAsync(nextLink + "&$orderby=name");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<List<(List<long> Ids, string? NextLink)>> FollowAsync(string relativePath, int maxPages = 20)
    {
        var pages = new List<(List<long> Ids, string? NextLink)>();
        string? current = relativePath;
        while (current != null && pages.Count < maxPages)
        {
            using var response = await _fixture.Client.GetAsync(current);
            response.StatusCode.Should().Be(HttpStatusCode.OK, current);

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var ids = document.RootElement.GetProperty("value").EnumerateArray()
                .Select(item => item.GetProperty("ObjectId").GetInt64())
                .ToList();
            var nextLink = document.RootElement.TryGetProperty("@odata.nextLink", out var link)
                ? link.GetString()
                : null;
            pages.Add((ids, nextLink));
            current = nextLink == null ? null : ToRelative(nextLink);
        }

        return pages;
    }

    private static string ToRelative(string url)
    {
        var uri = new Uri(url, UriKind.RelativeOrAbsolute);
        return uri.IsAbsoluteUri ? uri.PathAndQuery : url;
    }
}
