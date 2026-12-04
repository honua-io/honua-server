// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests;

// objectIds combined with where or geometry selects the rows that satisfy every filter, as query does.
public sealed partial class FeatureServerEndpointTests
{
    [IntegrationTheory]
    [InlineData("where", "description='closed'")]
    [InlineData("geometry", "{\"xmin\":-122.31,\"ymin\":37.79,\"xmax\":-122.29,\"ymax\":37.81}")]
    [Operation(Operations.BulkDelete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WithObjectIdsAndAFilter_DeletesOnlyTheRowsMatchingBoth(string filterName, string filterValue)
    {
        await UseIsolatedApplicationAsync();
        var layer = $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}";
        var ids = await AddDeleteCandidatesAsync(layer);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["objectIds"] = string.Join(',', ids),
            [filterName] = filterValue,
            ["geometryType"] = "esriGeometryEnvelope",
            ["inSR"] = "4326",
        });
        var response = await _fixture.Client.PostAsync($"{layer}/deleteFeatures", form);
        response.Be200Ok();

        var result = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        result.DeleteResults!.Select(static deleted => deleted.ObjectId).Should().Equal([ids[1]]);
        var remaining = await _fixture.Client.GetStringAsync($"{layer}/query?f=json&objectIds={string.Join(',', ids)}&returnIdsOnly=true");
        using var remainingIds = JsonDocument.Parse(remaining);
        remainingIds.RootElement.GetProperty("objectIds").EnumerateArray().Select(static id => id.GetInt64())
            .Should().BeEquivalentTo([ids[0], ids[2]]);
    }

    private async Task<long[]> AddDeleteCandidatesAsync(string layer)
    {
        const string features = """
            [
              {"geometry":{"x":-122.5,"y":37.5},"attributes":{"name":"Keep west","description":"open"}},
              {"geometry":{"x":-122.3,"y":37.8},"attributes":{"name":"Delete","description":"closed"}},
              {"geometry":{"x":-122.1,"y":37.9},"attributes":{"name":"Keep east","description":"open"}}
            ]
            """;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["features"] = features });
        var response = await _fixture.Client.PostAsync($"{layer}/addFeatures", form);
        response.Be200Ok();
        var added = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        return [.. added.AddResults!.Select(static result => result.ObjectId!.Value)];
    }
}
