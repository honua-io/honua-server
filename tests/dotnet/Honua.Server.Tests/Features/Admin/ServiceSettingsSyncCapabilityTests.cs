// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class ServiceSettingsSyncCapabilityTests
{
    private const string SettingsCapsGetEndpoint = "GET /api/v1/admin/services/{serviceName}/settings-caps";
    private const string SettingsCapsPutEndpoint = "PUT /api/v1/admin/services/{serviceName}/settings-caps";

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    [Endpoint(SettingsCapsPutEndpoint)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task UpdateSettingsCaps_EnableSync_AllowsCreateReplicaAndAdvertisesSync()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query"]);
        using var admin = fixture.CreateAdminClient();

        using var beforeCreate = await CreateReplicaAsync(fixture.Client, "BeforeSyncEnabled");
        var beforeBody = await beforeCreate.Content.ReadAsStringAsync();
        beforeBody.Should().Contain("must declare the Sync capability");

        using var enableResponse = await admin.PutAsJsonAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps",
            new UpdateServiceSettingsCapsRequest { SyncEnabled = true });
        enableResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var enableDoc = JsonDocument.Parse(await enableResponse.Content.ReadAsStringAsync()))
        {
            enableDoc.RootElement.GetProperty("data").GetProperty("syncEnabled").GetBoolean().Should().BeTrue();
        }

        using var getResponse = await admin.GetAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var getDoc = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync()))
        {
            getDoc.RootElement.GetProperty("data").GetProperty("syncEnabled").GetBoolean().Should().BeTrue();
        }

        using var metadataResponse = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json");
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var metadataDoc = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync()))
        {
            metadataDoc.RootElement.GetProperty("syncEnabled").GetBoolean().Should().BeTrue();
            metadataDoc.RootElement.GetProperty("capabilities").GetString().Should().Contain("Sync");
        }

        using var createResponse = await CreateReplicaAsync(fixture.Client, "AfterSyncEnabled");
        var createBody = await createResponse.Content.ReadAsStringAsync();
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var createDoc = JsonDocument.Parse(createBody);
        createDoc.RootElement.TryGetProperty("replicaID", out var replicaId).Should().BeTrue(createBody);
        replicaId.GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsGetEndpoint)]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_EnableSyncOnSourceBackedLayer_IsRefusedNamingLayer()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query"]);
        MarkTestLayerSourceBacked(fixture);
        using var admin = fixture.CreateAdminClient();

        using var response = await admin.PutAsJsonAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps",
            new UpdateServiceSettingsCapsRequest { SyncEnabled = true });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain($"Layer {WebAppFixture.TestLayerId}");
        body.Should().Contain("cannot be replicated");

        using var read = await admin.GetAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        using var readDoc = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        readDoc.RootElement.GetProperty("data").GetProperty("syncEnabled").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsPutEndpoint)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task UpdateSettingsCaps_DisableSync_RemovesSyncAndPreservesOtherCapabilities()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
        using var admin = fixture.CreateAdminClient();

        using var disableResponse = await admin.PutAsJsonAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps",
            new UpdateServiceSettingsCapsRequest { SyncEnabled = false });
        disableResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var disableDoc = JsonDocument.Parse(await disableResponse.Content.ReadAsStringAsync()))
        {
            disableDoc.RootElement.GetProperty("data").GetProperty("syncEnabled").GetBoolean().Should().BeFalse();
        }

        var service = fixture.GetCurrentV2GraphSnapshot().Graph.Services
            .First(s => string.Equals(s.Metadata.Name, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase));
        service.Options["capabilities"].EnumerateArray().Select(static e => e.GetString())
            .Should().Equal("Query", "Create", "Update", "Delete");

        using var createResponse = await CreateReplicaAsync(fixture.Client, "AfterSyncDisabled");
        var body = await createResponse.Content.ReadAsStringAsync();
        body.Should().Contain("must declare the Sync capability");
    }

    [IntegrationTest]
    [Endpoint(SettingsCapsPutEndpoint)]
    public async Task UpdateSettingsCaps_DisableSyncOnSourceBackedService_Succeeds()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);
        MarkTestLayerSourceBacked(fixture);
        using var admin = fixture.CreateAdminClient();

        using var disableResponse = await admin.PutAsJsonAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/settings-caps",
            new UpdateServiceSettingsCapsRequest { SyncEnabled = false });

        disableResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var disableDoc = JsonDocument.Parse(await disableResponse.Content.ReadAsStringAsync());
        disableDoc.RootElement.GetProperty("data").GetProperty("syncEnabled").GetBoolean().Should().BeFalse();
    }

    private static Task<HttpResponseMessage> CreateReplicaAsync(HttpClient client, string replicaName)
    {
        var form = new Dictionary<string, string>
        {
            ["replicaName"] = replicaName,
            ["layers"] = WebAppFixture.TestLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["syncModel"] = "perReplica",
            ["f"] = "json"
        };
        return client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            new FormUrlEncodedContent(form));
    }

    private static void MarkTestLayerSourceBacked(WebAppFixture fixture)
    {
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var resourceIds = snapshot.Graph.Publications
            .Where(publication => publication.LayerIndex == WebAppFixture.TestLayerId)
            .Select(publication => publication.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        resourceIds.Should().NotBeEmpty();
        var sourceBacked = JsonElement.Parse("true");
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            StorageBindings = snapshot.Graph.StorageBindings.Select(binding => resourceIds.Contains(binding.ResourceId)
                ? binding with
                {
                    Options = new Dictionary<string, JsonElement>(binding.Options, StringComparer.Ordinal)
                    {
                        [FeatureStorageMapping.SourceBackedOption] = sourceBacked
                    }
                }
                : binding).ToArray()
        });
    }
}
