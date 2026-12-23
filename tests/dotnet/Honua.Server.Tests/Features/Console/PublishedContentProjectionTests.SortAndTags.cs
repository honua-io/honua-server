// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Console.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Console;

public sealed partial class PublishedContentProjectionTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/search")]
    public async Task ListContent_TagFilterAndSearch_MatchesTagsCaseInsensitively()
    {
        await SeedCatalogItemAsync(new() { Id = "map-alpha", ItemType = ConsoleContentItemType.Map, Title = "Alpha Map", Tags = ["Flood", "Coastal"] });
        await SeedCatalogItemAsync(new() { Id = "dash-beta", ItemType = ConsoleContentItemType.Dashboard, Title = "Beta Board", Tags = ["Transit"] });
        await SeedCatalogItemAsync(new() { Id = "rpt-gamma", ItemType = ConsoleContentItemType.Report, Title = "Gamma Report", Tags = ["flooding"] });

        using var exact = await ReadContentAsync("?tag=flood");
        var exactIds = ReadIds(exact);
        Assert.Equal(["map-alpha"], exactIds);

        using var search = await ReadContentAsync("/search?q=TRANSIT");
        Assert.Equal(["dash-beta"], ReadIds(search));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    public async Task ListContent_SortAndCursor_OrdersDeterministicallyAndRejectsMismatchedCursor()
    {
        // CreateAsync stamps UpdatedAt from TimeProvider.System, so separate creations establish oldest -> newest order.
        await SeedCatalogItemAsync(new() { Id = "item-b", ItemType = ConsoleContentItemType.Map, Title = "Bravo", Tags = ["sort-test"] });
        await Task.Delay(15);
        await SeedCatalogItemAsync(new() { Id = "item-c", ItemType = ConsoleContentItemType.Map, Title = "Bravo", Tags = ["sort-test"] });
        await Task.Delay(15);
        await SeedCatalogItemAsync(new() { Id = "item-a", ItemType = ConsoleContentItemType.Map, Title = "Alpha", Tags = ["sort-test"] });

        using var titleAsc = await ReadContentAsync("?tag=sort-test&sort=title:asc");
        Assert.Equal(["item-a", "item-b", "item-c"], ReadIds(titleAsc));

        using var titleDesc = await ReadContentAsync("?tag=sort-test&sort=title:desc");
        Assert.Equal(["item-b", "item-c", "item-a"], ReadIds(titleDesc));

        using var modDesc = await ReadContentAsync("?tag=sort-test&sort=modified:desc");
        Assert.Equal(["item-a", "item-c", "item-b"], ReadIds(modDesc));

        using var modAsc = await ReadContentAsync("?tag=sort-test&sort=modified:asc");
        Assert.Equal(["item-b", "item-c", "item-a"], ReadIds(modAsc));

        using var page1 = await ReadContentAsync("?tag=sort-test&sort=modified:desc&limit=2");
        Assert.Equal(["item-a", "item-c"], ReadIds(page1));
        var cursor = page1.RootElement.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        using var page2 = await ReadContentAsync($"?tag=sort-test&sort=modified:desc&limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        Assert.Equal(["item-b"], ReadIds(page2));

        using var mismatch = await _admin.GetAsync($"/api/v1/console/content?tag=sort-test&sort=title:asc&cursor={Uri.EscapeDataString(cursor!)}");
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        using var unknownSort = await _admin.GetAsync("/api/v1/console/content?sort=nonsense");
        Assert.Equal(HttpStatusCode.BadRequest, unknownSort.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    public async Task ListContent_TypeCounts_ReflectCurrentFilterAcrossItemTypes()
    {
        await SeedCatalogItemAsync(new() { Id = "cnt-map-1", ItemType = ConsoleContentItemType.Map, Title = "Map One", Tags = ["counts-tag"] });
        await SeedCatalogItemAsync(new() { Id = "cnt-map-2", ItemType = ConsoleContentItemType.Map, Title = "Map Two", Tags = ["counts-tag"] });
        await SeedCatalogItemAsync(new() { Id = "cnt-dash-1", ItemType = ConsoleContentItemType.Dashboard, Title = "Dash One", Tags = ["counts-tag"] });
        await SeedCatalogItemAsync(new() { Id = "cnt-other", ItemType = ConsoleContentItemType.Report, Title = "Other Report", Tags = ["unrelated"] });

        using var filtered = await ReadContentAsync("?tag=counts-tag&itemType=map");
        Assert.Equal(2, filtered.RootElement.GetProperty("total").GetInt32());
        var counts = filtered.RootElement.GetProperty("typeCounts");
        Assert.Equal(2, counts.GetProperty("map").GetInt32());
        Assert.Equal(1, counts.GetProperty("dashboard").GetInt32());
        Assert.False(counts.TryGetProperty("report", out _));
    }

    private sealed record SeedItem
    {
        public required string Id { get; init; }
        public required ConsoleContentItemType ItemType { get; init; }
        public required string Title { get; init; }
        public required string[] Tags { get; init; }
    }

    private async Task SeedCatalogItemAsync(SeedItem item)
    {
        var store = _fixture.Services.GetRequiredService<Honua.Server.Features.Console.Services.IAuthoredConsoleContent>();
        await store.CreateAsync(new ConsoleContentItem
        {
            Id = item.Id,
            Name = item.Id,
            Title = item.Title,
            ItemType = item.ItemType,
            Tags = item.Tags,
            Visibility = ConsoleVisibility.Organization,
            OwnerId = "owner-1",
        });
    }

    private static string[] ReadIds(JsonDocument document) =>
        document.RootElement.GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToArray();
}
