// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ServiceSettingsEndpointsTests
{
    private const string SettingsCapsGetEndpoint = "GET /api/v1/admin/services/{serviceName}/settings-caps";
    private const string SettingsCapsPutEndpoint = "PUT /api/v1/admin/services/{serviceName}/settings-caps";

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    public async Task GetSettingsCaps_ExistingService_ReturnsOkWithCapsShape()
    {
        var response = await _client.GetAsync("/api/v1/admin/services/test/settings-caps");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag.Should().NotBeNull();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("serviceName").GetString().Should().Be("test");
        data.TryGetProperty("supportedFormats", out var formats).Should().BeTrue();
        formats.ValueKind.Should().Be(JsonValueKind.Array);
        data.TryGetProperty("supportsAttachments", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    public async Task GetSettingsCaps_UnknownService_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/api/v1/admin/services/no-such-service/settings-caps");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_ValidPatch_PersistsPreservesOmittedAndClearsBlankText()
    {
        var first = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest
        {
            MaxRecordCount = 500,
            DefaultRecordCount = 100,
            MaxFeaturesPerLayer = 250,
            QueryTimeoutMs = 15000,
            MaxEditsPerTransaction = 50,
            MaxPayloadBytes = 204800,
            SupportedFormats = [" json ", "geojson", "JSON"],
            DefaultFormat = " geojson ",
            DefaultTileMatrixSet = "WebMercatorQuad",
            SupportsAttachments = true,
            MaxAttachmentSizeBytes = 1048576,
        });
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest
        {
            DefaultFormat = "   ",
            MaxFeaturesPerLayer = 300,
        });
        second.StatusCode.Should().Be(HttpStatusCode.OK);

        var read = await _client.GetAsync("/api/v1/admin/services/test/settings-caps");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertPersistedSettingsCapsAsync(read);
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_InvalidValues_ReturnsBadRequest()
    {
        var zero = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxRecordCount = 0 });
        zero.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var negative = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxRecordCount = -1 });
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var zeroBytes = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxPayloadBytes = 0 });
        zeroBytes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var negativeBytes = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxPayloadBytes = -5 });
        negativeBytes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var negativeAttachment = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxAttachmentSizeBytes = -5 });
        negativeAttachment.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var defaultAboveMax = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest
        {
            MaxRecordCount = 10,
            DefaultRecordCount = 20,
        });
        defaultAboveMax.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var blankFormat = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest
        {
            SupportedFormats = ["json", " "],
        });
        blankFormat.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_DefaultAboveExistingMax_ReturnsBadRequest()
    {
        var seed = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { MaxRecordCount = 100 });
        seed.StatusCode.Should().Be(HttpStatusCode.OK);

        var invalid = await PutSettingsCapsAsync("test", new UpdateServiceSettingsCapsRequest { DefaultRecordCount = 200 });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_AboveServerCeilings_ReturnsBadRequest()
    {
        var requests = new[]
        {
            new UpdateServiceSettingsCapsRequest { MaxFeaturesPerLayer = int.MaxValue },
            new UpdateServiceSettingsCapsRequest { MaxRecordCount = 1_000_000 },
            new UpdateServiceSettingsCapsRequest { DefaultRecordCount = 1_000_000 },
            new UpdateServiceSettingsCapsRequest { QueryTimeoutMs = int.MaxValue },
            new UpdateServiceSettingsCapsRequest { MaxEditsPerTransaction = 1_000_000 },
            new UpdateServiceSettingsCapsRequest { MaxPayloadBytes = long.MaxValue },
            new UpdateServiceSettingsCapsRequest { MaxAttachmentSizeBytes = long.MaxValue },
        };

        foreach (var request in requests)
        {
            var response = await PutSettingsCapsAsync("test", request);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task SettingsCaps_UnauthenticatedOrReadOnlyKey_IsDenied()
    {
        using var anonymous = _fixture.CreateClient();
        (await anonymous.GetAsync("/api/v1/admin/services/test/settings-caps"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PutAsJsonAsync(
                "/api/v1/admin/services/test/settings-caps",
                new UpdateServiceSettingsCapsRequest { MaxRecordCount = 50 }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var readKey = await CreateReadOnlyAdminKeyAsync();
        using var readClient = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", readKey));
        (await readClient.GetAsync("/api/v1/admin/services/test/settings-caps"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await readClient.PutAsJsonAsync(
                "/api/v1/admin/services/test/settings-caps",
                new UpdateServiceSettingsCapsRequest { MaxRecordCount = 50 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private Task<HttpResponseMessage> PutSettingsCapsAsync(string serviceName, UpdateServiceSettingsCapsRequest request)
        => _client.PutAsJsonAsync($"/api/v1/admin/services/{serviceName}/settings-caps", request);

    private async Task AssertPersistedSettingsCapsAsync(HttpResponseMessage read)
    {
        using var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("maxRecordCount").GetInt32().Should().Be(500);
        data.GetProperty("defaultRecordCount").GetInt32().Should().Be(100);
        data.GetProperty("maxFeaturesPerLayer").GetInt32().Should().Be(300);
        data.GetProperty("queryTimeoutMs").GetInt32().Should().Be(15000);
        data.GetProperty("maxEditsPerTransaction").GetInt32().Should().Be(50);
        data.GetProperty("maxPayloadBytes").GetInt64().Should().Be(204800);
        data.GetProperty("supportedFormats").EnumerateArray().Select(static e => e.GetString())
            .Should().Equal("json", "geojson");
        (!data.TryGetProperty("defaultFormat", out var format) || format.ValueKind == JsonValueKind.Null)
            .Should().BeTrue("blank defaultFormat must clear the stored value to null");
        data.GetProperty("defaultTileMatrixSet").GetString().Should().Be("WebMercatorQuad");
        data.GetProperty("supportsAttachments").GetBoolean().Should().BeTrue();
        data.GetProperty("maxAttachmentSizeBytes").GetInt64().Should().Be(1048576);

        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        snapshot.Graph.Services
            .Where(static s => string.Equals(s.Metadata.Name, "test", StringComparison.OrdinalIgnoreCase))
            .Should().NotBeEmpty()
            .And.OnlyContain(static s => s.Settings != null && s.Settings.MaxFeaturesPerLayer == 300);
    }

    private async Task<string> CreateReadOnlyAdminKeyAsync()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/api-keys",
            new { name = "caps-read-only", permissions = new[] { "admin:read" } });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").GetProperty("key").GetString()!;
    }
}
