// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal readonly record struct CogExportTileSpec(
    ICogTileResolver Resolver,
    int LayerId,
    RasterFormat Format,
    ExportTileCoordinate[] Tiles);

internal readonly record struct CogExportTilesLookup(
    IMetadataV2GraphProvider GraphProvider,
    int LayerId,
    string? PublicationId,
    RasterFormat Format,
    ExportTileCoordinate[] Tiles);

internal readonly record struct CogExportValidationContext(
    HttpContext HttpContext,
    MetadataV2GraphSnapshot Snapshot,
    MetadataV2Layer Publication,
    RasterMergeStrategy MergeStrategy,
    string? MosaicRule);

internal static class ImageServerExportTilesCogSupport
{
    public const string UnsupportedMosaicMessage =
        "mosaicRule and non-default merge strategies are not supported when exporting tiles from cloud COG layers.";

    public static bool IsUnsupportedMosaic(RasterMergeStrategy mergeStrategy, string? mosaicRule)
    {
        if (mergeStrategy != RasterMergeStrategy.Newest)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(mosaicRule))
        {
            return false;
        }

        if (!ImageServerMosaicRule.TryParse(mosaicRule, out var parsed, out _, out _))
        {
            return true;
        }

        return parsed.Method != MosaicMethod.None
            || parsed.Operation is { } op && op != RasterMergeStrategy.Newest;
    }

    public static async Task<IAsyncEnumerable<TilePackageWriter.PackagedTile>?> ResolveStreamAsync(
        HttpContext context,
        CogExportTilesLookup lookup,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<ICogTileResolver>() is not { } resolver)
        {
            return null;
        }

        var snapshot = await lookup.GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = lookup.PublicationId is null
            ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, lookup.LayerId, context)
            : ImageServerV2Lookups.FindByPublicationId(snapshot, lookup.PublicationId, context);
        if (resolved is not { } resolvedLayer)
        {
            return null;
        }

        var registrations = await ImageServerCogRasters.ListCogOnlyAsync(
            context.RequestServices, new(snapshot, resolvedLayer.Publication, []), cancellationToken).ConfigureAwait(false);
        return registrations.Length > 0
            ? ReadTilesAsync(new(resolver, lookup.LayerId, lookup.Format, lookup.Tiles), cancellationToken)
            : null;
    }

    public static async Task<IResult?> ValidateAsync(
        CogExportValidationContext validation,
        CancellationToken cancellationToken)
    {
        if (validation.HttpContext.RequestServices.GetService<ICogTileResolver>() is null)
        {
            return null;
        }

        var registrations = await ImageServerCogRasters.ListCogOnlyAsync(
            validation.HttpContext.RequestServices,
            new ImageServerCogLayer(validation.Snapshot, validation.Publication, []),
            cancellationToken).ConfigureAwait(false);
        if (registrations.Length == 0)
        {
            return null;
        }

        if (!ImageServerCogRasters.IsEntitled(validation.HttpContext))
        {
            return ImageServerCogRasters.PaymentRequired(validation.HttpContext);
        }

        return IsUnsupportedMosaic(validation.MergeStrategy, validation.MosaicRule)
            ? StandardErrorHelpers.CreateNotImplemented(validation.HttpContext, UnsupportedMosaicMessage)
            : null;
    }

    public static async IAsyncEnumerable<TilePackageWriter.PackagedTile> ReadTilesAsync(
        CogExportTileSpec spec,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var tile in spec.Tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lookup = await spec.Resolver.GetTileForLayerAsync(
                spec.LayerId, tile.Z, tile.Y, tile.X, spec.Format, cancellationToken).ConfigureAwait(false);
            if (lookup.EditionGateHit)
            {
                throw new InvalidOperationException(
                    "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.");
            }

            if (lookup.Result is { Data.Length: > 0 } cogTile)
            {
                yield return new TilePackageWriter.PackagedTile(tile.Z, tile.X, tile.Y, cogTile.Data);
            }
        }
    }
}
