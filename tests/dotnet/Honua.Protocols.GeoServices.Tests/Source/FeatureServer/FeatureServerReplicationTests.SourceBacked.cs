// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerReplicationTests
{
    [IntegrationTheory]
    [InlineData("0")]
    [InlineData(null)]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_SourceBackedLayer_IsRefusedNamingTheLayer(string? layers)
    {
        await using var fixture = new WebAppFixture().WithTestLicense(Honua.Core.Features.Licensing.Domain.HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
        MarkTestLayerSourceBacked(fixture);
        var form = new Dictionary<string, string>
        {
            ["replicaName"] = "SourceBackedReplica",
            ["syncModel"] = "perReplica",
            ["f"] = "json"
        };
        if (layers is not null)
        {
            form["layers"] = layers;
        }

        using var payload = new FormUrlEncodedContent(form);
        using var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica", payload);
        var body = await response.Content.ReadAsStringAsync();

        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("replicaID", out _).Should().BeFalse(body);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be((int)HttpStatusCode.BadRequest, body);
        body.Should().Contain($"Layer {WebAppFixture.TestLayerId} is published from a table in a connected database");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task Metadata_SourceBackedLayer_DoesNotAdvertiseSync()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(Honua.Core.Features.Licensing.Domain.HonuaEdition.Pro);
        await fixture.InitializeAsync();
        fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
        var layerPath = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json";
        var servicePath = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json";
        (await ReadMetadataAsync(fixture, layerPath)).GetProperty("capabilities").GetString().Should().Contain("Sync");

        MarkTestLayerSourceBacked(fixture);

        (await ReadMetadataAsync(fixture, layerPath)).GetProperty("capabilities").GetString().Should().NotContain("Sync");
        (await ReadMetadataAsync(fixture, servicePath)).GetProperty("syncEnabled").GetBoolean().Should().BeFalse();
    }

    private static async Task<JsonElement> ReadMetadataAsync(WebAppFixture fixture, string path)
    {
        using var response = await fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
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
        }, schema: fixture.CurrentSchema);
    }
}
