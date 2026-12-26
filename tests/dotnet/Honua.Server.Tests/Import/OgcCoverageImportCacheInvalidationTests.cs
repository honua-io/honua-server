// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Infrastructure.Caching;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Import;

public sealed class OgcCoverageImportCacheInvalidationTests
{
    [UnitTest]
    public async Task InvalidateImportedLayersAsync_EvictsOnlyDistinctImportedTargetLayers()
    {
        var outputCacheStore = new RecordingOutputCacheStore();

        var services = new ServiceCollection();
        services.AddSingleton(provider => new OutputCacheInvalidationService(
            outputCacheStore,
            responseCache: null,
            metadataCache: null,
            provider.GetRequiredService<IServiceScopeFactory>(),
            refreshCoordinator: null,
            NullLogger<OutputCacheInvalidationService>.Instance));
        await using var provider = services.BuildServiceProvider();

        OgcCoverageImportRecord[] records =
        [
            Record("cov-a", "imported", 7),
            Record("cov-b", "imported", 7),
            Record("cov-c", "imported", 9),
            Record("cov-d", "failed", 11),
            Record("cov-e", "skipped", 12),
            Record("cov-f", "planned", 13),
            Record("cov-g", "imported", null)
        ];

        await OgcCoverageImportEndpoints.InvalidateImportedLayersAsync(provider, records);

        outputCacheStore.EvictedTags.Count(static tag => tag == "layer:7").Should().Be(1);
        outputCacheStore.EvictedTags.Count(static tag => tag == "layer:9").Should().Be(1);
        outputCacheStore.EvictedTags.Should().NotContain(static tag =>
            tag.Contains("11", StringComparison.Ordinal)
            || tag.Contains("12", StringComparison.Ordinal)
            || tag.Contains("13", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task InvalidateImportedLayersAsync_WithoutCacheInvalidator_IsNoOp()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();

        var act = () => OgcCoverageImportEndpoints.InvalidateImportedLayersAsync(
            provider,
            [Record("cov-a", "imported", 7)]);

        await act.Should().NotThrowAsync();
    }

    private static OgcCoverageImportRecord Record(string id, string action, int? layerId) => new()
    {
        SourceCoverageId = id,
        TargetCoverageName = id,
        OutputFormat = "GeoTIFF",
        Classification = "automated",
        Action = action,
        TargetLayerId = layerId
    };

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
