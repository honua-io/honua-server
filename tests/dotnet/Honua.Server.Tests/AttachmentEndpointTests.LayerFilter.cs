// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
