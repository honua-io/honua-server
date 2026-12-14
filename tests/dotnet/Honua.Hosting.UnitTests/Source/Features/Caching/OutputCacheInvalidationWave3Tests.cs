// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

public sealed class OutputCacheInvalidationWave3Tests
{
    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateStorageLayerAsync_LayerIndexCollidesWithOtherTenantStorageLayer_DoesNotEvictOtherTenantCollections()
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource("res-a", "tenant_a_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddResource("res-b", "tenant_b_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-a", "res-a", "tenant_a_parcels", storageLayerId: 1)
            .AddStorageBinding("bind-b", "res-b", "tenant_b_parcels", storageLayerId: 5)
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.OData])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.OData])
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 1, storageBindingId: "bind-a", publicationType: MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 1, storageBindingId: "bind-b", publicationType: MetadataV2LayerType.ODataEntitySet)
            .Build();

        var graph = baseGraph with
        {
            Services = baseGraph.Services.Select(s => s with
            {
                Metadata = s.Metadata with { Tenant = s.Metadata.Id == "svc-a" ? "tenant-a" : "tenant-b" }
            }).ToArray(),
            Publications = baseGraph.Publications.Select(p => p with
            {
                Metadata = p.Metadata with { Tenant = p.Metadata.Id == "pub-a" ? "tenant-a" : "tenant-b" }
            }).ToArray()
        };

        var outputCacheStore = new RecordingOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        var scopeServices = new ServiceCollection();
        scopeServices.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        using var scopeProvider = scopeServices.BuildServiceProvider();

        var sut = new OutputCacheInvalidationService(
            outputCacheStore,
            responseCache,
            null,
            scopeProvider.GetRequiredService<IServiceScopeFactory>(),
            null,
            NullLogger<OutputCacheInvalidationService>.Instance);

        await sut.InvalidateStorageLayerAsync(5, CancellationToken.None);

        outputCacheStore.EvictedTags.Should().Contain("layer:5");
        outputCacheStore.EvictedTags.Should().Contain("service:svc-b");
        outputCacheStore.EvictedTags.Should().Contain("collection:pub-b");
        outputCacheStore.EvictedTags.Should().Contain("collection:tenant_b_parcels");
        outputCacheStore.EvictedTags.Should().NotContain("service:svc-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:pub-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:tenant_a_parcels");

        await responseCache.Received().RemoveByPatternAsync("response:query:ogc:collection:pub-b:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:ogc:collection:pub-a:*", Arg.Any<CancellationToken>());
    }

    private sealed class RecordingOutputCacheStore : IOutputCacheStore
    {
        public List<string> EvictedTags { get; } = [];

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            EvictedTags.Add(tag);
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            => ValueTask.FromResult<byte[]?>(null);

        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
