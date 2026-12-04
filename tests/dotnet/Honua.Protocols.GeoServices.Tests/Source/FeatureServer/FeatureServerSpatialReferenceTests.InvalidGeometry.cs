// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerSpatialReferenceTests
{
    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_BowTieBesideAValidPolygon_RefusesOnlyTheBowTieWithItsReason()
    {
        var request = new ApplyEditsRequest
        {
            RollbackOnFailure = false,
            Adds =
            [
                PolygonAdd("Bow tie", [[-13627000.0, 4547000.0], [-13625000.0, 4549000.0], [-13625000.0, 4547000.0], [-13627000.0, 4549000.0], [-13627000.0, 4547000.0]]),
                PolygonAdd("Square", [[-13627000.0, 4547000.0], [-13627000.0, 4549000.0], [-13625000.0, 4549000.0], [-13625000.0, 4547000.0], [-13627000.0, 4547000.0]])
            ]
        };

        var json = JsonSerializer.Serialize(request, FeatureServerJsonContext.Default.ApplyEditsRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{SpatialReferenceTestLayerCatalog.ServiceId}/FeatureServer/{SpatialReferenceTestLayerCatalog.PolygonLayerId}/applyEdits",
            content);

        response.Be200Ok();
        var responseContent = await response.Content.ReadAsStringAsync();
        var addResults = JsonSerializer.Deserialize(responseContent, FeatureServerJsonContext.Default.ApplyEditsResponse)!.AddResults!;
        addResults[0].Success.Should().BeFalse(responseContent);
        addResults[0].Error!.Description.Should().Contain("Self-intersection");
        addResults[1].Success.Should().BeTrue(responseContent);
    }

    private static GeoServicesFeature PolygonAdd(string name, double[][] ring) => new()
    {
        Attributes = new Dictionary<string, object?> { ["name"] = name },
        Geometry = new GeoServicesGeometry
        {
            Rings = [ring],
            SpatialReference = new GeoServicesSpatialReference { Wkid = 102100, LatestWkid = 3857 }
        }
    };
}
