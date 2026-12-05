// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Admin;

// A feature created on a published layer can be updated and deleted by its public id on every write route.
public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData(IdentityLayerStorage.EditableCopy)]
    [InlineData(IdentityLayerStorage.ManagedStore)]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Operation(Operations.Delete)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Grpc)]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task CreatedFeature_OnEveryWriteRoute_IsUpdatedAndDeletedByItsPublicId(IdentityLayerStorage storage)
    {
        var copy = await PublishIdentityLayerAsync(storage);
        var seedId = (await copy.ReadIdsOnlyAsync()).Should().ContainSingle().Subject;

        var standalone = await copy.AddThroughApplyEditsAsync("standalone", extraAttributes: null);
        await copy.UpdateFeaturesAsync("[{\"attributes\":{\"" + copy.IdField + "\":"
            + standalone.ToString(CultureInfo.InvariantCulture) + ",\"name\":\"standalone-renamed\"}}]");
        (await copy.ReadPublicIdByNameAsync("standalone-renamed")).Should().Be(standalone);
        await copy.DeleteFeaturesAsync(standalone);

        var ogc = await copy.AddThroughOgcAsync(OgcFeature("ogc"));
        (await copy.DeleteOgcItemAsync(ogc)).Should().Be(HttpStatusCode.NoContent);

        using var grpc = LayerGrpcClient.Create(_fixture);
        var layerIndex = _layerIndex!.Value;
        var viaGrpc = await grpc.AddAsync(_serviceName, layerIndex, ProtoGeometry("POINT (2 2)"));
        (await copy.ReadPublicIdByNameAsync("grpc")).Should().Be(viaGrpc);
        await grpc.UpdateAsync(_serviceName, layerIndex, new Proto.Feature
        {
            Id = viaGrpc,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "grpc-renamed" } }
        });
        (await copy.ReadPublicIdByNameAsync("grpc-renamed")).Should().Be(viaGrpc);
        await grpc.DeleteAsync(_serviceName, layerIndex, viaGrpc);

        (await copy.ReadIdsOnlyAsync()).Should().Equal(seedId);
        (await copy.ReadOgcItemAsync(seedId)).Should().Be((seedId, "Test Feature"));
    }
}
