// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests;

public sealed partial class AttachmentEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_WithSameIdempotencyKey_ReplaysFirstResultAndCreatesOneRow()
    {
        var key = $"att-idem-{Guid.NewGuid():N}";
        var filename = $"idem-{Guid.NewGuid():N}.txt";
        var payload = "hello idempotency"u8.ToArray();

        using var first = await PostAttachmentWithKeyAsync(payload, filename, "text/plain", key);
        using var replay = await PostAttachmentWithKeyAsync(payload, filename, "text/plain", key);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstBody = await first.Content.ReadAsStringAsync();
        var replayBody = await replay.Content.ReadAsStringAsync();
        replayBody.Should().Be(firstBody);

        var parsed = JsonSerializer.Deserialize(firstBody, FeatureServerJsonContext.Default.AddAttachmentResponse)!;
        parsed.AddAttachmentResult.Success.Should().BeTrue();
        var infos = await ListAttachmentInfosAsync();
        infos.Count(info => info.Name == filename).Should().Be(1);

        using var conflict = await PostAttachmentWithKeyAsync("different payload"u8.ToArray(), filename, "text/plain", key);
        conflict.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadErrorCodeAsync(conflict)).Should().Be(409);
        (await ListAttachmentInfosAsync()).Count(info => info.Name == filename).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_WithBlankIdempotencyKey_ReturnsBadRequest()
    {
        using var response = await PostAttachmentWithKeyAsync("hello"u8.ToArray(), "blank.txt", "text/plain", "   ");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadErrorCodeAsync(response)).Should().Be(400);
    }

    private static async Task<int> ReadErrorCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetProperty("code").GetInt32();
    }

    private Task<HttpResponseMessage> PostAttachmentWithKeyAsync(byte[] payload, string filename, string contentType, string key)
    {
        var body = new ByteArrayContent(payload);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        var form = new MultipartFormDataContent
        {
            { new StringContent(TestFeatureId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { body, "attachment", filename }
        };
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{TestFeatureId}/addAttachment")
        {
            Content = form
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return _fixture.Client.SendAsync(request);
    }
}
