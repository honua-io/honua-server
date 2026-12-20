// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Tiles;

public sealed class TileMatrixSetRegistry : ITileMatrixSetRegistry
{
    public const string WebMercatorQuadId = "WebMercatorQuad";

    public const string WorldCrs84QuadId = "WorldCRS84Quad";

    private const string WebMercatorQuadUri = "http://www.opengis.net/def/tilematrixset/OGC/1.0/WebMercatorQuad";
    private const string WebMercatorCrs = "http://www.opengis.net/def/crs/EPSG/0/3857";
    private const string WebMercatorTitle = "Web Mercator Quad";

    private const string WorldCrs84QuadUri = "http://www.opengis.net/def/tilematrixset/OGC/1.0/WorldCRS84Quad";
    private const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string WorldCrs84Title = "World CRS84 Quad";

    private const double WebMercatorExtent = SpatialConstants.WebMercatorExtent;
    private const double PixelSizeMeters = SpatialConstants.PixelSizeMeters;
    private const double DegreesPerPixel = SpatialConstants.DegreesPerPixel;
    private const int DefaultTileSize = 256;

    public static readonly ImmutableArray<string> ReservedIds =
        [WebMercatorQuadId, WorldCrs84QuadId];

    private readonly ImmutableArray<TileMatrixSetEntry> _entries;
    private readonly Dictionary<string, TileMatrixSetEntry> _entriesById;
    private readonly Dictionary<string, CustomTileMatrixSet> _customById;

    // Built-in gridset geometry is a pure function of (id, maxLevel): WebMercatorQuad and
    // WorldCRS84Quad never change after construction, so the ImmutableArray<GridLevel>
    // rebuilt on every TryGetGeometry call (once per tile/capabilities request) is cached
    // here instead of being recomputed on every call.
    private readonly ConcurrentDictionary<(string Id, int MaxLevel), GridGeometry> _builtInGeometryCache = new();

    public TileMatrixSetRegistry(IOptions<TileMatrixSetDefinitionOptions> options)
        : this(options?.Value ?? new TileMatrixSetDefinitionOptions())
    {
    }

    public TileMatrixSetRegistry(TileMatrixSetDefinitionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var entries = ImmutableArray.CreateBuilder<TileMatrixSetEntry>();
        entries.Add(new TileMatrixSetEntry
        {
            Id = WebMercatorQuadId,
            Title = WebMercatorTitle,
            Uri = WebMercatorQuadUri,
            Crs = WebMercatorCrs,
            Srid = 3857,
            IsGeographic = false,
            IsBuiltIn = true
        });
        entries.Add(new TileMatrixSetEntry
        {
            Id = WorldCrs84QuadId,
            Title = WorldCrs84Title,
            Uri = WorldCrs84QuadUri,
            Crs = Crs84,
            Srid = 4326,
            IsGeographic = true,
            IsBuiltIn = true
        });

        _customById = new Dictionary<string, CustomTileMatrixSet>(StringComparer.OrdinalIgnoreCase);
        RegisterCatalogEntries(options.Catalog, entries);
        RegisterCustomEntries(options.Custom, entries);
        RegisterCustomJsonFiles(options.CustomJsonFiles, entries);

        _entries = entries.ToImmutable();
        _entriesById = _entries.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
    }

    private void RegisterCatalogEntries(IList<string>? catalogIds, ImmutableArray<TileMatrixSetEntry>.Builder entries)
    {
        if (catalogIds is null || catalogIds.Count == 0)
        {
            return;
        }

        var includeAll = catalogIds.Any(id => string.Equals(id, TileMatrixSetJsonLoader.CatalogWildcard, StringComparison.Ordinal));
        var requested = includeAll ? (IEnumerable<string>)TileMatrixSetJsonLoader.CatalogIds : catalogIds;
        foreach (var rawId in requested)
        {
            if (string.IsNullOrWhiteSpace(rawId) || !TileMatrixSetJsonLoader.TryGetCatalogEntry(rawId.Trim(), out var definition) || definition is null)
            {
                continue;
            }

            TryAddCustomDefinition(definition, entries);
        }
    }

    private void RegisterCustomEntries(IList<CustomTileMatrixSet>? customEntries, ImmutableArray<TileMatrixSetEntry>.Builder entries)
    {
        if (customEntries is null || customEntries.Count == 0)
        {
            return;
        }

        foreach (var custom in customEntries)
        {
            TryAddCustomDefinition(custom, entries);
        }
    }

    private void RegisterCustomJsonFiles(IList<string>? filePaths, ImmutableArray<TileMatrixSetEntry>.Builder entries)
    {
        if (filePaths is null || filePaths.Count == 0)
        {
            return;
        }

        foreach (var path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            {
                continue;
            }

            try
            {
                TryAddCustomDefinition(TileMatrixSetJsonLoader.LoadFromFile(path), entries);
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.Text.Json.JsonException or System.IO.InvalidDataException)
            {
                // Startup validation reports malformed custom JSON files; skip defensively at serve time.
            }
        }
    }

    private void TryAddCustomDefinition(CustomTileMatrixSet? custom, ImmutableArray<TileMatrixSetEntry>.Builder entries)
    {
        if (custom is null || string.IsNullOrWhiteSpace(custom.Id))
        {
            return;
        }

        // Defensive: a misconfigured duplicate or reserved-id collision should have been
        // rejected at startup by TileMatrixSetOptionsValidator. Skip silently here so the
        // registry never throws while serving requests.
        if (_customById.ContainsKey(custom.Id) ||
            ReservedIds.Any(reserved => string.Equals(reserved, custom.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _customById[custom.Id] = custom;
        entries.Add(new TileMatrixSetEntry
        {
            Id = custom.Id,
            Title = string.IsNullOrWhiteSpace(custom.Title) ? custom.Id : custom.Title!,
            Uri = string.IsNullOrWhiteSpace(custom.Uri) ? custom.Id : custom.Uri!,
            Crs = custom.Crs,
            Srid = custom.Srid,
            IsGeographic = IsGeographicSrid(custom.Srid),
            IsBuiltIn = false,
            OrderedAxes = custom.OrderedAxes,
        });
    }

    public IReadOnlyList<TileMatrixSetEntry> All => _entries;

    public bool IsSupported(string tileMatrixSetId)
        => !string.IsNullOrWhiteSpace(tileMatrixSetId) && _entriesById.ContainsKey(tileMatrixSetId);

    public bool TryGet(string tileMatrixSetId, [NotNullWhen(true)] out TileMatrixSetEntry? entry)
    {
        if (!string.IsNullOrWhiteSpace(tileMatrixSetId) &&
            _entriesById.TryGetValue(tileMatrixSetId, out var found))
        {
            entry = found;
            return true;
        }

        entry = null;
        return false;
    }

    public bool TryGetGeometry(string tileMatrixSetId, int maxLevel, [NotNullWhen(true)] out GridGeometry? geometry)
    {
        if (string.IsNullOrWhiteSpace(tileMatrixSetId) || !_entriesById.TryGetValue(tileMatrixSetId, out var entry))
        {
            geometry = null;
            return false;
        }

        if (entry.IsBuiltIn)
        {
            var clampedMaxLevel = Math.Clamp(maxLevel, 0, TileMath.MaxSupportedZoomLevel);
            geometry = _builtInGeometryCache.GetOrAdd(
                (entry.Id, clampedMaxLevel),
                key => string.Equals(key.Id, WorldCrs84QuadId, StringComparison.OrdinalIgnoreCase)
                    ? BuildWorldCrs84QuadGeometry(key.MaxLevel)
                    : BuildWebMercatorQuadGeometry(key.MaxLevel));
            return true;
        }

        geometry = BuildCustomGeometry(entry, _customById[entry.Id]);
        return true;
    }

    private static GridGeometry BuildWebMercatorQuadGeometry(int maxLevel)
    {
        var clampedMaxLevel = Math.Clamp(maxLevel, 0, TileMath.MaxSupportedZoomLevel);
        var levels = ImmutableArray.CreateBuilder<GridLevel>(clampedMaxLevel + 1);
        for (var z = 0; z <= clampedMaxLevel; z++)
        {
            var matrixSize = 1L << z;
            var cellSize = (2.0 * WebMercatorExtent) / ((double)DefaultTileSize * matrixSize);
            var scaleDenominator = cellSize / PixelSizeMeters;
            levels.Add(new GridLevel(z, scaleDenominator, cellSize, matrixSize, matrixSize));
        }

        return new GridGeometry
        {
            Id = WebMercatorQuadId,
            Srid = 3857,
            IsGeographic = false,
            TopLeftX = -WebMercatorExtent,
            TopLeftY = WebMercatorExtent,
            TileWidth = DefaultTileSize,
            TileHeight = DefaultTileSize,
            Levels = levels.ToImmutable()
        };
    }

    private static GridGeometry BuildWorldCrs84QuadGeometry(int maxLevel)
    {
        var clampedMaxLevel = Math.Clamp(maxLevel, 0, TileMath.MaxSupportedZoomLevel);
        var levels = ImmutableArray.CreateBuilder<GridLevel>(clampedMaxLevel + 1);
        for (var z = 0; z <= clampedMaxLevel; z++)
        {
            // WorldCRS84Quad: at zoom 0, 2 cols x 1 row covering the full globe.
            var numRows = 1L << z;
            var numCols = numRows * 2;
            var cellSize = 180.0 / ((double)DefaultTileSize * numRows);
            var scaleDenominator = cellSize / DegreesPerPixel;
            levels.Add(new GridLevel(z, scaleDenominator, cellSize, numCols, numRows));
        }

        return new GridGeometry
        {
            Id = WorldCrs84QuadId,
            Srid = 4326,
            IsGeographic = true,
            TopLeftX = -180.0,
            TopLeftY = 90.0,
            TileWidth = DefaultTileSize,
            TileHeight = DefaultTileSize,
            Levels = levels.ToImmutable()
        };
    }

    private static GridGeometry BuildCustomGeometry(TileMatrixSetEntry entry, CustomTileMatrixSet custom)
    {
        var levels = ImmutableArray.CreateBuilder<GridLevel>(custom.Levels.Count);
        foreach (var level in custom.Levels.OrderBy(candidate => candidate.Id))
        {
            levels.Add(new GridLevel(
                level.Id,
                level.ScaleDenominator,
                level.CellSize,
                level.MatrixWidth,
                level.MatrixHeight));
        }

        var topLeftX = custom.TopLeftCorner.Length > 0 ? custom.TopLeftCorner[0] : 0.0;
        var topLeftY = custom.TopLeftCorner.Length > 1 ? custom.TopLeftCorner[1] : 0.0;

        return new GridGeometry
        {
            Id = entry.Id,
            Srid = custom.Srid,
            IsGeographic = entry.IsGeographic,
            TopLeftX = topLeftX,
            TopLeftY = topLeftY,
            TileWidth = custom.TileWidth,
            TileHeight = custom.TileHeight,
            Levels = levels.ToImmutable()
        };
    }

    // Static fallback-tier classification: this registry is a DI singleton seeded once from
    // TileMatrixSetDefinitionOptions at construction, with no async context and a lifetime that
    // cannot capture the scoped, registry-backed IGeographicSridClassifier. Custom operator-defined
    // gridsets are config-authored and rare, so the static allowlist is an acceptable answer for the
    // IsGeographic flag here; a genuinely geographic custom SRID outside the list only affects the
    // advertised gridset metadata, not query axis order.
    private static bool IsGeographicSrid(int srid)
        => GeographicSridClassifier.IsGeographicSrid(srid);
}
