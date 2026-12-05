// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests;

// A service-level applyEdits that omits rollbackOnFailure (default true) writes every layer in one transaction.
public sealed partial class FeatureServerEndpointTests
{
    private const int SecondTestLayerId = 1;

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ApplyEdits_ServiceLevelTwoLayersWithDefaultRollback_CommitsBothLayers()
    {
        await UseIsolatedApplicationAsync();
        var existingId = await _fixture.InsertFeatureAsync(SecondTestLayerId, "two-layer-before");

        var results = await PostServiceEditsAsync(TwoLayerEdits("two-layer-commit", existingId));

        results.Select(static layer => layer.Id).Should().Equal(TestLayerId, SecondTestLayerId);
        results[0].AddResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        results[1].UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        (await _fixture.CountStoredFeaturesByNameAsync(TestLayerId, "two-layer-commit")).Should().Be(1);
        (await _fixture.ReadStoredFeatureNameAsync(SecondTestLayerId, existingId)).Should().Be("two-layer-commit");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ApplyEdits_ServiceLevelTwoLayersWithDefaultRollback_FailingSecondLayerRollsBackFirstLayer()
    {
        await UseIsolatedApplicationAsync();
        const long missingObjectId = 999_999_999;

        var results = await PostServiceEditsAsync(TwoLayerEdits("two-layer-rollback", missingObjectId));

        var rolledBackAdd = results[0].AddResults.Should().ContainSingle().Subject;
        rolledBackAdd.Success.Should().BeFalse();
        rolledBackAdd.Error!.Code.Should().Be(GeoServicesEditErrorCodes.OperationRolledBack);
        results[1].UpdateResults.Should().ContainSingle().Which.Success.Should().BeFalse();
        (await _fixture.CountStoredFeaturesByNameAsync(TestLayerId, "two-layer-rollback")).Should().Be(0);
    }

    private static string TwoLayerEdits(string name, long secondLayerObjectId) => $$$"""
        [
          {"id":{{{TestLayerId}}},"adds":[{"attributes":{"name":"{{{name}}}"},"geometry":{"x":-122.41,"y":37.77}}]},
          {"id":{{{SecondTestLayerId}}},"updates":[{"attributes":{"objectid":{{{secondLayerObjectId}}},"name":"{{{name}}}"}}]}
        ]
        """;

    private async Task<ServiceLayerEditResult[]> PostServiceEditsAsync(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync($"/rest/services/{TestServiceId}/FeatureServer/applyEdits", content);
        response.Be200Ok();
        return JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(),
            FeatureServerJsonContext.Default.ServiceLayerEditResultArray)!;
    }
}
