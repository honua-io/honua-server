// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcServiceEditsIntegrationTests
{
    private const int LayerIndexOffset = 10;

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_LayerIndexDiffersFromCatalogLayerId_AddsUpdatesAndDeletes()
    {
        OffsetServiceLayerIndexes();
        var add = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = LayerIndexOffset };
        add.Adds.Add(Request().Edits[0].Adds[0]);

        var added = (await _client!.ApplyEditsAsync(add, _headers)).AddResults.Should().ContainSingle().Subject;
        added.Success.Should().BeTrue(added.Error?.Message);
        (await _fixture.ReadStoredFeatureNameAsync(0, added.ObjectId)).Should().Be("service edit");

        var update = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = LayerIndexOffset };
        update.Updates.Add(new Proto.Feature
        {
            Id = added.ObjectId,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed over gRPC" } }
        });
        var updated = (await _client.ApplyEditsAsync(update, _headers)).UpdateResults.Should().ContainSingle().Subject;
        updated.Success.Should().BeTrue(updated.Error?.Message);
        (await _fixture.ReadStoredFeatureNameAsync(0, added.ObjectId)).Should().Be("renamed over gRPC");

        var delete = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = LayerIndexOffset };
        delete.Deletes.Add(added.ObjectId);
        var deleted = (await _client.ApplyEditsAsync(delete, _headers)).DeleteResults.Should().ContainSingle().Subject;
        deleted.Success.Should().BeTrue(deleted.Error?.Message);
        (await _fixture.ReadStoredFeatureNameAsync(0, added.ObjectId)).Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyServiceEdits")]
    public async Task ApplyServiceEdits_LayerIndexDiffersFromCatalogLayerId_CommitsEveryLayer()
    {
        OffsetServiceLayerIndexes();
        var request = Request();
        foreach (var layer in request.Edits)
        {
            layer.LayerId += LayerIndexOffset;
        }

        var response = await _client!.ApplyServiceEditsAsync(request, _headers);

        response.Error.Should().BeNull();
        foreach (var (layer, catalogLayerId) in response.Results.Zip([0, 1]))
        {
            var added = layer.Results.AddResults.Should().ContainSingle().Subject;
            added.Success.Should().BeTrue(added.Error?.Message);
            (await _fixture.ReadStoredFeatureNameAsync(catalogLayerId, added.ObjectId)).Should().Be("service edit");
        }
    }

    private sealed class TransactionalOutboxCapability : IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => true;
        public string? CapabilityLimitationDescription => null;
    }

    private void OffsetServiceLayerIndexes()
        => _fixture.MutateV2Graph(graph => graph with
        {
            Publications = graph.Publications
                .Select(publication => publication with { LayerIndex = publication.LayerIndex + LayerIndexOffset })
                .ToArray(),
        });
}
