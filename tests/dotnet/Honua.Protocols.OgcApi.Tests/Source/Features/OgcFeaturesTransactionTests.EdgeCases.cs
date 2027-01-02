// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesTransactionTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithNullProperties_ReturnsCreated()
    {
        const string payload = """{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4194,37.7749]},"properties":null}""";
        using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);

        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);

        var created = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        created.Should().NotBeNull();
        created!.Id.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithNullProperties_ReturnsOk()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original Before Null Properties");
        const string payload = """{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4194,37.7749]},"properties":null}""";
        using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);

        var response = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var updated = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        updated.Should().NotBeNull();
        updated!.Id.Should().Be(existingId);
    }

    [IntegrationTheory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ConcurrentUpdate_WithMatchingIfNoneMatch_ReturnsPreconditionFailed(string method)
    {
        Feature? concurrentFeature = null;
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(new FeatureEditResult
            {
                CreatedCount = 0,
                UpdatedCount = 0,
                DeletedCount = 0,
                UpdateResults = [EditOperationResult.PreconditionFailed(concurrentFeature!.Value.Id) with { PreconditionFailureFeature = concurrentFeature }],
                WasRolledBack = true
            }));
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ReplaceService(writer);
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Version1");
        concurrentFeature = Feature.Create(existingId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Version2"));
        var concurrentEtag = FeatureVersionToken.Compute(concurrentFeature.Value);

        var body = method == "PUT"
            ? """{"type":"Feature","geometry":null,"properties":{"name":"ClientUpdate"}}"""
            : """{"properties":{"name":"ClientUpdate"}}""";
        var mediaType = method == "PUT" ? MediaTypes.GeoJson : "application/merge-patch+json";
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
        request.Headers.TryAddWithoutValidation("If-None-Match", concurrentEtag);

        using var response = await fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OmittingRequiredAttribute_ReturnsBadRequestAndPreservesStoredValue()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "KeepRequired");
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false });
        try
        {
            using var content = new StringContent(
                """{"type":"Feature","geometry":null,"properties":{"category":"park"}}""",
                Encoding.UTF8,
                MediaTypes.GeoJson);
            using var response = await _fixture.Client.PutAsync(
                $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
                content);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("name");
        }
        finally
        {
            _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true });
        }

        using var persisted = await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        (await persisted.Content.ReadAsStringAsync()).Should().Contain("KeepRequired");
    }
}
