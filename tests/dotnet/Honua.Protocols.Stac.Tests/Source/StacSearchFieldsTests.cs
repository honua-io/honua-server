// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Collection("Database")]
[Protocol(TestProtocols.Stac)]
public sealed class StacSearchFieldsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("id,geometry")]
    [InlineData("id,bbox")]
    [InlineData("-geometry")]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithFields_ReturnsTheStoredIdAndDatetime(string fields)
    {
        var items = await SeedDatedItemsAsync();

        var projected = await SearchItemsAsync(items, items, $"&fields={Uri.EscapeDataString(fields)}");

        projected.Should().BeEquivalentTo(items);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithFieldsAndDeclaredIdField_ReturnsTheDeclaredId()
    {
        var items = await SeedDatedItemsAsync();
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            stacExtension: JsonSerializer.SerializeToElement(new { idField = "name" }));
        var declared = items.Select(item => item with { Id = item.Name }).ToArray();

        var projected = await SearchItemsAsync(items, declared, "&fields=id,geometry");

        projected.Should().BeEquivalentTo(declared);
    }

    private sealed record DatedItem(string Id, string Name, DateTimeOffset Datetime);

    private async Task<DatedItem[]> SeedDatedItemsAsync()
    {
        var runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        DatedItem[] items =
        [
            new($"dated-a-{runId}", $"dated name a {runId}", new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.Zero)),
            new($"dated-b-{runId}", $"dated name b {runId}", new DateTimeOffset(2022, 8, 9, 10, 11, 12, TimeSpan.Zero))
        ];
        foreach (var item in items)
        {
            var featureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, item.Name);
            await StampItemAsync(featureId, item);
        }

        return items;
    }

    private async Task<DatedItem[]> SearchItemsAsync(
        IReadOnlyList<DatedItem> seeded, IReadOnlyList<DatedItem> expected, string query)
    {
        var ids = string.Join(",", seeded.Select(item => Uri.EscapeDataString(item.Id)));
        using var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={WebAppFixture.TestLayerId}&ids={ids}{query}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        return json.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature =>
            {
                var id = feature.GetProperty("id").GetString()!;
                var datetime = feature.GetProperty("properties").GetProperty("datetime").GetDateTimeOffset();
                return expected.Single(item => item.Id == id) with { Datetime = datetime };
            })
            .ToArray();
    }

    private async Task StampItemAsync(long featureId, DatedItem item)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features
            SET attributes = attributes || jsonb_build_object('stac_id', @itemId, 'timestamp', @datetime)
            WHERE objectid = @featureId;
            """;
        command.Parameters.AddWithValue("itemId", item.Id);
        command.Parameters.AddWithValue("datetime", item.Datetime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("featureId", featureId);
        await command.ExecuteNonQueryAsync();
    }
}
