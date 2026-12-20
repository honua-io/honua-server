// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerQueryAttachmentsMaskedFieldTests : IAsyncLifetime
{
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private const long TestFeatureId = 1;
    private const string MaskedField = "notes";
    private const string UnknownField = "no_such_field";

    private readonly SwitchableFieldMaskSource _maskSource = new();
    private readonly WebAppFixture _fixture;

    public FeatureServerQueryAttachmentsMaskedFieldTests()
    {
        _fixture = new WebAppFixture()
            .UsePrivateDatabase()
            .ReplaceService<IFieldMaskSource>(_maskSource);
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var storage = _fixture.GetService<ICloudFileStorage>();
        await AttachmentTestData.SeedAsync(_fixture.Postgres, storage, TestLayerId, TestFeatureId);
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = MaskedField,
            Type = MetadataV2FieldType.String,
            Nullable = true
        });
    }

    public async Task DisposeAsync()
    {
        var storage = _fixture.GetService<ICloudFileStorage>();
        await AttachmentTestData.CleanupAsync(_fixture.Postgres, storage, TestLayerId, TestFeatureId);
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_DefinitionExpressionNamingMaskedField_ReadsAsUnknownField()
    {
        _maskSource.SetMasked(MaskedField);

        using var masked = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments" +
            $"?objectIds={TestFeatureId}&definitionExpression={Uri.EscapeDataString($"{MaskedField} = 'secret'")}");
        using var unknown = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments" +
            $"?objectIds={TestFeatureId}&definitionExpression={Uri.EscapeDataString($"{UnknownField} = 'secret'")}");

        var maskedBody = await masked.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();

        masked.StatusCode.Should().Be(unknown.StatusCode, $"masked={maskedBody} unknown={unknownBody}");
        using var maskedJson = JsonDocument.Parse(maskedBody);
        using var unknownJson = JsonDocument.Parse(unknownBody);
        maskedJson.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be((int)HttpStatusCode.BadRequest, $"masked={maskedBody}");
        var maskedError = maskedJson.RootElement.GetProperty("error");
        var unknownError = unknownJson.RootElement.GetProperty("error");
        maskedError.GetProperty("message").GetString().Should().Be(unknownError.GetProperty("message").GetString());
        maskedError.GetProperty("details")[0].GetString().Should().Be(
            unknownError.GetProperty("details")[0].GetString(),
            $"masked={maskedBody} unknown={unknownBody}");
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_RefusedLayerWithDefinitionExpression_ReturnsForbidden()
    {
        _maskSource.Refuse();

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments" +
            $"?objectIds={TestFeatureId}&definitionExpression={Uri.EscapeDataString("objectid >= 0")}");

        await FieldMaskTestAssertions.AssertForbiddenAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_RefusedLayerWithoutDefinitionExpression_ReturnsForbidden()
    {
        _maskSource.Refuse();

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryAttachments" +
            $"?objectIds={TestFeatureId}");

        await FieldMaskTestAssertions.AssertForbiddenAsync(response);
    }
}
