// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.IO.Compression;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed record ShapefileArchiveDataset(
    string BaseName,
    ZipArchiveEntry ShpEntry,
    ZipArchiveEntry DbfEntry)
{
    public required string DisplayName { get; init; }

    public ZipArchiveEntry? ShxEntry { get; init; }

    public ZipArchiveEntry? PrjEntry { get; init; }

    public ZipArchiveEntry? CpgEntry { get; init; }
}

// A zip often carries several shapefiles. Importing one of them silently would load the wrong data
// under the caller's table name, so the caller names one with sourceLayer, as for multi-layer GeoPackages.
internal static class ShapefileArchiveDatasets
{
    private const int MaxListedDatasets = 20;
    private const int MaxListedNameLength = 80;

    private static readonly FrozenSet<string> _componentExtensions = new[]
        {
            ".shp", ".dbf", ".shx", ".prj", ".cpg"
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static ShapefileArchiveDataset Select(ZipArchive archive, string? sourceLayer)
    {
        var datasets = FindDatasets(archive);
        if (datasets.Count == 0)
        {
            throw new InvalidDataException("Zip does not contain required .shp and .dbf files.");
        }

        if (string.IsNullOrWhiteSpace(sourceLayer))
        {
            return datasets.Count == 1
                ? datasets[0]
                : throw new InvalidDataException(
                    $"This zip has {datasets.Count} shapefiles ({ListNames(datasets)}); choose one with sourceLayer.");
        }

        var requested = sourceLayer.Trim();
        var matches = datasets
            .Where(dataset => string.Equals(dataset.DisplayName, requested, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
        {
            matches = datasets
                .Where(dataset => string.Equals(dataset.BaseName, requested, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return matches.Count == 1
            ? matches[0]
            : throw new InvalidDataException(
                $"This zip has no shapefile named '{ImportMessageText.Excerpt(requested, MaxListedNameLength)}'. Its shapefiles are: {ListNames(datasets)}. Choose one with sourceLayer.");
    }

    private static List<ShapefileArchiveDataset> FindDatasets(ZipArchive archive)
    {
        var groups = new Dictionary<string, ComponentGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var extension = Path.GetExtension(entry.Name);
            var baseName = Path.GetFileNameWithoutExtension(entry.Name);
            if (string.IsNullOrWhiteSpace(baseName) || !_componentExtensions.Contains(extension)
                || OperatingSystemArchiveEntries.IsOperatingSystemMetadata(entry))
            {
                continue;
            }

            var displayName = DisplayNameOf(entry, baseName);
            if (!groups.TryGetValue(displayName, out var group))
            {
                group = new ComponentGroup(baseName, displayName);
                groups.Add(displayName, group);
            }

            group.Add(extension, entry);
        }

        return [.. groups.Values.Select(group => group.ToDataset()).OfType<ShapefileArchiveDataset>()];
    }

    private static string DisplayNameOf(ZipArchiveEntry entry, string baseName)
    {
        var normalizedName = entry.FullName.Replace('\\', '/').TrimStart('/');
        var slashIndex = normalizedName.LastIndexOf('/');
        return slashIndex >= 0 ? string.Concat(normalizedName[..slashIndex], "/", baseName) : baseName;
    }

    private static string ListNames(List<ShapefileArchiveDataset> datasets)
        => string.Join(", ", datasets.Take(MaxListedDatasets).Select(dataset => ImportMessageText.Excerpt(dataset.DisplayName, MaxListedNameLength)))
            + (datasets.Count > MaxListedDatasets ? $" and {datasets.Count - MaxListedDatasets} more" : string.Empty);

    private sealed class ComponentGroup(string baseName, string displayName)
    {
        private readonly Dictionary<string, ZipArchiveEntry> _components = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string extension, ZipArchiveEntry entry)
        {
            if (!_components.TryAdd(extension, entry))
            {
                throw new InvalidDataException(
                    $"This zip holds more than one '{ImportMessageText.Excerpt(displayName, MaxListedNameLength)}{extension.ToLowerInvariant()}' "
                    + "(names that differ only in letter case); keep one and import again.");
            }
        }

        public ShapefileArchiveDataset? ToDataset()
        {
            if (!_components.TryGetValue(".shp", out var shp) || !_components.TryGetValue(".dbf", out var dbf))
            {
                return null;
            }

            return new ShapefileArchiveDataset(baseName, shp, dbf)
            {
                DisplayName = displayName,
                ShxEntry = _components.GetValueOrDefault(".shx"),
                PrjEntry = _components.GetValueOrDefault(".prj"),
                CpgEntry = _components.GetValueOrDefault(".cpg")
            };
        }
    }
}
