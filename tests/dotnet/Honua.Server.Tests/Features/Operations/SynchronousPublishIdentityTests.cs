// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsPublishing;

public sealed class SynchronousPublishIdentityTests
{
    private readonly ILayerPublishingService _publishing = Substitute.For<ILayerPublishingService>();
    private readonly IMetadataV2GraphProvider _graphs = Substitute.For<IMetadataV2GraphProvider>();
    private readonly IPublishedServiceStore _promotions = Substitute.For<IPublishedServiceStore>();
    private readonly ServicePublishExecutor _executor;

    public SynchronousPublishIdentityTests()
    {
        _publishing.PublishLayerAsync(Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PublishedLayerSummary
            {
                StorageLayerId = 321,
                LayerName = "Parcels",
                Schema = "public",
                Table = "parcels",
                GeometryType = "Polygon",
                Srid = 4326,
                ServiceName = "parcels",
                MetadataRevision = 42,
            });
        _executor = new ServicePublishExecutor(
            _publishing, new ServicePublishConnections(Substitute.For<ISecureConnectionResolver>()), _graphs, TimeProvider.System,
            publishedServices: _promotions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task SubmitAsync_CommittedGraphIndex_ReturnsDistinctStorageAndServiceSelectors(int serviceLayerIndex)
    {
        var snapshot = Graph("parcels", serviceLayerIndex);
        _graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var handle = await SubmitAsync();

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        handle.MetadataRevision.Should().Be(42);
        handle.Result!.Details.Should().Contain("metadataRevision", "42");
        handle.Result.Details.Should().Contain("storageLayerId", "321");
        handle.Result.Details.Should().Contain(PublishResultAttribution.SourceJobDetailKey, "source-job");
        handle.Result.Details.Should().Contain(PublishResultAttribution.ArtifactDetailKey, "source-artifact");
        var indexText = serviceLayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        handle.Result.Details.Should().Contain("serviceLayerIndex", indexText).And.NotContainKey("layerId");
        handle.ResourceIds.Should().Contain("serviceLayerIndex", indexText).And.Contain("storageLayerId", "321");
        await _publishing.Received(1).PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_PostCommitGraphReadFails_CompletesWithoutInventedIndex()
    {
        _graphs.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns<MetadataV2GraphSnapshot>(_ => throw new InvalidOperationException("unavailable"));

        var handle = await SubmitAsync();

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        handle.MetadataRevision.Should().Be(42);
        handle.Result!.Details.Should().Contain("storageLayerId", "321").And.Contain("readbackStatus", "Unavailable");
        handle.Result.Details.Should().NotContainKey("serviceLayerIndex");
        handle.ResourceIds.Should().NotContainKey("serviceLayerIndex");
        await _publishing.Received(1).PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_PersistedServiceDiffers_OmitsOtherServicesIndex()
    {
        _graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(Graph("other-service", 9));

        var handle = await SubmitAsync();

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        handle.Result!.Details.Should().Contain("serviceName", "parcels").And.NotContainKey("serviceLayerIndex");
        handle.ResourceIds.Should().Contain("serviceName", "parcels").And.NotContainKey("serviceLayerIndex");
    }

    [UnitTest]
    public async Task SubmitAsync_ReturnedServiceHasPromotionCollision_WithholdsPublicIdentity()
    {
        _graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(Graph("other-service", 9));
        _promotions.FindByPublicIdAsync("parcels", Arg.Any<CancellationToken>())
            .Returns(new PublishedServiceRecord
            {
                ServiceId = "parcels",
                IntentId = "another-intent",
                SourceKind = PublishSourceKind.ResultPackage,
                SourceId = "another-package",
                TargetKind = PublishTargetKind.FeatureService,
                Status = PublishedServiceStatus.Active,
                PublishedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        var handle = await SubmitAsync();

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        handle.Result!.Details.Should().Contain("readbackStatus", "Unavailable");
        handle.Result.Details.Should().NotContainKey("serviceName").And.NotContainKey("serviceLayerIndex");
        handle.ResourceIds.Should().NotContainKey("serviceName").And.NotContainKey("serviceLayerIndex");
        await _publishing.Received(1).PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
    }

    private Task<OperationHandle> SubmitAsync() => _executor.SubmitAsync(
        new OperationRequest
        {
            OperationId = "service.publish",
            ConnectionId = "11111111-1111-1111-1111-111111111111",
            ServiceName = "parcels",
            VerifiedPublishResultAttribution = new("source-job", "source-artifact"),
            Parameters = new Dictionary<string, string?>
            {
                ["schema"] = "public",
                ["table"] = "parcels",
                ["layerName"] = "Parcels",
            },
        },
        new OperationPolicyContext { ResolvedConnectionString = "Host=localhost;Database=test" });

    private static MetadataV2GraphSnapshot Graph(string serviceName, int index) => new(
        new TestMetadataV2GraphBuilder()
            .WithRevision(99)
            .AddResource("res-parcels", "Parcels")
            .AddStorageBinding("bind-parcels", "res-parcels", "public.parcels", storageLayerId: 321)
            .AddService("svc-parcels", serviceName)
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels",
                layerIndex: index, storageBindingId: "bind-parcels",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .Build(),
        "\"newer-graph\"", DateTimeOffset.UtcNow);
}
