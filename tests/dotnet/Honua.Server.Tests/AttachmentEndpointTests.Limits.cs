// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests;

public sealed partial class AttachmentEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_FileOfExactlyTheAttachmentLimit_IsStored()
    {
        var limit = (int)_fixture.GetService<IOptions<LimitsOptions>>().Value.Attachments.MaxAttachmentSize;

        await AddAttachmentAsync(BuildBinaryPayload(limit), "at-limit.png", BinaryContentType);

        using var overLimit = await PostAttachmentAsync(new AttachmentUpload(BuildBinaryPayload(limit + 1), BinaryContentType));
        await overLimit.AssertGeoServicesErrorAsync(400);
        (await overLimit.Content.ReadAsStringAsync()).Should().Contain("exceeds maximum allowed size");
    }

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_KeywordsLongerThanTheLimit_AreRefused()
    {
        var atLimit = new string('k', AttachmentHandler.MaxKeywordsLength);
        using (var stored = await PostAttachmentAsync(new AttachmentUpload(BuildBinaryPayload(64), BinaryContentType, atLimit)))
        {
            stored.BeSuccessful();
        }

        var before = await CountStoredAttachmentsAsync();
        using var refused = await PostAttachmentAsync(
            new AttachmentUpload(BuildBinaryPayload(64), BinaryContentType, atLimit + "k"));

        await refused.AssertGeoServicesErrorAsync(400);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("keywords");
        (await CountStoredAttachmentsAsync()).Should().Be(before);
        (await ListAttachmentInfosAsync()).Should().Contain(info => info.Keywords == atLimit);
    }

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    public async Task AddAttachment_WildcardPartContentType_IsRefused()
    {
        var before = await CountStoredAttachmentsAsync();

        using var refused = await PostAttachmentAsync(new AttachmentUpload(BuildBinaryPayload(64), "image/*"));

        await refused.AssertGeoServicesErrorAsync(400);
        (await CountStoredAttachmentsAsync()).Should().Be(before);
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment")]
    public async Task UpdateAttachment_WhenKeywordsOmitted_PreservesExistingKeywords_AndEmptyKeywordsClearsThem()
    {
        using var addResponse = await PostAttachmentAsync(new AttachmentUpload(BuildBinaryPayload(32), BinaryContentType, "initial,tag"));
        addResponse.BeSuccessful();
        var added = System.Text.Json.JsonSerializer.Deserialize(
            await addResponse.Content.ReadAsStringAsync(),
            FeatureServerJsonContext.Default.AddAttachmentResponse)!;
        var attachmentId = added.AddAttachmentResult.ObjectId;

        using (var replaceResponse = await PostUpdateAttachmentAsync(attachmentId, BuildBinaryPayload(48), keywords: null))
        {
            replaceResponse.BeSuccessful();
        }
        (await ListAttachmentInfosAsync()).Single(info => info.Id == attachmentId).Keywords.Should().Be("initial,tag");

        using (var noOpResponse = await PostUpdateAttachmentAsync(attachmentId, replacementPayload: null, keywords: null))
        {
            noOpResponse.BeSuccessful();
        }
        (await ListAttachmentInfosAsync()).Single(info => info.Id == attachmentId).Keywords.Should().Be("initial,tag");

        using (var clearResponse = await PostUpdateAttachmentAsync(attachmentId, replacementPayload: null, keywords: string.Empty))
        {
            clearResponse.BeSuccessful();
        }
        (await ListAttachmentInfosAsync()).Single(info => info.Id == attachmentId).Keywords.Should().BeNullOrEmpty();
    }

    private async Task<HttpResponseMessage> PostUpdateAttachmentAsync(long attachmentId, byte[]? replacementPayload, string? keywords)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentId" }
        };
        if (replacementPayload is not null)
        {
            var body = new ByteArrayContent(replacementPayload);
            body.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(BinaryContentType);
            form.Add(body, "attachment", "replaced.png");
        }
        if (keywords is not null)
        {
            form.Add(new StringContent(keywords), "keywords");
        }

        return await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{TestFeatureId}/updateAttachment", form);
    }

    private sealed record AttachmentUpload(byte[] Payload, string ContentType, string? Keywords = null);

    private async Task<HttpResponseMessage> PostAttachmentAsync(AttachmentUpload upload)
    {
        using var objectId = new StringContent(TestFeatureId.ToString(CultureInfo.InvariantCulture));
        using var body = new ByteArrayContent(upload.Payload);
        body.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(upload.ContentType);
        using var keywords = new StringContent(upload.Keywords ?? string.Empty);
        using var form = new MultipartFormDataContent
        {
            { objectId, "objectId" },
            { body, "attachment", "upload.png" }
        };
        if (upload.Keywords is not null)
        {
            form.Add(keywords, "keywords");
        }

        return await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{TestFeatureId}/addAttachment", form);
    }
}
