// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

public sealed partial class OutputCacheInvalidationServiceTests
{
    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateLayerAsync_TwoServicesWithLayerZero_EvictsOnlyTargetedServiceCollection()
    {
        var graph = CreateFeatureServerGraph(("alpha", [0]), ("beta", [0]));
        var outputCache = Substitute.For<IOutputCacheStore>();
        var responseCache = Substitute.For<IResponseCache>();
        var invalidator = new OutputCacheInvalidationService(outputCache, responseCache, null,
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance);

        await invalidator.InvalidateLayerAsync("alpha", 0, CancellationToken.None);

        await outputCache.Received().EvictByTagAsync("collection:pub-alpha-0", Arg.Any<CancellationToken>());
        await outputCache.DidNotReceive().EvictByTagAsync("collection:pub-beta-0", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateCollectionAsync_NumericLayerZeroAcrossTwoServices_EvictsBothServices()
    {
        var graph = CreateFeatureServerGraph(("alpha", [0]), ("beta", [0]));
        var outputCache = Substitute.For<IOutputCacheStore>();
        var responseCache = Substitute.For<IResponseCache>();
        var invalidator = new OutputCacheInvalidationService(outputCache, responseCache, null,
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance);

        await invalidator.InvalidateCollectionAsync("0", CancellationToken.None);

        await outputCache.Received().EvictByTagAsync("collection:pub-alpha-0", Arg.Any<CancellationToken>());
        await outputCache.Received().EvictByTagAsync("collection:pub-beta-0", Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Cache)]
    public async Task CommittedEdit_EvictsStacMetadataBeforeReturning(bool storageEdit)
    {
        var outputCache = Substitute.For<IOutputCacheStore>();
        var invalidator = new OutputCacheInvalidationService(outputCache, null, null,
            CreateScopeFactory(CreateFeatureServerGraph(("alpha", [3]))), null,
            NullLogger<OutputCacheInvalidationService>.Instance);

        if (storageEdit)
        {
            await invalidator.InvalidateEditedStorageLayerAsync(3, CancellationToken.None);
        }
        else
        {
            await invalidator.InvalidateEditedLayerAsync("alpha", 3, CancellationToken.None);
        }

        await outputCache.Received().EvictByTagAsync("stac-metadata", Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Cache)]
    public async Task CommittedEdit_OriginEvictionCanceled_CompletesOriginEvictionWithoutRequestToken(bool storageEdit)
    {
        using var request = new CancellationTokenSource();
        var outputCache = new CancellationSensitiveOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        var invalidator = new OutputCacheInvalidationService(outputCache, responseCache, null,
            CreateScopeFactory(CreateFeatureServerGraph(("alpha", [3]))), null,
            NullLogger<OutputCacheInvalidationService>.Instance);

        var edit = () => storageEdit
            ? invalidator.InvalidateEditedStorageLayerAsync(3, request.Token)
            : invalidator.InvalidateEditedLayerAsync("alpha", 3, request.Token);

        await edit.Should().ThrowAsync<OperationCanceledException>();
        outputCache.EvictedTags.Should().Contain("collection:pub-alpha-3");
        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:alpha:layer:3:*", CancellationToken.None);
    }

    private sealed class CancellationSensitiveOutputCacheStore : IOutputCacheStore
    {
        public List<string> EvictedTags { get; } = [];

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            if (cancellationToken.CanBeCanceled)
            {
                return ValueTask.FromException(new OperationCanceledException(cancellationToken));
            }

            EvictedTags.Add(tag);
            return ValueTask.CompletedTask;
        }
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("alpha")]
    [Operation(Operations.Cache)]
    public async Task InvalidateServiceCatalogAsync_StorageHandleDiffersFromServiceIndices_EvictsEveryBoundPublication(string? serviceId)
    {
        var graph = CreateFeatureServerGraph(("alpha", [3]), ("beta", [9]));
        graph = graph with
        {
            StorageBindings = graph.StorageBindings.Select(binding => binding with { StorageLayerId = 741 }).ToArray(),
        };
        var responseCache = Substitute.For<IResponseCache>();
        var outputCache = Substitute.For<IOutputCacheStore>();
        var metadataCache = Substitute.For<ICacheService>();
        var invalidator = new OutputCacheInvalidationService(outputCache, responseCache, metadataCache,
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance);

        await invalidator.InvalidateServiceCatalogAsync(serviceId, [741], CancellationToken.None);

        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:alpha:layer:3:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:beta:layer:9:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:ogc:collection:pub-alpha-3:*", Arg.Any<CancellationToken>());
        await responseCache.Received().RemoveByPatternAsync("response:query:ogc:collection:pub-beta-9:*", Arg.Any<CancellationToken>());
        await outputCache.Received().EvictByTagAsync("collection:pub-alpha-3", Arg.Any<CancellationToken>());
        await outputCache.Received().EvictByTagAsync("collection:pub-beta-9", Arg.Any<CancellationToken>());
        await metadataCache.Received().RemoveAsync(ScopedKey("layer:741"), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateEditedStorageLayerAsync_BindinglessPublication_EvictsWhatTheCdnPurgeReaches()
    {
        var graph = CreateFeatureServerGraph(("alpha", [3]), ("beta", [9])) with { StorageBindings = [] };
        var responseCache = Substitute.For<IResponseCache>();
        var outputCache = Substitute.For<IOutputCacheStore>();
        var invalidator = new OutputCacheInvalidationService(outputCache, responseCache, Substitute.For<ICacheService>(),
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance);

        await invalidator.InvalidateEditedStorageLayerAsync(3, CancellationToken.None);

        await responseCache.Received().RemoveByPatternAsync("response:query:featureserver:service:alpha:layer:3:*", Arg.Any<CancellationToken>());
        await outputCache.Received().EvictByTagAsync("collection:pub-alpha-3", Arg.Any<CancellationToken>());
        await outputCache.DidNotReceive().EvictByTagAsync("collection:pub-beta-9", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateEditedLayerAsync_DivergentStorageId_InvalidatesStorageKeyedCdnTileTags()
    {
        var (outputCache, captured) = await RunDivergentStorageEditAsync(cacheTagHeader: "Cache-Tag");

        await outputCache.Received().EvictByTagAsync("layer:741", Arg.Any<CancellationToken>());
        captured.Should().Contain("#honua-scope:tiles/741");
        captured.Should().NotContain("#honua-scope:tiles/0").And.NotContain("#honua-scope:tiles/742");
    }

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateEditedLayerAsync_DivergentStorageId_InvalidatesStorageKeyedCdnTilePaths()
    {
        var (outputCache, captured) = await RunDivergentStorageEditAsync(cacheTagHeader: null);

        await outputCache.Received().EvictByTagAsync("layer:741", Arg.Any<CancellationToken>());
        captured.Should().Contain("/tiles/741/*");
        captured.Should().NotContain("/tiles/0/*").And.NotContain("/tiles/742/*");
    }

    private static async Task<(IOutputCacheStore OutputCache, List<string> Captured)> RunDivergentStorageEditAsync(
        string? cacheTagHeader)
    {
        var graph = CreateFeatureServerGraph(("alpha", [7]), ("beta", [41]));
        graph = graph with
        {
            StorageBindings = graph.StorageBindings
                .Select(b => b.StorageLayerId == 7 ? b with { StorageLayerId = 741 } : b with { StorageLayerId = 742 })
                .ToArray(),
            Publications = graph.Publications.Select(p => p with { LayerIndex = 0 }).ToArray(),
        };
        var captured = new List<string>();
        var cdnClient = Substitute.For<ICdnInvalidator>();
        cdnClient.InvalidateAsync(Arg.Do<IReadOnlyCollection<string>>(items => captured.AddRange(items)), Arg.Any<CancellationToken>())
            .Returns(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted));
        var options = Substitute.For<IOptionsMonitor<SharedCacheOptions>>();
        options.CurrentValue.Returns(new SharedCacheOptions { CacheTagHeader = cacheTagHeader });
        var cdnService = new CdnInvalidationService(
            cdnClient, NullLogger<CdnInvalidationService>.Instance, new CdnPurgeCoordination { Options = options });
        var outputCache = Substitute.For<IOutputCacheStore>();
        var invalidator = new OutputCacheInvalidationService(outputCache, null, null,
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance, cdnService);

        await invalidator.InvalidateEditedLayerAsync("alpha", 0, CancellationToken.None);
        return (outputCache, captured);
    }

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task InvalidateEditedLayerAsync_FilteredPublication_AlsoPurgesTileJsonPublicLayerAddress()
    {
        var graph = CreateFeatureServerGraph(("alpha", [7]));
        var primaryPub = graph.Publications[0] with { LayerIndex = 0, IsPrimary = true };
        var filteredPub = primaryPub with
        {
            Metadata = primaryPub.Metadata with { Id = "pub-alpha-filtered" },
            LayerIndex = 12,
            IsPrimary = false,
            PermanentFilter = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2PermanentFilter { Expression = "status = 'open'" }
        };
        graph = graph with { Publications = [primaryPub, filteredPub] };

        var captured = new List<string>();
        var cdnClient = Substitute.For<ICdnInvalidator>();
        cdnClient.InvalidateAsync(Arg.Do<IReadOnlyCollection<string>>(items => captured.AddRange(items)), Arg.Any<CancellationToken>())
            .Returns(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted));
        var options = Substitute.For<IOptionsMonitor<SharedCacheOptions>>();
        options.CurrentValue.Returns(new SharedCacheOptions { CacheTagHeader = null });
        var cdnService = new CdnInvalidationService(
            cdnClient, NullLogger<CdnInvalidationService>.Instance, new CdnPurgeCoordination { Options = options });
        var outputCache = Substitute.For<IOutputCacheStore>();
        var invalidator = new OutputCacheInvalidationService(outputCache, null, null,
            CreateScopeFactory(graph), null, NullLogger<OutputCacheInvalidationService>.Instance, cdnService);

        await invalidator.InvalidateEditedLayerAsync("alpha", 12, CancellationToken.None);

        captured.Should().Contain("/tiles/7/*");
        captured.Should().Contain("/tiles/12/*");
    }
}
