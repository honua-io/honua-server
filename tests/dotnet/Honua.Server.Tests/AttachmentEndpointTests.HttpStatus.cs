// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests;

public sealed partial class AttachmentEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_WithMissingLayer_ReturnsHttp404WithErrorBody()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/999/{TestFeatureId}/attachments/1");

        await AssertDownloadErrorStatusAsync(response, HttpStatusCode.NotFound, 404);
    }

    [IntegrationTest]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_WithNonExistentAttachment_ReturnsHttp404WithErrorBody()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{TestFeatureId}/attachments/99999");

        await AssertDownloadErrorStatusAsync(response, HttpStatusCode.NotFound, 404);
    }

    [IntegrationTest]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_WhenLayerDoesNotSupportAttachments_ReturnsHttp400WithErrorBody()
    {
        SetLayerEditing(new MetadataV2ObjectEditing { SupportsAttachments = false });
        try
        {
            using var response = await _fixture.Client.GetAsync(
                $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{TestFeatureId}/attachments/1");

            await AssertDownloadErrorStatusAsync(response, HttpStatusCode.BadRequest, 400);
        }
        finally
        {
            SetLayerEditing(null);
        }
    }

    [IntegrationTheory]
    [InlineData("", HttpStatusCode.Unauthorized, 499)]
    [InlineData("outsider", HttpStatusCode.Forbidden, 403)]
    [Operation(Operations.DownloadAttachment)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    public async Task DownloadAttachment_WhenAccessDenied_ReturnsMatchingHttpStatus(
        string role,
        HttpStatusCode expectedStatus,
        int expectedErrorCode)
    {
        using var factory = ServiceRbacTestFixture.CreateFactory(static () =>
            new RbacTestLayerCatalog(
                alphaLayerMetadata: new AccessPolicy { AllowedRoles = ["viewer"] }));
        using var client = role.Length == 0
            ? factory.CreateClient()
            : ServiceRbacTestFixture.CreateClient(factory, role);

        using var response = await client.GetAsync(
            $"/rest/services/{ServiceRbacTestFixture.AlphaService}/FeatureServer/{ServiceRbacTestFixture.AlphaLayerId}/{TestFeatureId}/attachments/1");

        await AssertDownloadErrorStatusAsync(response, expectedStatus, expectedErrorCode);
    }

    private static async Task AssertDownloadErrorStatusAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        int expectedErrorCode)
    {
        response.StatusCode.Should().Be(expectedStatus);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(expectedErrorCode, body);
    }
}
