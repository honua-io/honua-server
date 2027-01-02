// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class LayerUsageRouteCoverageTests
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
        ["OgcClassic"] = "Classic dispatcher shell; WMS/WMTS/WFS layer usage is recorded in service handlers.",
        ["OgcClassic/Wcs20"] = "WCS 2.0 classic query URLs covered by LayerUsageRequestExtractor.",
        ["OgcClassic/Wps20"] = "WPS 2.0 classic geoprocessing endpoint; not yet instrumented with LayerUsageContext.",
        ["Scene"] = "3D Scene/I3S/GeoVolumes discovery and scene packets; not yet in LayerUsageRequestExtractor.",
        ["SensorThings"] = "SensorThings entity streams; separate telemetry surface.",
        ["Server/Cog"] = "Direct COG artifact streaming by object key, not published layer.",
        ["Server/Coverages"] = "Multidimensional coverage helper endpoints.",
        ["Server/Grpc"] = "gRPC feature service and attachment links; not yet instrumented with LayerUsageContext.",
        ["Server/Rasters"] = "Raster artifact and colormap admin/utility endpoints.",
        ["Server/Zarr"] = "Direct Zarr store access, not published catalog layer.",
    };

    [GeneratedRegex(@"\b(MapGet|MapPost|MapPut|MapDelete|MapPatch|MapMethods|MapGroup|MapGrpcService)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex RouteRegistrationRegex();

    [UnitTest]
    public void EveryPublishedLayerRouteFamily_RecordsUsageOrIsListedExemptWithReason()
    {
        var repoRoot = FindRepoRoot();
        var families = DiscoverRouteFamilies(repoRoot);
        families.Should().NotBeEmpty();

        var uncovered = FindUncoveredFamilies(families);
        uncovered.Should().BeEmpty(
            "every protocol route family must record layer usage after resolution or declare an exemption reason");
    }

    [UnitTest]
    public void ContainsUsageMarker_IgnoresCommentOnlyAndStringMarkers()
    {
        var commentOnly = """
            // LayerUsageContext.Record(context);
            /* ValidateLayerWithAccessV2Async */
            public static void Map(IEndpointRouteBuilder app) => app.MapGet("/x", () => "LayerUsageContext.");
            """;

        ContainsUsageMarker(commentOnly).Should().BeFalse();
        ContainsRouteRegistration(commentOnly).Should().BeTrue();
        ContainsUsageMarker("public static void Run() => LayerUsageContext.Record(ctx);").Should().BeTrue();
    }

    [UnitTest]
    public void DiscoverRouteFamilies_FindsNonEndpointsRouteFile_AndSplitsOgcClassicSubfolders()
    {
        var repoRoot = FindRepoRoot();
        var families = DiscoverRouteFamilies(repoRoot);

        families.Should().ContainKey("Server/Grpc");
        families.Should().ContainKey("OgcClassic/Wps20");
    }

    private static List<string> FindUncoveredFamilies(Dictionary<string, List<string>> families)
    {
        var uncovered = new List<string>();
        foreach (var (family, files) in families.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            var recordsUsage = files.Any(static file => ContainsUsageMarker(File.ReadAllText(file)));
            if (recordsUsage)
            {
                continue;
            }

            if (!ExemptRouteFamilies.TryGetValue(family, out var reason) || string.IsNullOrWhiteSpace(reason))
            {
                uncovered.Add(family);
            }
        }

        return uncovered;
    }

    private static bool ContainsRouteRegistration(string source)
        => RouteRegistrationRegex().IsMatch(StripCommentsAndStrings(source));

    private static bool ContainsUsageMarker(string source)
    {
        var code = StripCommentsAndStrings(source);
        return UsageMarkers.Any(marker => code.Contains(marker, StringComparison.Ordinal));
    }

    private static string StripCommentsAndStrings(string text)
    {
        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '@' && i + 1 < text.Length && text[i + 1] == '"')
            {
                i = SkipVerbatimString(text, i + 2);
            }
            else if (text[i] == '"')
            {
                i = SkipQuotedString(text, i + 1);
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i = SkipLineComment(text, i + 2, output);
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = SkipBlockComment(text, i + 2);
            }
            else
            {
                output.Append(text[i++]);
            }
        }

        return output.ToString();
    }

    private static int SkipVerbatimString(string text, int index)
    {
        while (index < text.Length)
        {
            if (text[index] == '"')
            {
                if (index + 1 < text.Length && text[index + 1] == '"')
                {
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        return index;
    }

    private static int SkipQuotedString(string text, int index)
    {
        while (index < text.Length)
        {
            if (text[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (text[index] == '"')
            {
                return index + 1;
            }

            index++;
        }

        return index;
    }

    private static int SkipLineComment(string text, int index, StringBuilder output)
    {
        while (index < text.Length && text[index] != '\n')
        {
            index++;
        }

        output.Append('\n');
        return index;
    }

    private static int SkipBlockComment(string text, int index)
    {
        while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
        {
            index++;
        }

        return Math.Min(text.Length, index + 2);
    }

    private static Dictionary<string, List<string>> DiscoverRouteFamilies(string repoRoot)
    {
        var families = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        AddFamilies(families, Path.Join(repoRoot, "src", "Honua.Protocols"), prefix: null);
        AddFamilies(families, Path.Join(repoRoot, "src", "Honua.Server", "Features", "Protocols"), prefix: "Server");
        return families;
    }

    private static void AddFamilies(Dictionary<string, List<string>> families, string rootDir, string? prefix)
    {
        var allFiles = Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories).ToList();
        var routeFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in allFiles)
        {
            if (ContainsRouteRegistration(File.ReadAllText(file)))
            {
                routeFamilies.Add(ResolveFamilyName(rootDir, file, prefix));
            }
        }

        foreach (var file in allFiles)
        {
            var family = ResolveFamilyName(rootDir, file, prefix);
            if (!routeFamilies.Contains(family))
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

        if (parts[0] is "GeoServices" or "OgcApi" or "OgcClassic" && parts.Length >= 3)
        {
            return $"{parts[0]}/{parts[1]}";
        }

        return parts[0];
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not locate repository root containing Honua.sln.");
    }
}
