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

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_RespectsEditedLayerFilter(bool hiddenByTestLayer)
    {
        var (objectId, attachmentId) = await SeedFilteredFeatureWithAttachmentAsync(hiddenByTestLayer);

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments?objectIds={objectId}&f=json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var groups = document.RootElement.GetProperty("attachmentGroups");
        if (hiddenByTestLayer)
        {
            groups.GetArrayLength().Should().Be(0, body);
        }
        else
        {
            groups.GetArrayLength().Should().Be(1, body);
            groups[0].GetProperty("attachmentInfos")[0].GetProperty("id").GetInt64().Should().Be(attachmentId, body);
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments")]
    public async Task AttachmentInfos_RespectsEditedLayerFilter(bool hiddenByTestLayer)
    {
        var (objectId, attachmentId) = await SeedFilteredFeatureWithAttachmentAsync(hiddenByTestLayer);

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/attachments?f=json");
        var body = await response.Content.ReadAsStringAsync();

        using var document = JsonDocument.Parse(body);
        if (hiddenByTestLayer)
        {
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
        }
        else
        {
            document.RootElement.GetProperty("attachmentInfos")[0].GetProperty("id").GetInt64().Should().Be(attachmentId, body);
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_RespectsEditedLayerFilter(bool hiddenByTestLayer)
    {
        var (objectId, attachmentId) = await SeedFilteredFeatureWithAttachmentAsync(hiddenByTestLayer);

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/attachments/{attachmentId}");

        if (hiddenByTestLayer)
        {
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
        }
        else
        {
            response.BeSuccessful();
            (await response.Content.ReadAsByteArrayAsync()).Should().Equal("layer filter"u8.ToArray());
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.UpdateAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment")]
    public async Task UpdateAttachment_RespectsEditedLayerFilter(bool hiddenByTestLayer)
    {
        var (objectId, attachmentId) = await SeedFilteredFeatureWithAttachmentAsync(hiddenByTestLayer);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(objectId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentId" },
            { new StringContent("updated"), "keywords" }
        };

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/updateAttachment", form);
        var body = await response.Content.ReadAsStringAsync();

        using var document = JsonDocument.Parse(body);
        if (hiddenByTestLayer)
        {
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
        }
        else
        {
            document.RootElement.GetProperty("updateAttachmentResult").GetProperty("success").GetBoolean().Should().BeTrue(body);
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.DeleteAttachments)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    public async Task DeleteAttachments_RespectsEditedLayerFilter(bool hiddenByTestLayer)
    {
        var (objectId, attachmentId) = await SeedFilteredFeatureWithAttachmentAsync(hiddenByTestLayer);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(objectId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentIds" }
        };

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{objectId}/deleteAttachments", form);
        var body = await response.Content.ReadAsStringAsync();

        using var document = JsonDocument.Parse(body);
        if (hiddenByTestLayer)
        {
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404, body);
        }
        else
        {
            document.RootElement.GetProperty("deleteAttachmentResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(body);
        }
    }

    private async Task<(long ObjectId, long AttachmentId)> SeedFilteredFeatureWithAttachmentAsync(bool hiddenByTestLayer)
    {
        var objectId = await _fixture.InsertFeatureAsync(TestLayerId, "layer-filter-stored");
        var addBody = await AddAttachmentToAsync(objectId);
        using var addDocument = JsonDocument.Parse(addBody);
        var attachmentId = addDocument.RootElement.GetProperty("addAttachmentResult").GetProperty("objectId").GetInt64();
        if (hiddenByTestLayer)
        {
            _fixture.HideRowsThroughTheTestLayer();
        }
        else
        {
            _fixture.HideRowsThroughASiblingLayer();
        }

        return (objectId, attachmentId);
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
