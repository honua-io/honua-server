// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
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

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task DeleteAttachment_OfAnotherOwnersRowHiddenOnlyBySibling_IsDeniedByOwnerPolicy()
    {
        var harness = await CreateOwnerAttachmentHarnessAsync("other-owner", HideSiblingLayer);
        try
        {
            var act = async () => await harness.Client.DeleteAttachmentAsync(harness.DeleteRequest, harness.EditorHeaders);

            var error = (await act.Should().ThrowAsync<RpcException>()).Which;
            error.StatusCode.Should().Be(StatusCode.PermissionDenied);
            error.Status.Detail.Should().Contain("Attachment edit not permitted");
            (await CountAttachmentsAsync(harness.Fixture, harness.AttachmentId)).Should().Be(1L);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task DeleteAttachment_OfOwnedRowHiddenOnlyBySibling_DeletesSeededAttachment()
    {
        var harness = await CreateOwnerAttachmentHarnessAsync("editor-user", HideSiblingLayer);
        try
        {
            var response = await harness.Client.DeleteAttachmentAsync(harness.DeleteRequest, harness.EditorHeaders);

            response.AttachmentId.Should().Be(harness.AttachmentId);
            (await CountAttachmentsAsync(harness.Fixture, harness.AttachmentId)).Should().Be(0L);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task DeleteAttachment_OfOwnedRowHiddenByTestLayer_IsNotFound()
    {
        var harness = await CreateOwnerAttachmentHarnessAsync("editor-user", HideTestLayer);
        try
        {
            var act = async () => await harness.Client.DeleteAttachmentAsync(harness.DeleteRequest, harness.EditorHeaders);

            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
            (await CountAttachmentsAsync(harness.Fixture, harness.AttachmentId)).Should().Be(1L);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    private static void HideSiblingLayer(WebAppFixture fixture) => fixture.HideRowsThroughASiblingLayer();

    private static void HideTestLayer(WebAppFixture fixture) => fixture.HideRowsThroughTheTestLayer();

    private sealed record OwnerAttachmentTarget(long ObjectId, long AttachmentId);

    private sealed class OwnerAttachmentHarness(
        WebAppFixture fixture,
        GrpcChannel channel,
        OwnerAttachmentTarget target) : IAsyncDisposable
    {
        public WebAppFixture Fixture => fixture;
        public Proto.FeatureService.FeatureServiceClient Client { get; } = new(channel);
        public long AttachmentId => target.AttachmentId;

        public Metadata EditorHeaders
        {
            get
            {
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

                return headers;
            }
        }

        public Proto.DeleteAttachmentRequest DeleteRequest => new()
        {
            Parent = new Proto.AttachmentParent
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = WebAppFixture.TestLayerId,
                ObjectId = target.ObjectId,
            },
            AttachmentId = target.AttachmentId,
            IdempotencyKey = "owner-layer-filter-check",
        };

        public async ValueTask DisposeAsync()
        {
            channel.Dispose();
            await fixture.DisposeAsync();
        }
    }

    private static async Task<OwnerAttachmentHarness> CreateOwnerAttachmentHarnessAsync(
        string rowOwner,
        Action<WebAppFixture> configureLayerFilter)
    {
        var fixture = CreateEditorAuthFixture();
        await fixture.InitializeAsync();
        try
        {
            fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
            var objectId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, rowOwner);
            var attachmentId = await SeedAttachmentAsync(fixture, objectId);
            await fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, static resource => resource with
            {
                OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "name" },
                Editing = new MetadataV2ObjectEditing { CanModify = true, SupportsAttachments = true },
            });
            configureLayerFilter(fixture);
            var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.CreateHandler()),
            });
            return new OwnerAttachmentHarness(fixture, channel, new OwnerAttachmentTarget(objectId, attachmentId));
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private static WebAppFixture CreateEditorAuthFixture()
        => new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .OverrideConfiguration(new Dictionary<string, string?> { ["Rbac:DataEditorRoles:0"] = "data-editor" })
            .ConfigureServices(static services =>
            {
                services.AddAuthentication(static options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, static _ => { });
            });

    private static async Task<long> SeedAttachmentAsync(WebAppFixture fixture, long objectId)
    {
        using var file = new ByteArrayContent("owner check"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var form = new MultipartFormDataContent { { file, "attachment", "owner-check.pdf" } };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{objectId}/addAttachment")
        {
            Content = form,
        };
        request.Headers.Add(TestAuthHandler.UserHeader, "seeder");
        request.Headers.Add(TestAuthHandler.SubjectHeader, "seeder");
        request.Headers.Add(TestAuthHandler.RolesHeader, "admin");
        using var response = await fixture.Client.SendAsync(request);
        response.BeSuccessful();
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("addAttachmentResult").GetProperty("objectId").GetInt64();
    }

    private static async Task<long> CountAttachmentsAsync(WebAppFixture fixture, long attachmentId)
    {
        await using var connection = await fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua.attachments WHERE id = @id";
        command.Parameters.AddWithValue("id", attachmentId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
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
