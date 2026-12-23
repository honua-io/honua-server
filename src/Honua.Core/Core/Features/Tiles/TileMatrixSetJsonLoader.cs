// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Tiles;

public static class TileMatrixSetJsonLoader
{
    public const string CatalogWildcard = "*";
    private const string ResourcePrefix = "Honua.Core.Features.Tiles.Catalog.";
    private const string ManifestResource = ResourcePrefix + "manifest.json";
    private const int UtmZoneCount = 60;
    private static readonly UtmHemisphere NorthHemisphere = new("N", 32600, 0.0);
    private static readonly UtmHemisphere SouthHemisphere = new("S", 32700, 10_000_000.0);

    private static readonly Lazy<LoadedCatalog> _catalog = new(BuildCatalog);

    public static ImmutableArray<string> CatalogIds => _catalog.Value.Ids;

    public static IReadOnlyDictionary<string, CustomTileMatrixSet> CatalogDefinitions => _catalog.Value.Definitions;

    internal static IReadOnlyDictionary<string, double> CatalogPixelSizes => _catalog.Value.PixelSizes;

    public static CustomTileMatrixSet Parse(string json, string sourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var doc = JsonSerializer.Deserialize(json, OgcTileMatrixSetJsonContext.Default.OgcTileMatrixSetDocument)
            ?? throw new InvalidDataException($"{sourceName} did not contain a valid OGC tile matrix set document.");

        return ConvertDocument(doc, sourceName);
    }

    public static CustomTileMatrixSet LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = File.ReadAllText(path);
        return Parse(json, path);
    }

    internal static bool IsCatalogId(string id)
        => !string.IsNullOrWhiteSpace(id) && _catalog.Value.Definitions.ContainsKey(id);

    internal static CustomTileMatrixSet? GetCatalogEntry(string id)
        => _catalog.Value.Definitions.GetValueOrDefault(id);

    private static CustomTileMatrixSet ConvertDocument(OgcTileMatrixSetDocument doc, string sourceName)
    {
        if (doc.TileMatrices.Count == 0)
        {
            throw new InvalidDataException($"{sourceName} must define at least one tile matrix.");
        }

        RejectVariableMatrixWidths(doc, sourceName);
        ValidateUniformMatrixGeometry(doc, sourceName);
        var first = doc.TileMatrices[0];
        var levels = BuildLevels(doc.TileMatrices, sourceName);

        return new CustomTileMatrixSet
        {
            Id = doc.Id,
            Title = doc.Title,
            Uri = doc.Uri,
            Crs = doc.Crs,
            Srid = ParseSridFromCrs(doc.Crs, sourceName),
            TopLeftCorner = ShouldSwapAxes(doc.OrderedAxes)
                ? ResolveTopLeftCornerSwapped(first.PointOfOrigin)
                : ResolveTopLeftCornerDirect(first.PointOfOrigin),
            OrderedAxes = doc.OrderedAxes,
            TileWidth = first.TileWidth,
            TileHeight = first.TileHeight,
            Levels = levels,
        };
    }

    private static void ValidateUniformMatrixGeometry(OgcTileMatrixSetDocument doc, string sourceName)
    {
        var first = doc.TileMatrices[0];
        for (var i = 1; i < doc.TileMatrices.Count; i++)
        {
            var matrix = doc.TileMatrices[i];
            if (matrix.TileWidth != first.TileWidth || matrix.TileHeight != first.TileHeight)
            {
                throw new InvalidDataException(
                    $"{sourceName} level '{matrix.Id}' uses tile dimensions {matrix.TileWidth}x{matrix.TileHeight}, differing from level '{first.Id}' ({first.TileWidth}x{first.TileHeight}).");
            }

            if (!OriginsEqual(first.PointOfOrigin, matrix.PointOfOrigin))
            {
                throw new InvalidDataException(
                    $"{sourceName} level '{matrix.Id}' has a pointOfOrigin that differs from level '{first.Id}'.");
            }
        }
    }

    private static bool OriginsEqual(double[]? first, double[]? other)
    {
        if (first is null || other is null)
        {
            return first is null && other is null;
        }

        return first.Length == other.Length && first.AsSpan().SequenceEqual(other);
    }

    private static void RejectVariableMatrixWidths(OgcTileMatrixSetDocument doc, string sourceName)
    {
        foreach (var matrix in doc.TileMatrices)
        {
            if (matrix.VariableMatrixWidths is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
            {
                throw new InvalidDataException(
                    $"{sourceName} level '{matrix.Id}' uses variableMatrixWidths, which is not supported.");
            }
        }
    }

    private static List<TileMatrixLevel> BuildLevels(List<OgcTileMatrixDocument> matrices, string sourceName)
    {
        var levels = new List<TileMatrixLevel>(matrices.Count);
        foreach (var matrix in matrices)
        {
            if (!int.TryParse(matrix.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var levelId))
            {
                throw new InvalidDataException($"{sourceName} has non-integer tile matrix id '{matrix.Id}'.");
            }

            levels.Add(new TileMatrixLevel
            {
                Id = levelId,
                ScaleDenominator = matrix.ScaleDenominator,
                CellSize = matrix.CellSize,
                MatrixWidth = matrix.MatrixWidth,
                MatrixHeight = matrix.MatrixHeight,
            });
        }

        return levels;
    }

    public static bool ShouldSwapAxes(string[]? orderedAxes)
    {
        if (orderedAxes is null || orderedAxes.Length < 2)
        {
            return false;
        }

        var first = orderedAxes[0];
        return string.Equals(first, "Lat", StringComparison.OrdinalIgnoreCase)
            || string.Equals(first, "Y", StringComparison.OrdinalIgnoreCase)
            || string.Equals(first, "N", StringComparison.OrdinalIgnoreCase);
    }

    private static double[] ResolveTopLeftCornerDirect(double[]? pointOfOrigin)
        => pointOfOrigin is { Length: 2 } ? [pointOfOrigin[0], pointOfOrigin[1]] : [];

    private static double[] ResolveTopLeftCornerSwapped(double[]? pointOfOrigin)
        => pointOfOrigin is { Length: 2 } ? [pointOfOrigin[1], pointOfOrigin[0]] : [];

    private static int ParseSridFromCrs(string crs, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            throw new InvalidDataException($"{sourceName} must specify a CRS.");
        }

        if (crs.EndsWith("/CRS84", StringComparison.OrdinalIgnoreCase)
            || crs.EndsWith(":CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        var sep = Math.Max(crs.LastIndexOf('/'), crs.LastIndexOf(':'));
        if (sep >= 0 && int.TryParse(crs[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) && srid > 0)
        {
            return srid;
        }

        throw new InvalidDataException($"{sourceName} has unsupported CRS identifier '{crs}'.");
    }

    internal static LoadedCatalog BuildCatalog()
    {
        var manifest = JsonSerializer.Deserialize(
            ReadEmbeddedResource(ManifestResource),
            OgcTileMatrixSetJsonContext.Default.TileMatrixSetCatalogManifest)
            ?? throw new InvalidDataException("Embedded tile matrix set catalog manifest is invalid.");

        var definitions = new Dictionary<string, CustomTileMatrixSet>(StringComparer.OrdinalIgnoreCase);
        var pixelSizes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var ids = ImmutableArray.CreateBuilder<string>();

        foreach (var entry in manifest.Entries)
        {
            var json = ReadEmbeddedResource(ResourcePrefix + entry.File);
            var definition = Parse(json, entry.File);
            definitions[definition.Id] = definition;
            pixelSizes[definition.Id] = entry.PixelSizeMeters ?? SpatialConstants.PixelSizeMeters;
            ids.Add(definition.Id);
        }

        var state = new CatalogBuildState(ids, definitions, pixelSizes);
        AppendUtmZones(manifest.UtmTemplate, state);
        return new LoadedCatalog(ids.ToImmutable(), definitions, pixelSizes);
    }

    private static void AppendUtmZones(string? templateId, CatalogBuildState state)
    {
        if (string.IsNullOrWhiteSpace(templateId) || !state.Definitions.TryGetValue(templateId, out var template))
        {
            return;
        }

        for (var zone = 1; zone <= UtmZoneCount; zone++)
        {
            state.AddUtmZone(template, zone, NorthHemisphere);
            state.AddUtmZone(template, zone, SouthHemisphere);
        }
    }

    private static string ReadEmbeddedResource(string resourceName)
    {
        var assembly = typeof(TileMatrixSetJsonLoader).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing embedded tile matrix set resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private readonly record struct UtmHemisphere(string Suffix, int BaseSrid, double NorthingOffset);

    private sealed record CatalogBuildState(
        ImmutableArray<string>.Builder Ids,
        Dictionary<string, CustomTileMatrixSet> Definitions,
        Dictionary<string, double> PixelSizes)
    {
        public void AddUtmZone(CustomTileMatrixSet template, int zone, UtmHemisphere hemisphere)
        {
            var srid = hemisphere.BaseSrid + zone;
            var id = string.Create(CultureInfo.InvariantCulture, $"UTM{zone:00}{hemisphere.Suffix}WGS84Quad");
            var northing = template.TopLeftCorner[1] + hemisphere.NorthingOffset;

            Definitions[id] = new CustomTileMatrixSet
            {
                Id = id,
                Title = string.Create(CultureInfo.InvariantCulture, $"WGS 84 / UTM zone {zone:00}{hemisphere.Suffix} Quad"),
                Uri = $"https://honua.io/def/tms/{id}",
                Crs = string.Create(CultureInfo.InvariantCulture, $"http://www.opengis.net/def/crs/EPSG/0/{srid}"),
                Srid = srid,
                TopLeftCorner = [template.TopLeftCorner[0], northing],
                TileWidth = template.TileWidth,
                TileHeight = template.TileHeight,
                Levels = template.Levels,
            };
            PixelSizes[id] = SpatialConstants.PixelSizeMeters;
            Ids.Add(id);
        }
    }

    internal sealed record LoadedCatalog(
        ImmutableArray<string> Ids,
        Dictionary<string, CustomTileMatrixSet> Definitions,
        Dictionary<string, double> PixelSizes);
}
