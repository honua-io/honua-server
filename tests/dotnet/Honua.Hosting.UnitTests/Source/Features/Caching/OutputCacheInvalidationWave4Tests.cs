// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Caching;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Cache)]
public sealed class OutputCacheInvalidationWave4Tests
{
    [UnitTest]
    public async Task InvalidateStorageLayerAsync_LayerIndexCollidesWithOtherTenantStorageLayer_DoesNotEvictCollidingLayerIds()
    {
        var graph = BuildCollidingTenantGraph(tenantAStorageId: 1, tenantBStorageId: 5);
        var outputCacheStore = new RecordingOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        using var scopeProvider = CreateProvider(graph);
        var sut = CreateService(outputCacheStore, responseCache, scopeProvider);

        await sut.InvalidateStorageLayerAsync(5, CancellationToken.None);

        outputCacheStore.EvictedTags.Should().Contain("layer:5");
        outputCacheStore.EvictedTags.Should().Contain("service:svc-b");
        outputCacheStore.EvictedTags.Should().Contain("collection:5");
        outputCacheStore.EvictedTags.Should().Contain("collection:pub-b");
        outputCacheStore.EvictedTags.Should().NotContain("layer:1");
        outputCacheStore.EvictedTags.Should().NotContain("collection:1");
        outputCacheStore.EvictedTags.Should().NotContain("service:svc-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:pub-a");

        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:svc-b:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:odata:layer:5:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:ogc:collection:5:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:featureserver:service:*:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:odata:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:ogc:collection:1:*", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task InvalidateEditedLayerAsync_LayerIndexCollidesWithOtherTenantStorageLayer_ScopesOriginAndCdnToResolvedStorageId()
    {
        var graph = BuildCollidingTenantGraph(tenantAStorageId: 1, tenantBStorageId: 5);
        var outputCacheStore = new RecordingOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        var cdnCaptured = new List<string>();
        var cdnService = CreateTagCdnService(cdnCaptured);
        using var scopeProvider = CreateProvider(graph);
        var sut = CreateService(outputCacheStore, responseCache, scopeProvider, cdnService);

        await sut.InvalidateEditedLayerAsync("svc-b", 1, CancellationToken.None);

        outputCacheStore.EvictedTags.Should().Contain("layer:5");
        outputCacheStore.EvictedTags.Should().Contain("service:svc-b");
        outputCacheStore.EvictedTags.Should().NotContain("layer:1");
        outputCacheStore.EvictedTags.Should().NotContain("collection:1");
        outputCacheStore.EvictedTags.Should().NotContain("service:svc-a");

        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:svc-b:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:odata:layer:5:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:featureserver:service:*:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:odata:layer:1:*", Arg.Any<CancellationToken>());
        await responseCache.DidNotReceive().RemoveByPatternAsync("response:query:ogc:collection:1:*", Arg.Any<CancellationToken>());

        cdnCaptured.Should().Contain("#honua-scope:tiles/5");
        cdnCaptured.Should().Contain("#honua-scope:rest/services/svc-b");
        cdnCaptured.Should().NotContain("#honua-scope:tiles/1");
        cdnCaptured.Should().NotContain("#honua-scope:rest/services/svc-a");
    }

    [UnitTest]
    public async Task InvalidateEditedStorageLayerAsync_LayerIndexCollidesWithOtherTenantStorageLayer_DoesNotPurgeOtherTenantTiles()
    {
        var graph = BuildCollidingTenantGraph(tenantAStorageId: 1, tenantBStorageId: 5);
        var outputCacheStore = new RecordingOutputCacheStore();
        var cdnCaptured = new List<string>();
        var cdnService = CreateTagCdnService(cdnCaptured);
        using var scopeProvider = CreateProvider(graph);
        var sut = CreateService(outputCacheStore, null, scopeProvider, cdnService);

        await sut.InvalidateEditedStorageLayerAsync(5, CancellationToken.None);

        cdnCaptured.Should().Contain("#honua-scope:tiles/5");
        cdnCaptured.Should().Contain("#honua-scope:rest/services/svc-b");
        cdnCaptured.Should().NotContain("#honua-scope:tiles/1");
        cdnCaptured.Should().NotContain("#honua-scope:rest/services/svc-a");
    }

    [UnitTest]
    public Task InvalidateEditedStorageLayerAsync_RowsPublishedAsTwoLayers_PurgesTheTilesOfBoth()
        => AssertPurgesTilesOfBothLayersAsync(static sut => sut.InvalidateEditedStorageLayerAsync(7, CancellationToken.None));

    [UnitTest]
    public Task InvalidateEditedLayerAsync_RowsPublishedAsTwoLayers_PurgesTheTilesOfBoth()
        => AssertPurgesTilesOfBothLayersAsync(static sut => sut.InvalidateEditedLayerAsync("svc", 0, CancellationToken.None));

    private static async Task AssertPurgesTilesOfBothLayersAsync(Func<OutputCacheInvalidationService, Task> edit)
    {
        var cdnCaptured = new List<string>();
        using var scopeProvider = CreateProvider(BuildTwoLayersOfOneDatasetGraph());
        var sut = CreateService(new RecordingOutputCacheStore(), null, scopeProvider, CreateTagCdnService(cdnCaptured));

        await edit(sut);

        cdnCaptured.Should().Contain(["#honua-scope:tiles/7", "#honua-scope:tiles/12"]);
    }

    private static MetadataV2Graph BuildTwoLayersOfOneDatasetGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res", "parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind", "res", "parcels", storageLayerId: 7)
            .AddService("svc", "svc", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OData])
            .AddPublication("pub-all", "svc", "res", layerIndex: 0, storageBindingId: "bind", serviceLocalId: "0")
            .AddPublication("pub-open", "svc", "res", layerIndex: 12, storageBindingId: "bind", serviceLocalId: "12")
            .Build();
        return graph with
        {
            Publications = [.. graph.Publications.Select(publication => publication.Metadata.Id == "pub-all"
                ? publication with { IsPrimary = true }
                : publication with { IsPrimary = false, PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'open'" } })]
        };
    }

    [UnitTest]
    public async Task InvalidateCollectionAsync_NumericLayerIndexWithDistinctStorageBindings_DoesNotFanOutAcrossTenants()
    {
        var graph = BuildCollidingTenantGraph(tenantAStorageId: 10, tenantBStorageId: 20);
        var outputCacheStore = new RecordingOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        using var scopeProvider = CreateProvider(graph);
        var sut = CreateService(outputCacheStore, responseCache, scopeProvider);

        await sut.InvalidateCollectionAsync("1", CancellationToken.None);

        outputCacheStore.EvictedTags.Should().NotContain("collection:pub-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:pub-b");
        outputCacheStore.EvictedTags.Should().NotContain("collection:tenant_a_parcels");
        outputCacheStore.EvictedTags.Should().NotContain("collection:tenant_b_parcels");
    }

    private static MetadataV2Graph BuildCollidingTenantGraph(int tenantAStorageId, int tenantBStorageId)
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource("res-a", "tenant_a_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddResource("res-b", "tenant_b_parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-a", "res-a", "tenant_a_parcels", storageLayerId: tenantAStorageId)
            .AddStorageBinding("bind-b", "res-b", "tenant_b_parcels", storageLayerId: tenantBStorageId)
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OData])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OData])
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 1, storageBindingId: "bind-a", serviceLocalId: "1")
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 1, storageBindingId: "bind-b", serviceLocalId: "1")
            .Build();

        return baseGraph with
        {
            Services = baseGraph.Services.Select(s => s with
            {
                Metadata = s.Metadata with { Tenant = s.Metadata.Id == "svc-a" ? "tenant-a" : "tenant-b" },
            }).ToArray(),
            Publications = baseGraph.Publications.Select(p => p with
            {
                Metadata = p.Metadata with { Tenant = p.Metadata.Id == "pub-a" ? "tenant-a" : "tenant-b" },
            }).ToArray(),
        };
    }

    private static ServiceProvider CreateProvider(MetadataV2Graph graph)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        return services.BuildServiceProvider();
    }

    private static OutputCacheInvalidationService CreateService(
        IOutputCacheStore? outputCacheStore,
        IResponseCache? responseCache,
        IServiceProvider provider,
        CdnInvalidationService? cdnService = null)
        => new(
            outputCacheStore,
            responseCache,
            null,
            provider.GetRequiredService<IServiceScopeFactory>(),
            null,
            NullLogger<OutputCacheInvalidationService>.Instance,
            cdnService);

    private static CdnInvalidationService CreateTagCdnService(List<string> captured)
    {
        var cdnClient = Substitute.For<ICdnInvalidator>();
        cdnClient.InvalidateAsync(Arg.Do<IReadOnlyCollection<string>>(items => captured.AddRange(items)), Arg.Any<CancellationToken>())
            .Returns(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted));
        var options = Substitute.For<IOptionsMonitor<SharedCacheOptions>>();
        options.CurrentValue.Returns(new SharedCacheOptions { CacheTagHeader = "Cache-Tag" });
        return new CdnInvalidationService(
            cdnClient,
            NullLogger<CdnInvalidationService>.Instance,
            new CdnPurgeCoordination { Options = options });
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
