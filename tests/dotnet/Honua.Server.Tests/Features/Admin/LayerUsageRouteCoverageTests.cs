// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageRouteCoverageTests
{
    private static readonly string[] UsageMarkers =
    [
        "LayerUsageContext.",
        "ValidateLayerWithAccessV2Async",
        "ValidateCollectionWithAccessV2Async",
        "ValidateStorageCollectionWithAccessV2Async",
    ];

    private static readonly Dictionary<string, string> ExemptRouteFamilies = new(StringComparer.Ordinal)
    {
        ["GeoServices/Catalog"] = "Service directory discovery; serves no layer data.",
        ["GeoServices/GPServer"] = "Geoprocessing jobs; layer reads/writes happen inside job execution.",
        ["GeoServices/GeometryService"] = "Stateless geometry math service; serves no layer.",
        ["GeoServices/NAServer"] = "Network analysis/routing solver; serves no published layer.",
        ["GeoServices/Sharing"] = "Portal/sharing and auth metadata endpoints; serves no layer.",
        ["GeoServices/VersionManagementServer"] = "Branch versioning admin endpoints; separate audit trail.",
        ["OgcApi/Processes"] = "Geoprocessing job API; serves no published layer directly.",
        ["OgcApi/Records"] = "OGC API Records catalog metadata.",
        ["OgcApi/Styles"] = "Style definitions; serves no layer feature or tile data.",
        ["OgcClassic/Wcs20"] = "WCS 2.0 classic query URLs covered by LayerUsageRequestExtractor.",
        ["Scene"] = "3D Scene/I3S/GeoVolumes discovery and scene packets; not yet in LayerUsageRequestExtractor.",
        ["SensorThings"] = "SensorThings entity streams; separate telemetry surface.",
        ["Server/Cog"] = "Direct COG artifact streaming by object key, not published layer.",
        ["Server/Coverages"] = "Multidimensional coverage helper endpoints.",
        ["Server/Rasters"] = "Raster artifact and colormap admin/utility endpoints.",
        ["Server/Zarr"] = "Direct Zarr store access, not published catalog layer.",
    };

    [UnitTest]
    public void EveryPublishedLayerRouteFamily_RecordsUsageOrIsListedExemptWithReason()
    {
        var repoRoot = FindRepoRoot();
        var families = DiscoverRouteFamilies(repoRoot);
        families.Should().NotBeEmpty();

        var uncovered = new List<string>();
        foreach (var (family, files) in families.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            var recordsUsage = files.Any(static file =>
            {
                var text = File.ReadAllText(file);
                return UsageMarkers.Any(marker => text.Contains(marker, StringComparison.Ordinal));
            });

            if (recordsUsage)
            {
                continue;
            }

            if (!ExemptRouteFamilies.TryGetValue(family, out var reason) || string.IsNullOrWhiteSpace(reason))
            {
                uncovered.Add(family);
            }
        }

        uncovered.Should().BeEmpty(
            "every protocol route family must record layer usage after resolution or declare an exemption reason");
    }

    private static Dictionary<string, List<string>> DiscoverRouteFamilies(string repoRoot)
    {
        var families = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        AddFamilies(families, Path.Combine(repoRoot, "src", "Honua.Protocols"), prefix: null);
        AddFamilies(families, Path.Combine(repoRoot, "src", "Honua.Server", "Features", "Protocols"), prefix: "Server");
        return families;
    }

    private static void AddFamilies(Dictionary<string, List<string>> families, string rootDir, string? prefix)
    {
        var endpointFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(rootDir, "*Endpoints.cs", SearchOption.AllDirectories))
        {
            endpointFamilies.Add(ResolveFamilyName(rootDir, file, prefix));
        }

        foreach (var file in Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories))
        {
            var family = ResolveFamilyName(rootDir, file, prefix);
            if (!endpointFamilies.Contains(family))
            {
                continue;
            }

            if (!families.TryGetValue(family, out var list))
            {
                list = [];
                families[family] = list;
            }

            list.Add(file);
        }
    }

    private static string ResolveFamilyName(string rootDir, string file, string? prefix)
    {
        var relative = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
        var parts = relative.Split('/');
        if (prefix is not null)
        {
            return $"{prefix}/{parts[0]}";
        }

        if (parts[0] is "GeoServices" or "OgcApi" && parts.Length >= 3)
        {
            return $"{parts[0]}/{parts[1]}";
        }

        if (parts[0] is "OgcClassic" && parts.Length >= 3 && parts[1] is "Wfs20" or "Wcs20")
        {
            return $"{parts[0]}/{parts[1]}";
        }

        return parts[0];
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not locate repository root containing Honua.sln.");
    }
}
