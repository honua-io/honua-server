// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.TileOperations;

internal sealed partial class TileOperationExecutionCore
{
    private const string MvtContentType = "application/vnd.mapbox-vector-tile";

    private sealed record SeedOrWarmExecutionInput
    {
        public required TileOperationProgress Progress { get; init; }
        public required TileOperationStartRequest Request { get; init; }
        public required IMetadataV2GraphProvider GraphProvider { get; init; }
        public required IReadOnlyDictionary<int, TileSource> TileSources { get; init; }
        public required IServiceProvider ServiceProvider { get; init; }
        public required bool WarmMode { get; init; }
    }

    private sealed record TileSeedCacheContext
    {
        public required ICloudFileStorage Storage { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
        public required string MatrixSetId { get; init; }
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required long Generation { get; init; }
        public required string ScopeKey { get; init; }
        public TileOptions? TileOptions { get; init; }

        public bool CanStoreTilesOf(TileSource source)
            => source.TilesAreCacheable && CloudTileCache.CanStoreTilesOf(Snapshot, source.StorageLayerId);
    }

    private sealed record TileSeedUnit
    {
        public required TileSource Source { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public TileSeedCacheContext? Cache { get; init; }
    }

    private sealed record SeedCacheResolveInput
    {
        public required IMetadataV2GraphProvider GraphProvider { get; init; }
        public required IServiceProvider ServiceProvider { get; init; }
        public TileOptions? TileOptions { get; init; }
    }

    internal sealed record SeededMvtTileKeyParts
    {
        public required string MatrixSetId { get; init; }
        public required string MetadataEtag { get; init; }
        public required long Generation { get; init; }
        public required string ScopeKey { get; init; }
        public required int StorageLayerId { get; init; }
        public string? ResourceId { get; init; }
        public string? StorageBindingId { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public TileOptions? TileOptions { get; init; }
    }

    private static async Task<TileSeedCacheContext?> ResolveSeedCacheContextAsync(
        SeedCacheResolveInput input,
        CancellationToken cancellationToken)
    {
        var storage = input.ServiceProvider.GetService<ICloudFileStorage>();
        var storageOptions = input.ServiceProvider.GetService<IOptions<CloudStorageOptions>>()?.Value;
        if (storage is null || storageOptions?.Enabled == false)
        {
            return null;
        }

        var snapshot = await input.GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? input.ServiceProvider.GetService<ISchemaContext>()?.CurrentSchema
            ?? string.Empty;
        var scopeKey = CloudTileCache.FormatScopeKey(tenantId: null, activeSchema);
        var generation = await CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(storage, storageOptions, input.ServiceProvider.GetService<IChangeTracker>())
            {
                ScopeKey = scopeKey
            },
            cancellationToken).ConfigureAwait(false);

        return new TileSeedCacheContext
        {
            Storage = storage,
            StorageOptions = storageOptions,
            MatrixSetId = MvtTileCache.DefaultMatrixSetId,
            Snapshot = snapshot,
            Generation = generation,
            ScopeKey = scopeKey,
            TileOptions = input.TileOptions
        };
    }

    private sealed record TileSeedWriteTarget(string? ObjectKey, string Operation);

    private Task SeedTileAsync(TileSeedUnit unit, CancellationToken cancellationToken)
        => RenderAndWriteTileAsync(
            unit,
            new TileSeedWriteTarget(unit.Cache is null ? null : BuildSeededTileCacheKey(unit.Cache, unit), "seed"),
            cancellationToken);

    private async Task WarmTileAsync(TileSeedUnit unit, CancellationToken cancellationToken)
    {
        var objectKey = unit.Cache is null ? null : BuildSeededTileCacheKey(unit.Cache, unit);
        if (unit.Cache is not null && objectKey is not null)
        {
            var existing = await CloudTileCache.TryReadAsync(
                new CloudTileCacheReadRequest
                {
                    Storage = unit.Cache.Storage,
                    StorageOptions = unit.Cache.StorageOptions,
                    ObjectKey = objectKey,
                    Protocol = "mvt"
                },
                cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return;
            }
        }

        await RenderAndWriteTileAsync(unit, new TileSeedWriteTarget(objectKey, "warm"), cancellationToken).ConfigureAwait(false);
    }

    private async Task RenderAndWriteTileAsync(
        TileSeedUnit unit,
        TileSeedWriteTarget target,
        CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(unit.Source.Publication);
        // The tile routes serve these bytes, so they are drawn with the query those routes run.
        var servedQuery = VectorTileExecution.CreateQuery(unit.Source.Resource?.ReadSrid() ?? SpatialReference.WGS84.Wkid);
        var tileBytes = await unit.Source.Provider.GetMvtTileAsync(
            unit.Source.StorageLayerId, unit.X, unit.Y, unit.Z,
            servedQuery, _tileOptions, _tileLimits, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (unit.Cache is null || target.ObjectKey is null || tileBytes is not { Length: > 0 })
        {
            return;
        }

        await CloudTileCache.WriteOrThrowAsync(new CloudTileCacheWriteRequest
        {
            Storage = unit.Cache.Storage,
            StorageOptions = unit.Cache.StorageOptions,
            ObjectKey = target.ObjectKey,
            Data = tileBytes,
            ContentType = MvtContentType,
            FileName = $"{unit.Z.ToString(CultureInfo.InvariantCulture)}-{unit.X.ToString(CultureInfo.InvariantCulture)}-{unit.Y.ToString(CultureInfo.InvariantCulture)}.mvt",
            Metadata = BuildSeededTileMetadata(unit.Cache, unit, target.Operation)
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record TileSeedOperationArgs
    {
        public required TileOperationProgress Progress { get; init; }
        public required TileOperationStartRequest Request { get; init; }
        public required IMetadataV2GraphProvider GraphProvider { get; init; }
        public required IReadOnlyDictionary<int, TileSource> TileSources { get; init; }
        public required IServiceProvider ServiceProvider { get; init; }
    }

    private static SeedOrWarmExecutionInput CreateSeedInput(TileSeedOperationArgs args)
        => new() { Progress = args.Progress, Request = args.Request, GraphProvider = args.GraphProvider, TileSources = args.TileSources, ServiceProvider = args.ServiceProvider, WarmMode = false };

    private static SeedOrWarmExecutionInput CreateWarmInput(TileSeedOperationArgs args)
        => new() { Progress = args.Progress, Request = args.Request, GraphProvider = args.GraphProvider, TileSources = args.TileSources, ServiceProvider = args.ServiceProvider, WarmMode = true };

    private Task ProcessSeedUnitAsync(TileSeedUnit unit, CancellationToken cancellationToken)
        => SeedTileAsync(unit, cancellationToken);

    private Task ProcessWarmUnitAsync(TileSeedUnit unit, CancellationToken cancellationToken)
        => WarmTileAsync(unit, cancellationToken);

    private static string BuildSeededTileCacheKey(TileSeedCacheContext cache, TileSeedUnit unit)
        => BuildSeededMvtObjectKey(cache.StorageOptions, new SeededMvtTileKeyParts
        {
            MatrixSetId = cache.MatrixSetId,
            MetadataEtag = cache.Snapshot.Etag,
            Generation = cache.Generation,
            ScopeKey = cache.ScopeKey,
            StorageLayerId = unit.Source.StorageLayerId,
            ResourceId = unit.Source.Resource?.Metadata.Id,
            StorageBindingId = unit.Source.StorageBindingId,
            Z = unit.Z,
            X = unit.X,
            Y = unit.Y,
            TileOptions = cache.TileOptions
        });

    internal static string BuildSeededMvtObjectKey(CloudStorageOptions? storageOptions, SeededMvtTileKeyParts parts)
        => MvtTileCache.BuildObjectKey(
            storageOptions,
            new MvtTileCacheKeyParts
            {
                ServiceKey = MvtTileCacheAddress.ServiceKey,
                MatrixSetId = parts.MatrixSetId,
                MetadataEtag = parts.MetadataEtag,
                Generation = parts.Generation,
                ScopeKey = parts.ScopeKey,
                LayerKey = MvtTileCacheAddress.LayerKey(parts.StorageLayerId, parts.ResourceId, parts.StorageBindingId),
                StorageLayerId = parts.StorageLayerId,
                Z = parts.Z,
                X = parts.X,
                Y = parts.Y,
                RenderOptionsFingerprint = MvtTileCache.BuildRenderOptionsFingerprint(parts.TileOptions)
            });

    private static ImmutableDictionary<string, string> BuildSeededTileMetadata(
        TileSeedCacheContext cache,
        TileSeedUnit unit,
        string operation)
        => ImmutableDictionary<string, string>.Empty
            .Add("operation", operation)
            .Add("protocol", "mvt")
            .Add("serviceId", MvtTileCacheAddress.ServiceKey)
            .Add("layerId", MvtTileCacheAddress.LayerKey(
                unit.Source.StorageLayerId, unit.Source.Resource?.Metadata.Id, unit.Source.StorageBindingId))
            .Add("tileMatrixSetId", cache.MatrixSetId)
            .Add("z", unit.Z.ToString(CultureInfo.InvariantCulture))
            .Add("x", unit.X.ToString(CultureInfo.InvariantCulture))
            .Add("y", unit.Y.ToString(CultureInfo.InvariantCulture))
            .Add("metadataEtag", cache.Snapshot.Etag);
}
