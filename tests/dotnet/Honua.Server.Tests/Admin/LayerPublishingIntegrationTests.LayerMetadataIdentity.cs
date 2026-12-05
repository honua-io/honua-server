// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

// Layer metadata addresses a layer by its service index and names the storage layer id that
// tile operations and Exports use where no service is given.
public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task GetLayerMetadata_ReturnsServiceNameAndStorageLayerId()
    {
        var published = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Metadata identity"));
        _layerId = published.StorageLayerId;

        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{published.ServiceLayerIndex}/metadata");

        var payload = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(payload);
        using var document = JsonDocument.Parse(payload);
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("serviceLayerIndex").GetInt32().Should().Be(published.ServiceLayerIndex!.Value);
        data.GetProperty("serviceName").GetString().Should().Be(_serviceName);
        data.GetProperty("storageLayerId").GetInt32().Should().Be(published.StorageLayerId);
    }
}
