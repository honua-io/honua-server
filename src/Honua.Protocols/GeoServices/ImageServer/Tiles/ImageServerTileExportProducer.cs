// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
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

        // A fresh DI scope owns the scoped raster store / metadata graph for the whole streamed
        // enumeration, so the singleton executor never captures a request-lifetime dependency.
        await using var scope = scopeFactory.CreateAsyncScope();
        var renderContext = await BuildRenderContextAsync(scope.ServiceProvider, plan, cancellationToken).ConfigureAwait(false);

        await TileExportPackagePipeline.WriteAsync(
            plan,
            destination,
            RenderTilesAsync(renderContext, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RenderTileContext> BuildRenderContextAsync(
        IServiceProvider services,
        TileExportJobPlan plan,
        CancellationToken cancellationToken)
    {
        var descriptor = (TileExportRasterSourceDescriptor)plan.Source;
        var (layerId, snapshot, resolved) = await ResolvePinnedLayerAsync(
            services, descriptor, cancellationToken).ConfigureAwait(false);
        var mosaicRule = ParseMosaicRule(descriptor.MosaicRule);
        var mergeStrategy = mosaicRule.Operation
            ?? ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
        var (timestamp, timeStart) = ResolveTimeSelection(descriptor.TimeSelection);
        var cogResolver = await ResolveCogOnlyResolverAsync(
            new CogLayerLookup
            {
                Services = services,
                Snapshot = snapshot,
                Publication = resolved.Publication,
                MergeStrategy = mergeStrategy,
                MosaicRule = descriptor.MosaicRule,
            },
            cancellationToken).ConfigureAwait(false);

        return new RenderTileContext
        {
            RasterStore = services.GetRequiredService<IRasterStore>(),
            CogResolver = cogResolver,
            Plan = plan,
            LayerId = layerId,
            MergeStrategy = mergeStrategy,
            MosaicRule = mosaicRule,
            RasterFormat = ResolveRasterFormat(plan.TileImageFormat),
            Timestamp = timestamp,
            TimeStart = timeStart,
        };
    }

    private static async Task<(int LayerId, MetadataV2GraphSnapshot Snapshot, ImageServerV2Lookups.ResolvedImageLayer Resolved)> ResolvePinnedLayerAsync(
        IServiceProvider services,
        TileExportRasterSourceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var layerId = ParseLayerId(descriptor.LayerId);
        var graphProvider = services.GetRequiredService<IMetadataV2GraphProvider>();

        // Pin the exact revision the submission captured; the source fence has already verified it is
        // still available, so a null snapshot here is a genuine mid-flight loss and fails the job.
        var snapshot = await graphProvider.GetByRevisionAsync(descriptor.MetadataRevision, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Pinned metadata revision {descriptor.MetadataRevision} is no longer available for the tile export.");
        var resolved = ImageServerV2Lookups.FindPinnedStorageLayer(snapshot, layerId)
            ?? throw new InvalidOperationException(
                $"ImageServer layer {layerId} is not present in the pinned metadata revision.");
        return (layerId, snapshot, resolved);
    }

    private readonly record struct CogLayerLookup
    {
        public required IServiceProvider Services { get; init; }
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required MetadataV2Layer Publication { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public string? MosaicRule { get; init; }
    }

    private readonly record struct RenderTileContext
    {
        public required IRasterStore RasterStore { get; init; }
        public ICogTileResolver? CogResolver { get; init; }
        public required TileExportJobPlan Plan { get; init; }
        public required int LayerId { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public required ImageServerMosaicRule MosaicRule { get; init; }
        public required RasterFormat RasterFormat { get; init; }
        public DateTimeOffset? Timestamp { get; init; }
        public DateTimeOffset? TimeStart { get; init; }
    }

    private static async Task<ICogTileResolver?> ResolveCogOnlyResolverAsync(
        CogLayerLookup lookup,
        CancellationToken cancellationToken)
    {
        if (lookup.Services.GetService<ICogTileResolver>() is not { } cogResolver)
        {
            return null;
        }

        var registrations = await ImageServerCogRasters.ListCogOnlyAsync(
            lookup.Services,
            new ImageServerCogLayer(lookup.Snapshot, lookup.Publication, []),
            cancellationToken).ConfigureAwait(false);
        if (registrations.Length == 0)
        {
            return null;
        }

        if (ImageServerExportTilesCogSupport.IsUnsupportedMosaic(lookup.MergeStrategy, lookup.MosaicRule))
        {
            throw new NotSupportedException(ImageServerExportTilesCogSupport.UnsupportedMosaicMessage);
        }

        return cogResolver;
    }

    private static async Task<byte[]?> ReadCogTileAsync(
        RenderTileContext context,
        TileExportCoordinate tile,
        CancellationToken cancellationToken)
    {
        var lookup = await context.CogResolver!.GetTileForLayerAsync(
            new CogLayerTileRequest
            {
                LayerId = context.LayerId,
                Level = tile.Level,
                Row = tile.Row,
                Col = tile.Column,
                Format = context.RasterFormat,
            },
            cancellationToken).ConfigureAwait(false);
        if (lookup.EditionGateHit)
        {
            throw new InvalidOperationException(
                "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.");
        }

        return lookup.GetResultOrThrow() is { Data.Length: > 0 } cogTile ? cogTile.Data : null;
    }

    private static async IAsyncEnumerable<TilePackageWriter.PackagedTile> RenderTilesAsync(
        RenderTileContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The grid planner yields coordinates in canonical bundle order without materializing the
        // full grid; empty tiles are skipped so the package carries only populated cells.
        foreach (var tile in TileExportGridPlanner.Create(context.Plan).Tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = context.CogResolver is not null
                ? await ReadCogTileAsync(context, tile, cancellationToken).ConfigureAwait(false)
                : await ReadStoredTileAsync(context, tile, cancellationToken).ConfigureAwait(false);
            if (bytes is not null)
            {
                yield return new TilePackageWriter.PackagedTile(tile.Level, tile.Column, tile.Row, bytes);
            }
        }
    }

    private static async Task<byte[]?> ReadStoredTileAsync(
        RenderTileContext context,
        TileExportCoordinate tile,
        CancellationToken cancellationToken)
    {
        var isLockRaster = context.MosaicRule.Method == MosaicMethod.LockRaster;
        var selected = await context.RasterStore.QueryRastersAsync(
            context.LayerId,
            new RasterSelectionQuery
            {
                Geometry = ImageServerMosaicHelpers.CreateTileEnvelope(tile.Level, tile.Row, tile.Column),
                GeometrySrid = 3857,
                Timestamp = isLockRaster ? null : context.Timestamp,
                TimeStart = isLockRaster ? null : context.TimeStart,
            },
            cancellationToken).ConfigureAwait(false);
        selected = context.MosaicRule.RestrictToLockedRasters(selected);
        if (selected.Length == 0)
        {
            return null;
        }

        var rendered = selected.Length == 1
            ? await context.RasterStore.GetImageTileAsync(
                context.LayerId, selected[0].Id, tile.Level, tile.Row, tile.Column, context.RasterFormat, cancellationToken).ConfigureAwait(false)
            : await context.RasterStore.GetMosaicImageTileAsync(
                BuildMosaicTileRequest(context, selected, tile),
                cancellationToken).ConfigureAwait(false);
        return rendered is { Data.Length: > 0 } found ? found.Data : null;
    }

    private static RasterMosaicTileRequest BuildMosaicTileRequest(
        RenderTileContext context,
        RasterInfo[] selected,
        TileExportCoordinate tile) => new()
        {
            LayerId = context.LayerId,
            RasterIds = Array.ConvertAll(selected, static raster => raster.Id),
            MergeStrategy = context.MergeStrategy,
            Ordering = context.MosaicRule.ToOrdering(),
            AttributeSort = context.MosaicRule.ToAttributeSort(),
            Format = context.RasterFormat,
            Level = tile.Level,
            Row = tile.Row,
            Col = tile.Column,
        };

    private static ImageServerMosaicRule ParseMosaicRule(string? rawMosaicRule)
    {
        if (!ImageServerMosaicRule.TryParse(rawMosaicRule, out var rule, out var error, out var isNotImplemented))
        {
            throw isNotImplemented
                ? new NotSupportedException(error)
                : new ArgumentException(error, nameof(rawMosaicRule));
        }

        if (rule.Method == MosaicMethod.Unsupported)
        {
            throw new NotSupportedException("mosaicRule mosaicMethod is not implemented on this service.");
        }

        return rule;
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
