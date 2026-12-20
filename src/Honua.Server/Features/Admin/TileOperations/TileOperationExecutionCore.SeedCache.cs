// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.TileOperations;

internal sealed partial class TileOperationExecutionCore
{
    private const string MvtContentType = "application/vnd.mapbox-vector-tile";
    private const int MvtSeedDrawingRevision = 1;

    private sealed record TileSeedCacheContext(
        ICloudFileStorage Storage,
        CloudStorageOptions? StorageOptions,
        string ServiceKey,
        string MatrixSetId,
        string MetadataEtag,
        long Generation,
        string ScopeKey);

    private readonly record struct TileSeedUnit(
        TileSource Source,
        int LayerId,
        int Z,
        int X,
        int Y,
        bool WarmMode,
        TileSeedCacheContext? Cache);

    private static async Task<TileSeedCacheContext?> ResolveSeedCacheContextAsync(
        TileOperationStartRequest request,
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider? serviceProvider,
        CancellationToken cancellationToken)
    {
        if (serviceProvider is null)
        {
            return null;
        }

        var storage = serviceProvider.GetService<ICloudFileStorage>();
        var storageOptions = serviceProvider.GetService<IOptions<CloudStorageOptions>>()?.Value;
        if (storage is null || storageOptions?.Enabled == false)
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? serviceProvider.GetService<ISchemaContext>()?.CurrentSchema
            ?? string.Empty;
        var scopeKey = CloudTileCache.FormatScopeKey(tenantId: null, activeSchema);
        var generation = await CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(storage, storageOptions, serviceProvider.GetService<IChangeTracker>())
            {
                ScopeKey = scopeKey
            },
            cancellationToken).ConfigureAwait(false);

        var serviceKey = string.IsNullOrWhiteSpace(request.ServiceId) ? "all" : request.ServiceId;
        var matrixSet = string.IsNullOrWhiteSpace(request.TileMatrixSetId) ? "WebMercatorQuad" : request.TileMatrixSetId;
        return new TileSeedCacheContext(storage, storageOptions, serviceKey, matrixSet, snapshot.Etag, generation, scopeKey);
    }

    private async Task SeedOrWarmTileAsync(TileSeedUnit unit, CancellationToken cancellationToken)
    {
        var objectKey = unit.Cache is null ? null : BuildSeededTileCacheKey(unit.Cache, unit);

        if (unit.WarmMode && unit.Cache is not null && objectKey is not null)
        {
            var existing = await CloudTileCache.TryReadAsync(
                new CloudTileCacheReadRequest(unit.Cache.Storage, unit.Cache.StorageOptions, objectKey, "mvt"),
                cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return;
            }
        }

        var tileBytes = await unit.Source.Provider.GetMvtTileAsync(
            unit.Source.StorageLayerId,
            unit.X,
            unit.Y,
            unit.Z,
            query: null,
            _tileOptions,
            _tileLimits,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (unit.Cache is null || objectKey is null || tileBytes is not { Length: > 0 })
        {
            return;
        }

        await CloudTileCache.TryWriteAsync(new CloudTileCacheWriteRequest
        {
            Storage = unit.Cache.Storage,
            StorageOptions = unit.Cache.StorageOptions,
            ObjectKey = objectKey,
            Data = tileBytes,
            ContentType = MvtContentType,
            FileName = $"{unit.Z.ToString(CultureInfo.InvariantCulture)}-{unit.X.ToString(CultureInfo.InvariantCulture)}-{unit.Y.ToString(CultureInfo.InvariantCulture)}.mvt",
            Metadata = BuildSeededTileMetadata(unit.Cache, unit)
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildSeededTileCacheKey(TileSeedCacheContext cache, TileSeedUnit unit)
        => BuildSeededMvtObjectKey(
            cache.StorageOptions,
            new SeededMvtTileKeyParts(
                cache.ServiceKey,
                cache.MatrixSetId,
                cache.MetadataEtag,
                cache.Generation,
                cache.ScopeKey,
                unit.LayerId,
                unit.Source.StorageLayerId,
                unit.Z,
                unit.X,
                unit.Y));

    internal readonly record struct SeededMvtTileKeyParts(
        string ServiceKey,
        string MatrixSetId,
        string MetadataEtag,
        long Generation,
        string ScopeKey,
        int LayerId,
        int StorageLayerId,
        int Z,
        int X,
        int Y);

    internal static string BuildSeededMvtObjectKey(
        CloudStorageOptions? storageOptions,
        SeededMvtTileKeyParts parts)
    {
        var behaviorHash = CloudTileCache.Hash(string.Join(
            '|',
            parts.MetadataEtag,
            parts.ServiceKey,
            parts.LayerId.ToString(CultureInfo.InvariantCulture),
            parts.StorageLayerId.ToString(CultureInfo.InvariantCulture),
            parts.MatrixSetId.ToLowerInvariant(),
            parts.Generation.ToString(CultureInfo.InvariantCulture),
            MvtSeedDrawingRevision.ToString(CultureInfo.InvariantCulture),
            parts.ScopeKey));

        return CloudTileCache.BuildObjectKey(
            storageOptions,
            "mvt",
            "tiles",
            parts.ServiceKey,
            behaviorHash,
            parts.MatrixSetId,
            parts.Z.ToString(CultureInfo.InvariantCulture),
            parts.X.ToString(CultureInfo.InvariantCulture),
            $"{parts.Y.ToString(CultureInfo.InvariantCulture)}.mvt");
    }

    private static ImmutableDictionary<string, string> BuildSeededTileMetadata(TileSeedCacheContext cache, TileSeedUnit unit)
        => ImmutableDictionary<string, string>.Empty
            .Add("operation", unit.WarmMode ? "warm" : "seed")
            .Add("protocol", "mvt")
            .Add("serviceId", cache.ServiceKey)
            .Add("layerId", unit.LayerId.ToString(CultureInfo.InvariantCulture))
            .Add("tileMatrixSetId", cache.MatrixSetId)
            .Add("z", unit.Z.ToString(CultureInfo.InvariantCulture))
            .Add("x", unit.X.ToString(CultureInfo.InvariantCulture))
            .Add("y", unit.Y.ToString(CultureInfo.InvariantCulture))
            .Add("metadataEtag", cache.MetadataEtag);
}
