// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class ApplyEditsNullGeometryTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private readonly RejectFlag _rejectNullGeometry = new();
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;

    public async Task InitializeAsync()
    {
        var featureStore = new TestFeatureStore();
        _fixture.UseInMemoryFeatureProvider(featureStore);
        _fixture.ReplaceService<IFeatureReader>(featureStore);
        _fixture.ReplaceService<IFeatureWriter>(new NullGeometryToggleWriter(featureStore, _rejectNullGeometry));
        _fixture.ReplaceService<ITileProvider>(featureStore);
        _fixture.ReplaceService<IRelationshipStore>(featureStore);
        _fixture.ReplaceService<IStreamingFeatureStore>(featureStore);
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(
            TestServiceId,
            ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateWithNullGeometry_ClearsGeometry()
    {
        var objectId = await AddPointFeatureAsync("initial");

        var payload = $$"""{"updates":[{"attributes":{"objectid":{{objectId}},"name":"cleared"},"geometry":null}]}""";
        var response = await PostApplyEditsAsync(payload);

        response!.UpdateResults.Should().ContainSingle();
        response.UpdateResults![0].Success.Should().BeTrue();

        var feature = await QueryFeatureAsync(objectId);
        feature.Attributes["name"]?.ToString().Should().Be("cleared");
        feature.Geometry.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateWithOmittedGeometry_PreservesGeometry()
    {
        var objectId = await AddPointFeatureAsync("initial");

        var payload = $$$"""{"updates":[{"attributes":{"objectid":{{{objectId}}},"name":"kept"}}]}""";
        var response = await PostApplyEditsAsync(payload);

        response!.UpdateResults.Should().ContainSingle();
        response.UpdateResults![0].Success.Should().BeTrue();

        var feature = await QueryFeatureAsync(objectId);
        feature.Attributes["name"]?.ToString().Should().Be("kept");
        feature.Geometry.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateWithNullGeometry_WhenLayerDisallowsNull_ReturnsEditErrorAndKeepsGeometry()
    {
        var objectId = await AddPointFeatureAsync("initial");
        _rejectNullGeometry.Enabled = true;

        var payload = $$"""{"updates":[{"attributes":{"objectid":{{objectId}},"name":"rejected"},"geometry":null}]}""";
        var response = await PostApplyEditsAsync(payload);

        response!.UpdateResults.Should().ContainSingle();
        response.UpdateResults![0].Success.Should().BeFalse();
        response.UpdateResults[0].Error.Should().NotBeNull();
        response.UpdateResults[0].Error!.Description
            .Should().Be(EditOperationFailureStatus.GeometryRequiredForUpdateMessage);

        var feature = await QueryFeatureAsync(objectId);
        feature.Geometry.Should().NotBeNull();
    }

    private async Task<long> AddPointFeatureAsync(string name)
    {
        var payload = $$$"""{"adds":[{"attributes":{"name":"{{{name}}}"},"geometry":{"x":-122.4194,"y":37.7749}}]}""";
        var response = await PostApplyEditsAsync(payload);
        response!.AddResults.Should().ContainSingle();
        response.AddResults![0].Success.Should().BeTrue();
        return response.AddResults[0].ObjectId!.Value;
    }

    private async Task<ApplyEditsResponse?> PostApplyEditsAsync(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits",
            content);
        response.Be200Ok();

        var responseContent = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<ApplyEditsResponse>(
            responseContent,
            FeatureServerJsonContext.Default.ApplyEditsResponse);
    }

    private async Task<GeoServicesFeature> QueryFeatureAsync(long objectId)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?objectIds={objectId}&outFields=*&returnGeometry=true&f=json");
        response.Be200Ok();

        var responseContent = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryResponse>(
            responseContent,
            FeatureServerJsonContext.Default.QueryResponse);
        queryResponse.Should().NotBeNull();
        queryResponse!.Features.Should().ContainSingle();
        return queryResponse.Features![0];
    }

    private sealed class RejectFlag
    {
        public bool Enabled { get; set; }
    }

    private sealed class NullGeometryToggleWriter(IFeatureWriter inner, RejectFlag rejectNullGeometry) : IFeatureWriter
    {
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => inner.CreateAsync(layerId, feature, cancellationToken);

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => inner.UpdateAsync(layerId, feature, cancellationToken);

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(layerId, featureId, cancellationToken);

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            if (rejectNullGeometry.Enabled &&
                editBatch.Updates.Any(static update => update.Geometry is null && !update.PreserveOmittedGeometry))
            {
                var failures = editBatch.Updates
                    .Select(static update => EditOperationResult.Failure(
                        EditOperationFailureStatus.GeometryRequiredForUpdateMessage,
                        objectId: update.Id))
                    .ToImmutableArray();
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 0,
                    deletedCount: 0,
                    updateResults: failures));
            }

            return inner.ApplyEditsAsync(layerId, editBatch, cancellationToken);
        }
    }
}
