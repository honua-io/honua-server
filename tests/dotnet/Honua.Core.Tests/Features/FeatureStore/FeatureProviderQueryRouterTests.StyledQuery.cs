// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Moq;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed partial class FeatureProviderQueryRouterTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPrepareStyledQueryAsync_ExplicitSource_UsesTheAuthorizedBindingWithoutRereadingRegistration()
    {
        var (snapshot, service, resource, publication) = CreateSnapshot("warehouse", DataProviderNames.Postgis);
        var layer = new MetadataV2ServiceLayerTriple(service, publication, resource) { Snapshot = snapshot, StorageLayerId = 1 };
        var reader = Mock.Of<IFeatureReader>();
        var provider = new CapturingBindableProvider(reader);
        var registry = new Mock<ISecureConnectionRegistry>(MockBehavior.Strict);
        var router = new FeatureProviderQueryRouter(registry.Object, new FeatureDataProviderRegistry([provider]));
        var catalog = new Mock<IRegisteredLayerStyleLookup>(MockBehavior.Strict);
        var style = new LayerStyleDefinition { LayerId = 1 };
        catalog.Setup(x => x.TryGetRegisteredLayerStyleAsync(
            new LayerRegistration(registry.Object, "warehouse"), 1, CancellationToken.None))
            .ReturnsAsync(new RegisteredLayerStyle(style, null));

        var prepared = await router.TryPrepareStyledQueryAsync(layer, catalog.Object, CancellationToken.None);

        prepared!.Style.Should().BeSameAs(style);
        provider.LastBinding.Should().BeNull();
        var resolved = await prepared.ResolveReaderAsync(CancellationToken.None);
        resolved.Should().BeSameAs(reader);
        provider.LastBinding!.StorageBinding.Should().BeSameAs(snapshot.Graph.StorageBindings.Single());
        registry.VerifyNoOtherCalls();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPrepareStyledQueryAsync_InactiveConnection_ChecksActivityOnlyOnRead()
    {
        var id = Guid.NewGuid();
        var (router, _) = CreateRouterOverInactiveConnection(id);
        var (snapshot, service, resource, publication) = CreateSnapshot(id.ToString());
        var layer = new MetadataV2ServiceLayerTriple(service, publication, resource) { Snapshot = snapshot, StorageLayerId = 1 };
        var lookup = new Mock<IRegisteredLayerStyleLookup>(MockBehavior.Strict);
        lookup.Setup(x => x.TryGetRegisteredLayerStyleAsync(It.IsAny<LayerRegistration>(), 1, CancellationToken.None))
            .Returns(async (LayerRegistration registration, int _, CancellationToken token) =>
                new RegisteredLayerStyle(null, await registration.Registry.GetConnectionAsync(registration.ConnectionId, token)));

        var prepared = await router.TryPrepareStyledQueryAsync(layer, lookup.Object, CancellationToken.None);

        prepared.Should().NotBeNull();
        Func<Task> read = () => prepared!.ResolveReaderAsync(CancellationToken.None);
        await read.Should().ThrowAsync<DataConnectionInactiveException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPrepareStyledQueryAsync_MissingOrMismatchedBinding_DeclinesBeforeReadingMetadata()
    {
        var id = Guid.NewGuid();
        var (router, _) = CreateRouterOverInactiveConnection(id);
        var (snapshot, service, resource, publication) = CreateSnapshot(id.ToString());
        var layer = new MetadataV2ServiceLayerTriple(service, publication, resource) { Snapshot = snapshot, StorageLayerId = 1 };
        var lookup = new Mock<IRegisteredLayerStyleLookup>(MockBehavior.Strict);
        foreach (var invalid in new[]
        {
            layer with { Snapshot = null },
            layer with { StorageLayerId = null },
            layer with { Publication = publication with { ResourceId = "other" } },
            layer with { Publication = publication with { StorageBindingId = "other" } }
        })
        {
            var result = await router.TryPrepareStyledQueryAsync(invalid, lookup.Object, CancellationToken.None);
            result.Should().BeNull();
        }

        lookup.VerifyNoOtherCalls();
    }
}
