// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcServiceEditsIntegrationTests
{
    private const string FilteredName = "layer-filter-stored";

    [IntegrationTheory]
    [InlineData(StoredRowEdit.Update)]
    [InlineData(StoredRowEdit.Delete)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyServiceEdits")]
    public async Task ApplyServiceEdits_OnARowOnlyASiblingLayerHides_IsApplied(StoredRowEdit edit)
    {
        var request = await EditStoredRowAsync(edit);
        _fixture.HideRowsThroughASiblingLayer();

        var response = await _client!.ApplyServiceEditsAsync(request, _headers);

        response.Error.Should().BeNull();
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, FilteredName)).Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData(StoredRowEdit.Update)]
    [InlineData(StoredRowEdit.Delete)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyServiceEdits")]
    public async Task ApplyServiceEdits_OnARowTheLayerHides_IsNotFound(StoredRowEdit edit)
    {
        var request = await EditStoredRowAsync(edit);
        _fixture.HideRowsThroughTheTestLayer();

        var act = async () => await _client!.ApplyServiceEditsAsync(request, _headers);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, FilteredName)).Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ListAttachments")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ListAttachments")]
    public async Task ListAttachments_OfARowOnlyASiblingLayerHides_AreReturned()
    {
        var request = await ListStoredRowAttachmentsAsync();
        _fixture.HideRowsThroughASiblingLayer();

        var response = await _client!.ListAttachmentsAsync(request, _headers);

        response.Attachments.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ListAttachments")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ListAttachments")]
    public async Task ListAttachments_OfARowTheLayerHides_IsNotFound()
    {
        var request = await ListStoredRowAttachmentsAsync();
        _fixture.HideRowsThroughTheTestLayer();

        var act = async () => await _client!.ListAttachmentsAsync(request, _headers);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    private async Task<Proto.ListAttachmentsRequest> ListStoredRowAttachmentsAsync()
        => new()
        {
            Parent = new Proto.AttachmentParent
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = WebAppFixture.TestLayerId,
                ObjectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, FilteredName),
            },
        };

    public enum StoredRowEdit
    {
        Update,
        Delete,
    }

    private async Task<Proto.ApplyServiceEditsRequest> EditStoredRowAsync(StoredRowEdit edit)
    {
        var objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, FilteredName);
        var layer = new Proto.ServiceLayerEdits { LayerId = WebAppFixture.TestLayerId };
        if (edit == StoredRowEdit.Update)
        {
            layer.Updates.Add(new Proto.Feature
            {
                Id = objectId,
                Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "layer-filter-changed" } },
            });
        }
        else
        {
            layer.Deletes.Add(objectId);
        }

        return new Proto.ApplyServiceEditsRequest { ServiceId = WebAppFixture.TestServiceId, RollbackOnFailure = true, Edits = { layer } };
    }
}
