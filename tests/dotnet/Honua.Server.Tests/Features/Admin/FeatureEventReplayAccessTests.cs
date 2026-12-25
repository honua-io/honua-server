// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

// Replay hands an administrator every recorded change. Any other key receives the changes of the layers it may
// read, with the rows and fields a query of those layers would give it.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public sealed partial class FeatureEventReplayAccessTests : IAsyncLifetime
{
    private const int LayerId = WebAppFixture.TestLayerId;
    private const int OtherLayerId = 1;
    private const string ReadLayer = $"read:{WebAppFixture.TestServiceId}/Test Layer";
    private const string InsideRow = "inside-row";
    private const string OutsideRow = "outside-row";
    private const string HiddenNote = "hidden-note";
    private const string MaskedField = "description";

    private readonly WebAppFixture _app = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Enterprise)
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        })
        .UsePrivateDatabase();
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _app.InitializeAsync();
        _admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        _app.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _app.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_KeyWithoutReadGrant_IsRefused(string adminGrant)
    {
        await AddAsync(LayerId, InsideRow);
        using var key = await CreateKeyClientAsync(adminGrant);

        using var response = await key.GetAsync(ReplayPath(cursor: 0, limit: 1000));

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(InsideRow);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        (await ReplayAllAsync(_admin)).Should().Contain(change => NameOf(change) == InsideRow);
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_KeyWithReadGrant_ReceivesTheChangesOfThatLayerAcrossPages(string adminGrant)
    {
        await AddAsync(LayerId, "first");
        await AddAsync(OtherLayerId, OutsideRow);
        await AddAsync(OtherLayerId, OutsideRow);
        await AddAsync(LayerId, "second");
        using var key = await CreateKeyClientAsync(adminGrant, ReadLayer);

        var changes = await ReplayAllAsync(key, limit: 1);

        changes.Select(NameOf).Should().ContainInOrder("first", "second");
        changes.Should().OnlyContain(static change => change.GetProperty("LayerId").GetInt32() == LayerId);
        changes.Where(static change => NameOf(change) is "first" or "second")
            .Should().OnlyContain(static change => change.GetProperty("GeometryJson").ValueKind == JsonValueKind.String);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_KeyWithReadGrant_AppliesTheRowFilterAndFieldMaskOfTheLayer()
    {
        var inside = await AddAsync(LayerId, InsideRow);
        var outside = await AddAsync(LayerId, OutsideRow);
        foreach (var objectId in new[] { inside, outside })
        {
            await EditAsync(LayerId, ("updates", $$$"""[{"attributes":{"objectid":{{{objectId}}},"{{{MaskedField}}}":"{{{HiddenNote}}}-changed"}}]"""));
            await EditAsync(LayerId, ("deletes", $"{objectId}"));
        }

        await RestrictLayerAsync();
        using var key = await CreateKeyClientAsync("admin:read", ReadLayer);

        var readable = (await ReplayAllAsync(key, limit: 2)).Where(change => IdOf(change) == inside || IdOf(change) == outside).ToArray();
        var recorded = (await ReplayAllAsync(_admin)).Where(change => IdOf(change) == inside || IdOf(change) == outside).ToArray();

        readable.Select(static change => (IdOf(change), change.GetProperty("Operation").GetString()))
            .Should().Equal((inside, "insert"), (inside, "update"), (inside, "delete"));
        readable.Should().OnlyContain(static change => NameOf(change) == InsideRow);
        readable.Should().OnlyContain(static change => !change.GetRawText().Contains(HiddenNote, StringComparison.Ordinal)
            && !change.GetRawText().Contains(MaskedField, StringComparison.Ordinal));
        recorded.Should().HaveCount(6);
        recorded.Should().OnlyContain(static change => change.GetRawText().Contains(HiddenNote, StringComparison.Ordinal));
    }

    private async Task RestrictLayerAsync()
    {
        _app.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer.LayerIndex == LayerId
                && layer.ResourceId.StartsWith("res-layer-", StringComparison.Ordinal)
                    ? layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name = '{InsideRow}'" } }
                    : layer)],
        });
        using var created = await _admin.PostAsJsonAsync(
            "/api/v1/admin/field-mask-policies",
            new { role = "*", service = "*", layer = "Test Layer", attribute = MaskedField });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    private async Task<long> AddAsync(int layerId, string name, string service = WebAppFixture.TestServiceId)
    {
        var edits = $$$"""[{"attributes":{"name":"{{{name}}}","{{{MaskedField}}}":"{{{HiddenNote}}}"},"geometry":{"x":-122.5,"y":37.5,"spatialReference":{"wkid":4326} } }]""";
        var results = await EditAsync(layerId, ("adds", edits), service);
        return results.GetProperty("addResults")[0].GetProperty("objectId").GetInt64();
    }

    private async Task<JsonElement> EditAsync(
        int layerId, (string Kind, string Edits) change, string service = WebAppFixture.TestServiceId)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", [change.Kind] = change.Edits });
        using var response = await _admin.PostAsync(
            $"/rest/services/{service}/FeatureServer/{layerId}/applyEdits", form);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"success\":true").And.NotContain("\"success\":false");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private Task<HttpClient> CreateKeyClientAsync(params string[] permissions)
        => CreateNamedKeyClientAsync("replay-reader", permissions);

    private async Task<HttpClient> CreateNamedKeyClientAsync(string name, params string[] permissions)
    {
        using var response = await _admin.PostAsJsonAsync(
            "/api/v1/admin/api-keys", new CreateAdminApiKeyRequest { Name = name, Permissions = permissions });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var json = JsonDocument.Parse(body);
        return ApiKeyClient(json.RootElement.GetProperty("data").GetProperty("key").GetString()!);
    }

    private HttpClient ApiKeyClient(string key)
        => _app.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key));

    // Follows NextCursor for as long as the server says there is more.
    private static async Task<List<JsonElement>> ReplayAllAsync(HttpClient client, int limit = 1000)
    {
        var changes = new List<JsonElement>();
        var cursor = 0L;
        while (true)
        {
            using var response = await client.GetAsync(ReplayPath(cursor, limit));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            changes.AddRange(json.RootElement.GetProperty("Events").EnumerateArray().Select(static change => change.Clone()));
            if (!json.RootElement.GetProperty("HasMore").GetBoolean())
            {
                return changes;
            }

            var next = json.RootElement.GetProperty("NextCursor").GetInt64();
            next.Should().BeGreaterThan(cursor, "every page moves the cursor forward");
            cursor = next;
        }
    }

    private static string ReplayPath(long cursor, int limit)
        => $"/api/v1/admin/feature-events/replay?cursor={cursor}&limit={limit}";

    private static long IdOf(JsonElement change) => change.GetProperty("ObjectId").GetInt64();

    private static string? NameOf(JsonElement change)
    {
        using var properties = JsonDocument.Parse(change.GetProperty("PropertiesJson").GetString()!);
        return properties.RootElement.GetProperty("name").GetString();
    }
}
