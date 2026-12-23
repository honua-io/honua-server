// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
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

    [IntegrationTheory]
    [InlineData("other-owner", false, StatusCode.PermissionDenied)]
    [InlineData("editor-user", false, StatusCode.NotFound)]
    [InlineData("editor-user", true, StatusCode.NotFound)]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task DeleteAttachment_WithOwnerPolicyAndTwoLayers_ChecksOwnerUnderEditedLayerFilter(
        string rowOwner,
        bool hiddenByTestLayer,
        StatusCode expectedStatus)
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["Rbac:DataEditorRoles:0"] = "data-editor",
            })
            .ConfigureServices(services =>
            {
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        await fixture.InitializeAsync();
        try
        {
            fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
            await fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, static resource => resource with
            {
                OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "name" },
                Editing = new MetadataV2ObjectEditing { CanModify = true, SupportsAttachments = true },
            });
            var objectId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, rowOwner);
            if (hiddenByTestLayer)
            {
                fixture.HideRowsThroughTheTestLayer();
            }
            else
            {
                fixture.HideRowsThroughASiblingLayer();
            }

            using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.CreateHandler()),
            });
            var client = new Proto.FeatureService.FeatureServiceClient(channel);
            var headers = new Metadata
            {
                { TestAuthHandler.UserHeader, "editor-user" },
                { TestAuthHandler.SubjectHeader, "editor-user" },
                { TestAuthHandler.RolesHeader, "data-editor" },
            };
            if (fixture.CurrentSchema is not null)
            {
                headers.Add("X-Honua-Test-Schema", fixture.CurrentSchema);
            }

            var act = async () => await client.DeleteAttachmentAsync(new Proto.DeleteAttachmentRequest
            {
                Parent = new Proto.AttachmentParent
                {
                    ServiceId = WebAppFixture.TestServiceId,
                    LayerId = WebAppFixture.TestLayerId,
                    ObjectId = objectId,
                },
                AttachmentId = 99999,
                IdempotencyKey = "owner-layer-filter-check",
            }, headers);

            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(expectedStatus);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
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
