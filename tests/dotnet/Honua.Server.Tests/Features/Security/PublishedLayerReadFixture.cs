// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Security;

// One dataset published by two services, each publication with a filter of its own. The published row lies in the
// western half of the extent and the row of the other publication in the eastern half.
public sealed class PublishedLayerReadFixture : IAsyncLifetime
{
    public const int RelatedLayerId = 1;
    public const string Extent = "-123,37,-122,38";
    public const string PublishedRow = "published-row";
    public const string OtherRow = "other-row";
    public const string PublishedChild = "published-child";
    public const string OtherChild = "other-child";
    public const string OtherServiceName = "other-publication";
    public const string West = "west";
    public const string East = "east";
    public const string OtherLayerSuffix = "-other";
    private const string OtherServiceId = "svc-other-publication";

    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .OverrideConfiguration(new Dictionary<string, string?>
        {
            ["DataEnrichment:Datasets:0:Key"] = "related",
            ["DataEnrichment:Datasets:0:DisplayName"] = "Related",
            ["DataEnrichment:Datasets:0:Category"] = "boundary",
            ["DataEnrichment:Datasets:0:LayerId"] = "1",
            ["DataEnrichment:Datasets:0:Predicate"] = "intersects",
        });

    public long PublishedId { get; private set; }

    public long OtherId { get; private set; }

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        PublishedId = await InsertAsync(WebAppFixture.TestLayerId, -122.75, new() { ["name"] = PublishedRow });
        OtherId = await InsertAsync(WebAppFixture.TestLayerId, -122.25, new() { ["name"] = OtherRow });
        foreach (var origin in new[] { PublishedId, OtherId })
        {
            await InsertAsync(RelatedLayerId, -122.75, new() { ["name"] = PublishedChild, ["related_id"] = origin });
            await InsertAsync(RelatedLayerId, -122.75, new() { ["name"] = OtherChild, ["related_id"] = origin });
        }

        await InsertAsync(RelatedLayerId, -122.25, new() { ["name"] = OtherChild });
        App.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
        App.MutateV2Graph(PublishTwice);
    }

    public Task DisposeAsync() => App.DisposeAsync();

    public async Task<long> InsertAsync(int layerId, double longitude, Dictionary<string, object?> attributes)
    {
        await using var connection = await App.Postgres.GetConnectionAsync(App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(@longitude, 37.5), 4326), @attributes::jsonb)
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("longitude", longitude);
        command.Parameters.AddWithValue("attributes", JsonSerializer.Serialize(attributes));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public Task<string?> ReadNameAsync(long objectId) => ReadAttributeAsync(objectId, "name");

    public Task<string?> ReadDescriptionAsync(long objectId) => ReadAttributeAsync(objectId, "description");

    private async Task<string?> ReadAttributeAsync(long objectId, string attribute)
    {
        await using var connection = await App.Postgres.GetConnectionAsync(App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>@attribute FROM features WHERE objectid = @objectId;";
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("attribute", attribute);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task<JsonElement> GetJsonAsync(string path) => await ReadJsonAsync(await App.Client.GetAsync(path));

    public async Task<JsonElement> PostJsonAsync(string path, object body)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await ReadJsonAsync(await App.Client.PostAsync(path, content));
    }

    public async Task<JsonElement> PostFormAsync(string path, Dictionary<string, string> form)
    {
        using var content = new FormUrlEncodedContent(form);
        return await ReadJsonAsync(await App.Client.PostAsync(path, content));
    }

    internal async Task<McpToolsCallResult> InvokeToolAsync(IMcpTool tool, object arguments)
    {
        using var scope = App.Services.CreateScope();
        _ = new SchemaContext { CurrentSchema = App.CurrentSchema };
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, "published-layer-reader"),
                    new Claim("permission", $"read:{WebAppFixture.TestServiceId}"),
                ],
                "ApiKey")),
        };
        var result = await tool.InvokeAsync(context, JsonSerializer.SerializeToElement(arguments), CancellationToken.None);
        result.IsError.Should().BeFalse(result.StructuredContent?.ToString());
        return result;
    }

    // A publication that names its storage binding is read through the reader bound to it, not the injected store.
    public IDisposable NameStorageBindings()
    {
        var snapshot = App.GetCurrentV2GraphSnapshot();
        var original = snapshot.Graph.Publications;
        App.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(layer => layer with
            {
                StorageBindingId = snapshot.ResolveStorageBinding(layer)?.Metadata.Id,
            })],
        });
        return new RestoredPublications(this, original);
    }

    private sealed class RestoredPublications(PublishedLayerReadFixture fixture, IReadOnlyList<MetadataV2Layer> original) : IDisposable
    {
        public void Dispose() => fixture.App.MutateV2Graph(graph => graph with { Publications = original });
    }

    public static void ShouldDrawPublishedRowOnly(byte[] png) => ShouldDraw(png, West);

    public static void ShouldDraw(byte[] png, params string[] halves)
    {
        using var image = SKBitmap.Decode(png);
        image.Should().NotBeNull(Encoding.UTF8.GetString(png));
        var drawn = new[] { (Half: West, From: 0), (Half: East, From: image!.Width / 2) }
            .Where(half => DrawnPixels.Count(image, half.From, half.From + image.Width / 2) > 0)
            .Select(static half => half.Half);
        drawn.Should().Equal(halves, "each published row lies in one half of the image");
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(body);
            using var json = JsonDocument.Parse(body);
            json.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
            return json.RootElement.Clone();
        }
    }

    private static MetadataV2Graph PublishTwice(MetadataV2Graph graph)
    {
        // The test graph serves each protocol family from a service of its own, all under one public name.
        var published = graph.Publications
            .Where(static layer => layer.LayerIndex is WebAppFixture.TestLayerId or RelatedLayerId && layer.ResourceId.StartsWith("res-layer-", StringComparison.Ordinal))
            .ToArray();
        var service = graph.Services.Single(static candidate => candidate.Metadata.Id == "svc-test");
        var others = published.Where(layer => layer.ServiceId == service.Metadata.Id).Select(layer => layer with
        {
            Metadata = layer.Metadata with { Id = layer.Metadata.Id + OtherLayerSuffix },
            ServiceId = OtherServiceId,
            IsPrimary = false,
            PermanentFilter = NameFilter(layer, OtherRow, OtherChild),
        });
        return graph with
        {
            Services =
            [
                .. graph.Services,
                service with { Metadata = service.Metadata with { Id = OtherServiceId, Name = OtherServiceName } },
            ],
            Publications =
            [
                .. published.Select(static layer => layer with
                {
                    IsPrimary = true,
                    PermanentFilter = NameFilter(layer, PublishedRow, PublishedChild),
                }),
                .. others,
            ],
        };
    }

    private static MetadataV2PermanentFilter NameFilter(MetadataV2Layer layer, string row, string child)
        => new() { Expression = $"name = '{(layer.LayerIndex == RelatedLayerId ? child : row)}'" };
}
