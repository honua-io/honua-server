// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.SharedCaching;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal interface IOpsCacheObservabilitySignal
{
    OpsCacheObservabilitySnapshot GetSnapshot(DateTimeOffset now);
}

internal sealed record OpsCacheObservabilitySnapshot
{
    public required SharedCacheObservabilitySnapshot Shared { get; init; }

    public required CatalogRevisionLagSnapshot RevisionLag { get; init; }

    public required IReadOnlyList<CacheTtlMismatchObservation> ConfiguredTtlMismatches { get; init; }
}

internal sealed record LiveOpsCacheSignalDependencies
{
    public required SharedCacheObservabilityTracker ObservabilityTracker { get; init; }

    public required CatalogRevisionLagTracker RevisionLagTracker { get; init; }

    public ICdnInvalidator? CdnInvalidator { get; init; }

    public CdnPurgeReliability? PurgeReliability { get; init; }

    public IOptions<OutputCacheTtlOptions>? OutputCacheTtl { get; init; }

    public IOptionsMonitor<SharedCacheOptions>? SharedCacheOptions { get; init; }
}

internal sealed class LiveOpsCacheObservabilitySignal(LiveOpsCacheSignalDependencies dependencies)
    : IOpsCacheObservabilitySignal
{
    private static readonly TimeSpan LagLookbackWindow = TimeSpan.FromMinutes(15);

    public OpsCacheObservabilitySnapshot GetSnapshot(DateTimeOffset now)
    {
        var cdnConfigured = dependencies.CdnInvalidator is not null
            && dependencies.CdnInvalidator is not NoCdnInvalidator;
        var reliabilityFailing = dependencies.PurgeReliability?.IsInFailureHoldOff() == true;

        var shared = dependencies.ObservabilityTracker.GetSnapshot(new SharedCacheRuntimeContext
        {
            CdnConfigured = cdnConfigured,
            ReliabilityInFailureHoldOff = reliabilityFailing,
        });
        var revisionLag = dependencies.RevisionLagTracker.GetSnapshot(now, LagLookbackWindow);
        var configuredMismatches = cdnConfigured
            ? AuditConfiguredTtls(now, dependencies.OutputCacheTtl?.Value, dependencies.SharedCacheOptions?.CurrentValue)
            : [];

        return new OpsCacheObservabilitySnapshot
        {
            Shared = shared,
            RevisionLag = revisionLag,
            ConfiguredTtlMismatches = configuredMismatches,
        };
    }

    internal static IReadOnlyList<CacheTtlMismatchObservation> AuditConfiguredTtls(
        DateTimeOffset now,
        OutputCacheTtlOptions? outputTtl,
        SharedCacheOptions? sharedOptions)
    {
        if (outputTtl is null || sharedOptions is null)
        {
            return [];
        }

        var mismatches = new List<CacheTtlMismatchObservation>();
        AddIfMismatch(mismatches, new TtlAuditCandidate(nameof(ResponseCacheClass.Tile), MaxTileTtl(outputTtl), sharedOptions.Tile), now);
        AddIfMismatch(mismatches, new TtlAuditCandidate(nameof(ResponseCacheClass.MetadataDocument), MaxMetadataTtl(outputTtl), sharedOptions.MetadataDocument), now);
        AddIfMismatch(mismatches, new TtlAuditCandidate(nameof(ResponseCacheClass.StaticObject), outputTtl.SceneTileAsset, sharedOptions.StaticObject), now);
        return mismatches;
    }

    private static void AddIfMismatch(
        List<CacheTtlMismatchObservation> mismatches,
        TtlAuditCandidate candidate,
        DateTimeOffset now)
    {
        var cdnTtl = TimeSpan.FromSeconds(Math.Max(0, candidate.CdnLifetime.SharedMaxAgeSeconds));
        if (cdnTtl > TimeSpan.Zero && candidate.InProcessTtl > cdnTtl)
        {
            mismatches.Add(new CacheTtlMismatchObservation
            {
                CacheClass = candidate.CacheClass,
                InProcessTtl = candidate.InProcessTtl,
                CdnTtl = cdnTtl,
                ObservedAt = now,
            });
        }
    }

    private readonly record struct TtlAuditCandidate(
        string CacheClass,
        TimeSpan InProcessTtl,
        SharedCacheLifetime CdnLifetime);

    private static TimeSpan MaxTileTtl(OutputCacheTtlOptions ttl)
        => MaxOf(ttl.MvtTile, ttl.OgcTilesTile, ttl.OgcTilesDatasetTile, ttl.TerrainTile);

    private static TimeSpan MaxMetadataTtl(OutputCacheTtlOptions ttl)
        => MaxOf(
            ttl.ServiceMetadata,
            ttl.LayerMetadata,
            ttl.OgcCollections,
            ttl.OgcCollection,
            ttl.OgcOpenApi,
            ttl.StacCatalog);

    private static TimeSpan MaxOf(params TimeSpan[] values)
    {
        var max = TimeSpan.Zero;
        foreach (var value in values)
        {
            if (value > max)
            {
                max = value;
            }
        }

        return max;
    }
}
