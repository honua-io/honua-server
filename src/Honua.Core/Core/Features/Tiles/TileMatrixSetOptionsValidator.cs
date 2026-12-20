// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Tiles;

public sealed class TileMatrixSetOptionsValidator : OptionsValidator<TileMatrixSetDefinitionOptions>
{
    protected override void ValidateOptions(TileMatrixSetDefinitionOptions options, List<string> failures)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ValidateCatalog(options.Catalog, failures);
        ValidateCustomList(options.Custom, seenIds, failures);
        ValidateCustomJsonFiles(options.CustomJsonFiles, seenIds, failures);
    }

    internal static IReadOnlyList<string> ValidateDefinition(
        CustomTileMatrixSet entry,
        string label,
        double pixelSizeMeters = SpatialConstants.PixelSizeMeters)
    {
        var failures = new List<string>();
        ValidateMetadata(entry, label, failures);
        ValidateLevels(new LevelValidationContext(entry, label, pixelSizeMeters), failures);
        return failures;
    }

    private static void ValidateCatalog(IList<string>? catalogIds, List<string> failures)
    {
        if (catalogIds is null || catalogIds.Count == 0)
        {
            return;
        }

        for (var index = 0; index < catalogIds.Count; index++)
        {
            var id = catalogIds[index];
            if (string.IsNullOrWhiteSpace(id))
            {
                failures.Add($"TileMatrixSets:Catalog[{index}] must be a non-empty tile matrix set identifier or '{TileMatrixSetJsonLoader.CatalogWildcard}'.");
                continue;
            }

            var trimmed = id.Trim();
            if (!string.Equals(trimmed, TileMatrixSetJsonLoader.CatalogWildcard, StringComparison.Ordinal)
                && !TileMatrixSetJsonLoader.IsCatalogId(trimmed))
            {
                failures.Add($"TileMatrixSets:Catalog '{trimmed}' is not a known built-in catalogue tile matrix set.");
            }
        }
    }

    private static void ValidateCustomList(
        IList<CustomTileMatrixSet>? customEntries,
        HashSet<string> seenIds,
        List<string> failures)
    {
        if (customEntries is null || customEntries.Count == 0)
        {
            return;
        }

        for (var index = 0; index < customEntries.Count; index++)
        {
            var entry = customEntries[index];
            var label = string.IsNullOrWhiteSpace(entry.Id)
                ? $"TileMatrixSets:Custom[{index}]"
                : $"TileMatrixSets:Custom '{entry.Id}'";

            ValidateIdentity(entry.Id, label, new JsonFileContext(seenIds, failures));
            ValidateMetadata(entry, label, failures);
            ValidateLevels(new LevelValidationContext(entry, label, SpatialConstants.PixelSizeMeters), failures);
        }
    }

    private static void ValidateCustomJsonFiles(
        IList<string>? filePaths,
        HashSet<string> seenIds,
        List<string> failures)
    {
        if (filePaths is null || filePaths.Count == 0)
        {
            return;
        }

        for (var index = 0; index < filePaths.Count; index++)
        {
            var path = filePaths[index];
            var label = $"TileMatrixSets:CustomJsonFiles[{index}]";
            if (string.IsNullOrWhiteSpace(path))
            {
                failures.Add($"{label} must specify a non-empty file path.");
                continue;
            }

            if (!File.Exists(path))
            {
                failures.Add($"{label} '{path}' does not exist.");
                continue;
            }

            TryValidateJsonFile(path, label, new JsonFileContext(seenIds, failures));
        }
    }

    private static void TryValidateJsonFile(string path, string label, JsonFileContext context)
    {
        CustomTileMatrixSet entry;
        try
        {
            entry = TileMatrixSetJsonLoader.LoadFromFile(path);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            context.Failures.Add($"{label} '{path}' could not be loaded: {ex.Message}");
            return;
        }

        var entryLabel = string.IsNullOrWhiteSpace(entry.Id) ? label : $"{label} '{entry.Id}'";
        ValidateIdentity(entry.Id, entryLabel, context);
        ValidateMetadata(entry, entryLabel, context.Failures);
        ValidateLevels(new LevelValidationContext(entry, entryLabel, SpatialConstants.PixelSizeMeters), context.Failures);
    }

    private static void ValidateIdentity(string id, string label, JsonFileContext context)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            context.Failures.Add($"{label} must have a non-empty Id.");
            return;
        }

        context.Failures.AddRange(TileMatrixSetRegistry.ReservedIds
            .Where(reserved => string.Equals(reserved, id, StringComparison.OrdinalIgnoreCase))
            .Select(reserved => $"{label} collides with the reserved built-in tile matrix set '{reserved}'."));

        if (TileMatrixSetJsonLoader.TryGetCatalogEntry(id, out var catalogEntry) && catalogEntry is not null)
        {
            context.Failures.Add($"{label} collides with the built-in catalogue tile matrix set '{catalogEntry.Id}'.");
        }

        if (!context.SeenIds.Add(id))
        {
            context.Failures.Add($"{label} is a duplicate tile matrix set identifier.");
        }
    }

    private static void ValidateMetadata(CustomTileMatrixSet entry, string label, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(entry.Crs))
        {
            failures.Add($"{label} must specify a Crs.");
        }

        if (entry.Srid <= 0)
        {
            failures.Add($"{label} must specify a positive Srid.");
        }

        if (entry.MetersPerUnit is { } metersPerUnit && (!double.IsFinite(metersPerUnit) || metersPerUnit <= 0))
        {
            failures.Add($"{label} MetersPerUnit must be finite and positive.");
        }

        if (entry.TileWidth <= 0 || entry.TileHeight <= 0)
        {
            failures.Add($"{label} must have positive TileWidth and TileHeight.");
        }

        if (entry.TopLeftCorner is null || entry.TopLeftCorner.Length != 2)
        {
            failures.Add($"{label} must specify a TopLeftCorner with exactly two values [x, y].");
        }
    }

    private static void ValidateLevels(LevelValidationContext context, List<string> failures)
    {
        var (entry, label, pixelSizeMeters) = context;
        if (entry.Levels is null || entry.Levels.Count == 0)
        {
            failures.Add($"{label} must define at least one level.");
            return;
        }

        var seenLevelIds = new HashSet<int>();
        double? previousScaleDenominator = null;
        var sortedLevels = new List<TileMatrixLevel>(entry.Levels);
        sortedLevels.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        foreach (var level in sortedLevels)
        {
            ValidateLevel(context, level, new LevelCheckState(seenLevelIds, failures));
            if (previousScaleDenominator is { } previous && level.ScaleDenominator >= previous)
            {
                failures.Add(
                    $"{label} level {level.Id} ScaleDenominator must be strictly smaller than the previous level (scale denominators must decrease as level increases).");
            }

            if (level.ScaleDenominator > 0)
            {
                previousScaleDenominator = level.ScaleDenominator;
            }
        }
    }

    private static void ValidateLevel(LevelValidationContext context, TileMatrixLevel level, LevelCheckState state)
    {
        var label = context.Label;
        if (!state.SeenLevelIds.Add(level.Id))
        {
            state.Failures.Add($"{label} has a duplicate level id {level.Id}.");
        }

        if (!double.IsFinite(level.ScaleDenominator) || level.ScaleDenominator <= 0)
        {
            state.Failures.Add($"{label} level {level.Id} must have a positive ScaleDenominator.");
        }

        if (!double.IsFinite(level.CellSize) || level.CellSize <= 0)
        {
            state.Failures.Add($"{label} level {level.Id} must have a positive CellSize.");
        }

        if (level.MatrixWidth <= 0 || level.MatrixHeight <= 0)
        {
            state.Failures.Add($"{label} level {level.Id} must have positive MatrixWidth and MatrixHeight.");
        }

        ValidateCellSizeRatio(context, level, state.Failures);
    }

    private static void ValidateCellSizeRatio(LevelValidationContext context, TileMatrixLevel level, List<string> failures)
    {
        if (!double.IsFinite(level.ScaleDenominator) || level.ScaleDenominator <= 0
            || !double.IsFinite(level.CellSize) || level.CellSize <= 0)
        {
            return;
        }

        var (entry, label, pixelSizeMeters) = context;
        var isGeographic = GeographicSridClassifier.IsGeographicOrUnlistedGeographicRangeSrid(entry.Srid);
        var metersPerUnit = entry.MetersPerUnit ??
            (isGeographic ? SpatialConstants.WebMercatorExtent / 180.0 : 1.0);
        var expectedCellSize = level.ScaleDenominator * pixelSizeMeters / metersPerUnit;
        var relativeTolerance = isGeographic && !entry.MetersPerUnit.HasValue ? 1e-2 : 1e-6;
        var tolerance = Math.Max(1e-12, Math.Abs(expectedCellSize) * relativeTolerance);
        if (Math.Abs(level.CellSize - expectedCellSize) > tolerance)
        {
            failures.Add(
                $"{label} level {level.Id} CellSize {level.CellSize:R} contradicts ScaleDenominator {level.ScaleDenominator:R}; expected approximately {expectedCellSize:R} CRS units/pixel.");
        }
    }

    private readonly record struct LevelValidationContext(CustomTileMatrixSet Entry, string Label, double PixelSizeMeters);

    private readonly record struct LevelCheckState(HashSet<int> SeenLevelIds, List<string> Failures);

    private readonly record struct JsonFileContext(HashSet<string> SeenIds, List<string> Failures);
}
