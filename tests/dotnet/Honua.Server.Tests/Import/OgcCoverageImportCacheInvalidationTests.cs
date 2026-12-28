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
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed class OgcCoverageImportCacheInvalidationTests
{
    [UnitTest]
    public async Task InvalidateImportedLayersAsync_EvictsOnlyDistinctImportedTargetLayers()
    {
        var outputCacheStore = Substitute.For<IOutputCacheStore>();
        var evictedTags = new List<string>();
#pragma warning disable CA2012
        outputCacheStore
            .EvictByTagAsync(Arg.Do<string>(evictedTags.Add), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
#pragma warning restore CA2012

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

        evictedTags.Count(static tag => tag == "layer:7").Should().Be(1);
        evictedTags.Count(static tag => tag == "layer:9").Should().Be(1);
        evictedTags.Should().NotContain(static tag =>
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
}
