// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Protocols.Stac.Models;

namespace Honua.Protocols.Stac.Services;

internal sealed record StacGeoZarrDiscoveryProjection
{
    public required ImmutableDictionary<string, object?> ItemProperties { get; init; }

    public required ImmutableArray<string> StacExtensions { get; init; }

    public required StacAsset Asset { get; init; }

    public required ImmutableDictionary<string, object?> CollectionSummaries { get; init; }

    public GeoZarrTileMatrixSetDescriptor? TileMatrixSet { get; init; }
}

internal static class StacGeoZarrDiscoveryAdapter
{
    public const string ZarrMediaType = "application/vnd+zarr";

    public static StacGeoZarrDiscoveryProjection? Build(ZarrStoreMetadata metadata, string assetHref)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetHref);

        if (GeoZarrDiscoveryProjection.Project(metadata) is not { } discovery)
        {
            return null;
        }

        return new StacGeoZarrDiscoveryProjection
        {
            ItemProperties = BuildItemProperties(discovery),
            StacExtensions = [.. discovery.StacExtensions],
            Asset = BuildAsset(assetHref, discovery),
            CollectionSummaries = BuildCollectionSummaries(discovery),
            TileMatrixSet = discovery.TileMatrixSet,
        };
    }

    private static ImmutableDictionary<string, object?> BuildItemProperties(GeoZarrDiscoveryMetadata discovery)
    {
        var props = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
        props["proj:code"] = discovery.ProjCode;
        if (discovery.ProjEpsg is { } epsg)
        {
            props["proj:epsg"] = epsg;
        }

        if (!string.IsNullOrWhiteSpace(discovery.ProjWkt2))
        {
            props["proj:wkt2"] = discovery.ProjWkt2;
        }

        if (discovery.ProjTransform is { Length: 6 } transform)
        {
            props["proj:transform"] = transform;
        }

        props["proj:bbox"] = discovery.ProjBbox;
        if (discovery.ResolutionLevels.Length > 0)
        {
            var finest = discovery.ResolutionLevels[0];
            props["gsd"] = Math.Sqrt(finest.ResolutionX * finest.ResolutionY);
        }

        return props.ToImmutable();
    }

    private static StacAsset BuildAsset(string assetHref, GeoZarrDiscoveryMetadata discovery)
        => new()
        {
            Href = assetHref,
            Title = "GeoZarr Multiscale Store",
            Type = ZarrMediaType,
            Roles = [.. discovery.AssetRoles],
        };

    private static ImmutableDictionary<string, object?> BuildCollectionSummaries(GeoZarrDiscoveryMetadata discovery)
    {
        var summaries = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
        summaries["proj:code"] = new[] { discovery.ProjCode };
        if (discovery.ProjEpsg is { } epsg)
        {
            summaries["proj:epsg"] = new[] { epsg };
        }

        if (discovery.ResolutionLevels.Length > 0)
        {
            var gsds = discovery.ResolutionLevels
                .Select(static level => Math.Sqrt(level.ResolutionX * level.ResolutionY))
                .Distinct()
                .OrderBy(static value => value)
                .ToArray();
            summaries["gsd"] = gsds;
            summaries["geozarr:resolution_levels"] = discovery.ResolutionLevels;
        }

        return summaries.ToImmutable();
    }
}
