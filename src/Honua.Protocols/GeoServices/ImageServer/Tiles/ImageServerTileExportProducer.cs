// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.ImageServer.Tiles;

internal sealed class ImageServerTileExportProducer(IServiceScopeFactory scopeFactory) : ITileExportPackageProducer
{
    public bool CanProduce(TileExportJobPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.SourceKind == TileExportSourceKind.Raster && plan.Source is TileExportRasterSourceDescriptor;
    }

    public async Task ProduceAsync(TileExportJobPlan plan, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);

        var descriptor = (TileExportRasterSourceDescriptor)plan.Source;
        var layerId = ParseLayerId(descriptor.LayerId);

        // A fresh DI scope owns the scoped raster store / metadata graph for the whole streamed
        // enumeration, so the singleton executor never captures a request-lifetime dependency.
        await using var scope = scopeFactory.CreateAsyncScope();
        var rasterStore = scope.ServiceProvider.GetRequiredService<IRasterStore>();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();

        // Pin the exact revision the submission captured; the source fence has already verified it is
        // still available, so a null snapshot here is a genuine mid-flight loss and fails the job.
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Pinned metadata revision {descriptor.MetadataRevision} is no longer available for the tile export.");
        var resolved = ImageServerV2Lookups.FindPinnedStorageLayer(snapshot, layerId)
            ?? throw new InvalidOperationException(
                $"ImageServer layer {layerId} is not present in the pinned metadata revision.");

        var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, descriptor.MosaicRule);
        var rasterFormat = ResolveRasterFormat(plan.TileImageFormat);
        var (timestamp, timeStart) = ResolveTimeSelection(descriptor.TimeSelection);
        var cogResolver = await ResolveCogOnlyResolverAsync(
            scope.ServiceProvider,
            rasterStore,
            snapshot,
            resolved.Publication,
            layerId,
            cancellationToken).ConfigureAwait(false);

        await TileExportPackagePipeline.WriteAsync(
            plan,
            destination,
            RenderTilesAsync(rasterStore, cogResolver, plan, layerId, mergeStrategy, rasterFormat, timestamp, timeStart, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ICogTileResolver?> ResolveCogOnlyResolverAsync(
        IServiceProvider serviceProvider,
        IRasterStore rasterStore,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        int layerId,
        CancellationToken cancellationToken)
    {
        var cogResolver = serviceProvider.GetService<ICogTileResolver>();
        var cogStore = serviceProvider.GetService<ICogStore>();
        if (cogResolver is null || cogStore is null
            || CogPublicationBinding.Resolve(snapshot, layerId)?.Metadata.Id != publication.Metadata.Id)
        {
            return null;
        }

        var registrations = await cogStore.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (!registrations.Any(static registration => registration.Metadata is { Width: > 0, Height: > 0 }))
        {
            return null;
        }

        var primary = await rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false);
        return primary is null ? cogResolver : null;
    }

    private static async IAsyncEnumerable<TilePackageWriter.PackagedTile> RenderTilesAsync(
        IRasterStore rasterStore,
        ICogTileResolver? cogResolver,
        TileExportJobPlan plan,
        int layerId,
        RasterMergeStrategy mergeStrategy,
        RasterFormat rasterFormat,
        DateTimeOffset? timestamp,
        DateTimeOffset? timeStart,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The grid planner yields coordinates in canonical bundle order without materializing the
        // full grid; empty tiles are skipped so the package carries only populated cells.
        foreach (var tile in TileExportGridPlanner.Create(plan).Tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cogResolver is not null)
            {
                var lookup = await cogResolver.GetTileForLayerAsync(
                    layerId, tile.Level, tile.Row, tile.Column, rasterFormat, cancellationToken).ConfigureAwait(false);
                if (lookup.EditionGateHit)
                {
                    throw new InvalidOperationException(
                        "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.");
                }

                if (lookup.Result is { Data.Length: > 0 } cogTile)
                {
                    yield return new TilePackageWriter.PackagedTile(tile.Level, tile.Column, tile.Row, cogTile.Data);
                }

                continue;
            }

            var envelope = ImageServerMosaicHelpers.CreateTileEnvelope(tile.Level, tile.Row, tile.Column);
            var selected = await rasterStore.QueryRastersAsync(
                layerId,
                new RasterSelectionQuery { Geometry = envelope, GeometrySrid = 3857, Timestamp = timestamp, TimeStart = timeStart },
                cancellationToken).ConfigureAwait(false);
            if (selected.Length == 0)
            {
                continue;
            }

            var rendered = selected.Length == 1
                ? await rasterStore.GetImageTileAsync(
                    layerId, selected[0].Id, tile.Level, tile.Row, tile.Column, rasterFormat, cancellationToken).ConfigureAwait(false)
                : await rasterStore.GetMosaicImageTileAsync(
                    layerId,
                    Array.ConvertAll(selected, static raster => raster.Id),
                    mergeStrategy,
                    tile.Level,
                    tile.Row,
                    tile.Column,
                    rasterFormat,
                    cancellationToken).ConfigureAwait(false);
            if (rendered is null || rendered.Value.Data.Length == 0)
            {
                continue;
            }

            yield return new TilePackageWriter.PackagedTile(tile.Level, tile.Column, tile.Row, rendered.Value.Data);
        }
    }

    private static int ParseLayerId(string layerId)
        => int.TryParse(layerId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"ImageServer tile-export layer id '{layerId}' is not a valid layer index.");

    private static RasterFormat ResolveRasterFormat(string imageFormat) => imageFormat switch
    {
        "JPEG" => RasterFormat.JPEG,
        _ => RasterFormat.PNG
    };

    private static (DateTimeOffset? Timestamp, DateTimeOffset? TimeStart) ResolveTimeSelection(string? timeSelection)
        => ImageServerMosaicHelpers.TryParseTime(timeSelection, out var timestamp, out var timeStart, out _)
            ? (timestamp, timeStart)
            : (null, null);
}

// The queued export confirms the pinned metadata revision is still resolvable, so it does not silently render newer or missing state under the old artifact identity.
internal sealed class ImageServerTileExportSourceFence(IServiceScopeFactory scopeFactory) : ITileExportSourceFence
{
    public TileExportSourceKind SourceKind => TileExportSourceKind.Raster;

    public async ValueTask<bool> IsAvailableAsync(TileExportJobPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Source is not TileExportRasterSourceDescriptor descriptor
            || !int.TryParse(descriptor.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out var layerId))
        {
            return false;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false);
        return snapshot is not null && ImageServerV2Lookups.FindPinnedStorageLayer(snapshot, layerId) is not null;
    }
}
