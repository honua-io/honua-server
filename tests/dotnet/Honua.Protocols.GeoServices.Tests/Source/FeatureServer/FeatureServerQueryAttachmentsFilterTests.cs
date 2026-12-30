// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerQueryAttachmentsFilterFixture : IAsyncLifetime
{
    private const int TestLayerId = 0;
    private const long TestFeatureId = 1;

    public WebAppFixture App { get; } = new WebAppFixture().UsePrivateDatabase();

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.EnableV2ServiceEditingCapabilities("test", ["Query", "Create", "Update", "Delete"]);
        var storage = App.GetService<ICloudFileStorage>();
        await AttachmentTestData.SeedAsync(App.Postgres, storage, TestLayerId, TestFeatureId);
    }

    public async Task DisposeAsync()
    {
        var storage = App.GetService<ICloudFileStorage>();
        await AttachmentTestData.CleanupAsync(App.Postgres, storage, TestLayerId, TestFeatureId);
        await App.DisposeAsync();
    }
}

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerQueryAttachmentsFilterTests : IClassFixture<FeatureServerQueryAttachmentsFilterFixture>
{
    private readonly WebAppFixture _fixture;
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private const long TestFeatureId = 1;

    public FeatureServerQueryAttachmentsFilterTests(FeatureServerQueryAttachmentsFilterFixture wrapper)
    {
        _fixture = wrapper.App;
    }

    private Task<AttachmentQueryResponse> QueryAsync(string queryString)
        => QueryForFeatureAsync(TestFeatureId, queryString);

    private async Task<AttachmentQueryResponse> QueryForFeatureAsync(long featureId, string queryString)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments?objectIds={featureId}&{queryString}");

        response.BeSuccessful();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, FeatureServerJsonContext.Default.AttachmentQueryResponse);
        result.Should().NotBeNull();
        return result!;
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithAttachmentTypesMime_FiltersByContentType()
    {
        var result = await QueryAsync("attachmentTypes=image/jpeg");

        result.AttachmentInfos.Should().ContainSingle();
        result.AttachmentInfos![0].Name.Should().Be("test2.jpg");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithAttachmentTypesExtension_FiltersByFilenameExtension()
    {
        var result = await QueryAsync("attachmentTypes=txt");

        result.AttachmentInfos.Should().ContainSingle();
        result.AttachmentInfos![0].Name.Should().Be("test1.txt");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithKeywords_FiltersByKeyword()
    {
        var result = await QueryAsync("keywords=image");

        result.AttachmentInfos.Should().ContainSingle();
        result.AttachmentInfos![0].Name.Should().Be("test2.jpg");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithSharedKeyword_ReturnsAllMatching()
    {
        var result = await QueryAsync("keywords=test");

        result.AttachmentInfos.Should().HaveCount(2);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithSizeRange_FiltersBySizeBounds()
    {
        // test2.jpg is 4 bytes; test1.txt is 17 bytes. Upper-bound the result to <= 10 bytes.
        var result = await QueryAsync("size=0,10");

        result.AttachmentInfos.Should().ContainSingle();
        result.AttachmentInfos![0].Name.Should().Be("test2.jpg");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithLowerSizeBound_FiltersBySizeBounds()
    {
        var result = await QueryAsync("size=10,");

        result.AttachmentInfos.Should().ContainSingle();
        result.AttachmentInfos![0].Name.Should().Be("test1.txt");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithInvalidSize_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments?objectIds={TestFeatureId}&size=abc");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithGlobalIds_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments?globalIds=abc");

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("globalIds");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithMatchingDefinitionExpression_ReturnsAttachments()
    {
        // The seeded feature satisfies a tautological WHERE clause, so its attachments remain.
        var result = await QueryAsync("definitionExpression=" + Uri.EscapeDataString("objectid >= 0"));

        result.AttachmentInfos.Should().HaveCount(2);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithExcludingDefinitionExpression_ReturnsNoAttachments()
    {
        // A WHERE clause the feature cannot satisfy filters its parent out entirely.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments" +
            $"?objectIds={TestFeatureId}&definitionExpression={Uri.EscapeDataString("objectid < 0")}");

        response.BeSuccessful();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, FeatureServerJsonContext.Default.AttachmentQueryResponse);

        result.Should().NotBeNull();
        result!.AttachmentGroups.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithOrAndParenthesesDefinitionExpression_ReturnsMatchingAttachments()
    {
        var matching = await QueryAsync(
            "definitionExpression=" + Uri.EscapeDataString("(category = 'sample' OR category = 'test') AND objectid = 1"));
        matching.AttachmentInfos.Should().HaveCount(2);

        var excluded = await QueryAsync(
            "definitionExpression=" + Uri.EscapeDataString("(category = 'sample' OR category = 'other')"));
        excluded.AttachmentGroups.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithSqlFunctionDefinitionExpression_ReturnsMatchingAttachments()
    {
        var matching = await QueryAsync(
            "definitionExpression=" + Uri.EscapeDataString("UPPER(name) = 'TEST FEATURE'"));
        matching.AttachmentInfos.Should().HaveCount(2);

        var excluded = await QueryAsync(
            "definitionExpression=" + Uri.EscapeDataString("UPPER(name) = 'NO MATCH'"));
        excluded.AttachmentGroups.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_WithAttachmentTypesBareMime_MatchesAttachmentStoredWithMimeParameters()
    {
        const long uploadFeatureId = 2;
        var attachmentId = await UploadAttachmentAsync(uploadFeatureId, "notes.txt", "text/plain; charset=utf-8");
        try
        {
            var bareMatch = await QueryForFeatureAsync(uploadFeatureId, "attachmentTypes=text/plain");
            bareMatch.AttachmentInfos.Should().ContainSingle();
            bareMatch.AttachmentInfos![0].Name.Should().Be("notes.txt");
            bareMatch.AttachmentInfos[0].ContentType.Should().StartWith("text/plain");

            var parameterizedMatch = await QueryForFeatureAsync(
                uploadFeatureId,
                "attachmentTypes=" + Uri.EscapeDataString("TEXT/PLAIN; charset=iso-8859-1"));
            parameterizedMatch.AttachmentInfos.Should().ContainSingle();
            parameterizedMatch.AttachmentInfos![0].Name.Should().Be("notes.txt");

            var unmatched = await QueryForFeatureAsync(uploadFeatureId, "attachmentTypes=image/jpeg");
            unmatched.AttachmentInfos.Should().BeEmpty();
            unmatched.AttachmentGroups.Should().ContainSingle().Which.AttachmentInfos.Should().BeEmpty();
        }
        finally
        {
            await DeleteAttachmentAsync(uploadFeatureId, attachmentId);
        }
    }

    private async Task<long> UploadAttachmentAsync(long featureId, string fileName, string contentType)
    {
        var byteContent = new ByteArrayContent("Notes with charset"u8.ToArray());
        byteContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);

        using var form = new MultipartFormDataContent
        {
            { new StringContent(featureId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { byteContent, "attachment", fileName }
        };

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{featureId}/addAttachment", form);
        response.BeSuccessful();

        var body = await response.Content.ReadAsStringAsync();
        var added = JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.AddAttachmentResponse);
        added.Should().NotBeNull();
        added!.AddAttachmentResult.Success.Should().BeTrue();
        return added.AddAttachmentResult.ObjectId;
    }

    private async Task DeleteAttachmentAsync(long featureId, long attachmentId)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(featureId.ToString(CultureInfo.InvariantCulture)), "objectId" },
            { new StringContent(attachmentId.ToString(CultureInfo.InvariantCulture)), "attachmentIds" }
        };

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/{featureId}/deleteAttachments", form);
        response.BeSuccessful();
    }
}
