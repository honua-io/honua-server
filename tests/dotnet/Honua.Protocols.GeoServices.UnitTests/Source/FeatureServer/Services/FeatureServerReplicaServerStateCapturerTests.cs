// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureServerReplicaServerStateCapturerTests
{
    [Fact]
    public async Task CaptureTokensAsync_CustomObjectId_ResolvesStoredRowAndKeysTokenByPublicId()
    {
        const int publicLayerId = 3;
        const int storageLayerId = 42;
        const long publicObjectId = 7001;
        const long internalObjectId = 19;

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "assets", Name = "Assets" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "asset_id",
                    Type = MetadataV2FieldType.BigInteger,
                    Nullable = false,
                    SemanticRoles = ["id.primary"],
                },
            ],
        };
        var stored = Feature.Create(
            internalObjectId,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("asset_id", publicObjectId));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(storageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, [stored])));
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression>(), resource)
            .Returns(call => FilterTranslationResult.Success(
                call.Arg<FilterExpression>(),
                new SqlFragment("asset_id = @p0", [publicObjectId])));
        var sut = new FeatureServerReplicaServerStateCapturer(
            reader,
            filters,
            new Dictionary<int, (MetadataV2Object, MetadataV2Layer?)> { [publicLayerId] = (resource, null) });

        var tokens = await sut.CaptureTokensAsync(
            [new ReplicaConflictCaptureTarget(publicLayerId, storageLayerId, publicObjectId)]);

        tokens.Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<long, ReplicaConflictStateTokenCapture>(
                publicObjectId,
                new ReplicaConflictStateTokenCapture(FeatureStateToken.Compute(stored), internalObjectId)));
        await reader.DidNotReceive()
            .GetAsync(storageLayerId, publicObjectId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CaptureAsync_NullStoredGeometry_PreservesExplicitNullGeometry()
    {
        const int publicLayerId = 3;
        const int storageLayerId = 42;
        const long objectId = 19;
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "assets", Name = "Assets" },
            Type = MetadataV2ObjectType.FeatureDataset,
        };
        var stored = Feature.Create(objectId, geometry: null);
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(storageLayerId, objectId, Arg.Any<CancellationToken>())
            .Returns(stored);
        var sut = new FeatureServerReplicaServerStateCapturer(
            reader,
            Substitute.For<IFilterExpressionService>(),
            new Dictionary<int, (MetadataV2Object, MetadataV2Layer?)> { [publicLayerId] = (resource, null) });

        var states = await sut.CaptureAsync(
            [new ReplicaConflictCaptureTarget(publicLayerId, storageLayerId, objectId)]);

        var capture = states[(publicLayerId, objectId)];
        capture.StateToken.Should().Be(FeatureStateToken.Compute(stored));
        using var envelope = JsonDocument.Parse(capture.StateJson);
        envelope.RootElement.TryGetProperty("geometry", out var geometry).Should().BeTrue();
        geometry.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Capture_RowWithMaskedField_BindsTokenOfTheCompleteRow()
    {
        const int publicLayerId = 3;
        const int storageLayerId = 42;
        const long objectId = 19;
        const string completeRowToken = "complete-row-token";
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "assets", Name = "Assets" },
            Type = MetadataV2ObjectType.FeatureDataset,
        };
        var masked = Feature.Create(objectId, geometry: null) with { ReadStateToken = completeRowToken };
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(storageLayerId, objectId, Arg.Any<CancellationToken>()).Returns(masked);
        var sut = new FeatureServerReplicaServerStateCapturer(
            reader,
            Substitute.For<IFilterExpressionService>(),
            new Dictionary<int, (MetadataV2Object, MetadataV2Layer?)> { [publicLayerId] = (resource, null) });
        var target = new ReplicaConflictCaptureTarget(publicLayerId, storageLayerId, objectId);

        var states = await sut.CaptureAsync([target]);
        var tokens = await sut.CaptureTokensAsync([target]);

        states[(publicLayerId, objectId)].StateToken.Should().Be(completeRowToken);
        tokens[objectId].StateToken.Should().Be(completeRowToken);
    }
}
