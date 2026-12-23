// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests;

public sealed partial class AttachmentEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_ToARowOnlyASiblingLayerHides_IsAccepted()
    {
        var objectId = await _fixture.InsertFeatureAsync(TestLayerId, "layer-filter-stored");
        _fixture.HideRowsThroughASiblingLayer();

        var body = await AddAttachmentToAsync(objectId);

        body.Should().NotContain("\"error\":{");
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("addAttachmentResult").GetProperty("success").GetBoolean().Should().BeTrue(body);
    }

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_ToARowTheLayerHides_IsNotFound()
    {
        var objectId = await _fixture.InsertFeatureAsync(TestLayerId, "layer-filter-stored");
        _fixture.HideRowsThroughTheTestLayer();

        var body = await AddAttachmentToAsync(objectId);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_OnARowOnlyASiblingLayerHides_ReturnsAttachment()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenBySiblingAsync();

        var body = await QueryAttachmentsBodyAsync(objectId);

        using var document = JsonDocument.Parse(body);
        var groups = document.RootElement.GetProperty("attachmentGroups");
        groups.GetArrayLength().Should().Be(1, body);
        groups[0].GetProperty("attachmentInfos")[0].GetProperty("id").GetInt64().Should().Be(attachmentId, body);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_OnARowTheLayerHides_ReturnsNoGroups()
    {
        var (objectId, _) = await SeedFeatureHiddenByTestLayerAsync();

        var body = await QueryAttachmentsBodyAsync(objectId);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("attachmentGroups").GetArrayLength().Should().Be(0, body);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments")]
    public async Task AttachmentInfos_OnARowOnlyASiblingLayerHides_ReturnsAttachment()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenBySiblingAsync();

        var body = await GetAttachmentInfosBodyAsync(objectId);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("attachmentInfos")[0].GetProperty("id").GetInt64().Should().Be(attachmentId, body);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments")]
    public async Task AttachmentInfos_OnARowTheLayerHides_IsNotFound()
    {
        var (objectId, _) = await SeedFeatureHiddenByTestLayerAsync();

        var body = await GetAttachmentInfosBodyAsync(objectId);

        AssertGeoServicesNotFound(body);
    }

    [IntegrationTest]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_OnARowOnlyASiblingLayerHides_ReturnsBytes()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenBySiblingAsync();

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/attachments/{attachmentId}");

        response.BeSuccessful();
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal("layer filter"u8.ToArray());
    }

    [IntegrationTest]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_OnARowTheLayerHides_IsNotFound()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenByTestLayerAsync();

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/attachments/{attachmentId}");

        AssertGeoServicesNotFound(await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment")]
    public async Task UpdateAttachment_OnARowOnlyASiblingLayerHides_IsAccepted()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenBySiblingAsync();

        var body = await UpdateAttachmentBodyAsync(objectId, attachmentId);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("updateAttachmentResult").GetProperty("success").GetBoolean().Should().BeTrue(body);
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment")]
    public async Task UpdateAttachment_OnARowTheLayerHides_IsNotFound()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenByTestLayerAsync();

        var body = await UpdateAttachmentBodyAsync(objectId, attachmentId);

        AssertGeoServicesNotFound(body);
    }

    [IntegrationTest]
    [Operation(Operations.DeleteAttachments)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    public async Task DeleteAttachments_OnARowOnlyASiblingLayerHides_IsAccepted()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenBySiblingAsync();

        var body = await DeleteAttachmentBodyAsync(objectId, attachmentId);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("deleteAttachmentResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(body);
    }

    [IntegrationTest]
    [Operation(Operations.DeleteAttachments)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    public async Task DeleteAttachments_OnARowTheLayerHides_IsNotFound()
    {
        var (objectId, attachmentId) = await SeedFeatureHiddenByTestLayerAsync();

        var body = await DeleteAttachmentBodyAsync(objectId, attachmentId);

        AssertGeoServicesNotFound(body);
    }

    private async Task<(long ObjectId, long AttachmentId)> SeedFeatureHiddenBySiblingAsync()
    {
        var seeded = await SeedFeatureWithAttachmentAsync();
        _fixture.HideRowsThroughASiblingLayer();
        return seeded;
    }

    private async Task<(long ObjectId, long AttachmentId)> SeedFeatureHiddenByTestLayerAsync()
    {
        var seeded = await SeedFeatureWithAttachmentAsync();
        _fixture.HideRowsThroughTheTestLayer();
        return seeded;
    }

    private async Task<(long ObjectId, long AttachmentId)> SeedFeatureWithAttachmentAsync()
    {
        var objectId = await _fixture.InsertFeatureAsync(TestLayerId, "layer-filter-stored");
        var addBody = await AddAttachmentToAsync(objectId);
        using var addDocument = JsonDocument.Parse(addBody);
        var attachmentId = addDocument.RootElement.GetProperty("addAttachmentResult").GetProperty("objectId").GetInt64();
        return (objectId, attachmentId);
    }

    private async Task<string> QueryAttachmentsBodyAsync(long objectId)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments?objectIds={objectId}&f=json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<string> GetAttachmentInfosBodyAsync(long objectId)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/attachments?f=json");
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> UpdateAttachmentBodyAsync(long objectId, long attachmentId)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(objectId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentId" },
            { new StringContent("updated"), "keywords" }
        };
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/updateAttachment", form);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> DeleteAttachmentBodyAsync(long objectId, long attachmentId)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(objectId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentIds" }
        };
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/deleteAttachments", form);
        return await response.Content.ReadAsStringAsync();
    }

    private static void AssertGeoServicesNotFound(string body)
    {
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
    }

    private async Task<string> AddAttachmentToAsync(long objectId)
    {
        using var file = new ByteArrayContent("layer filter"u8.ToArray());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        using var form = new MultipartFormDataContent { { file, "attachment", "layer-filter.pdf" } };
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/addAttachment", form);
        return await response.Content.ReadAsStringAsync();
    }
}
