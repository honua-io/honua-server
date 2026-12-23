// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Moq;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed partial class FeatureProviderQueryRouterTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveSourceReaderAsync_PublishedLayer_BindsTheReaderToThatLayer()
    {
        var bound = await CaptureSourceBindingAsync(static (router, layer) =>
            router.ResolveSourceReaderAsync(layer, FeatureProviderReadOperation.Query));

        bound.NamedLayer.Should().BeSameAs(bound.Publication);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveSourceReaderAsync_StorageLayerId_BindsTheReaderToNoLayer()
    {
        var bound = await CaptureSourceBindingAsync(static (router, layer) =>
            router.ResolveSourceReaderAsync(layer.Snapshot!, layer.StorageLayerId!.Value));

        bound.NamedLayer.Should().BeNull("a storage layer id does not say which published layer is read");
    }

    private static async Task<FeatureProviderBinding> CaptureSourceBindingAsync(
        Func<FeatureProviderQueryRouter, MetadataV2ServiceLayerTriple, Task<IFeatureReader?>> resolve)
    {
        FeatureProviderBinding? captured = null;
        var provider = new Mock<IFeatureDataProvider>();
        provider.SetupGet(static candidate => candidate.ProviderName).Returns(DataProviderNames.DuckDb);
        provider.SetupGet(static candidate => candidate.Capabilities).Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);
        provider.As<IBindableFeatureDataProvider>()
            .Setup(static bindable => bindable.CreateReaderForBinding(It.IsAny<FeatureProviderBinding>()))
            .Callback<FeatureProviderBinding>(binding => captured = binding)
            .Returns(Mock.Of<IFeatureReader>());
        var connectionId = Guid.NewGuid();
        var (snapshot, service, resource, publication) = CreateSnapshot(connectionId.ToString());
        var layer = new MetadataV2ServiceLayerTriple(service, publication, resource) { Snapshot = snapshot, StorageLayerId = 1 };

        await resolve(CreateRouter(connectionId, DataProviderNames.DuckDb, provider.Object), layer);

        return captured!;
    }
}
