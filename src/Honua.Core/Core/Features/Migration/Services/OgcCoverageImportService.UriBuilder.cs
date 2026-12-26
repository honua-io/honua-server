// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcCoverageImportService
{
    private sealed record CoverageUriContext
    {
        public required Uri ServiceUri { get; init; }

        public required string ServiceType { get; init; }

        public required MigrationSourceInventoryArtifact Inventory { get; init; }

        public required MigrationInventoryResource Resource { get; init; }

        public string? Version { get; init; }

        public required string OutputFormat { get; init; }
    }

    internal static string? TryGetSupportedWcsVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var trimmed = version.Trim();
        return trimmed.StartsWith("1.", StringComparison.Ordinal)
               || trimmed.StartsWith("2.", StringComparison.Ordinal)
            ? trimmed
            : null;
    }

    internal static string ResolveWcsVersion(string? explicitVersion, string? inventoryVersion)
        => !string.IsNullOrWhiteSpace(explicitVersion)
            ? explicitVersion.Trim()
            : TryGetSupportedWcsVersion(inventoryVersion) ?? "2.0.1";

    private static Uri BuildGetCoverageUri(CoverageUriContext context)
    {
        var coverageId = context.Resource.Name;
        if (string.Equals(context.ServiceType, "OGC API Coverages", StringComparison.Ordinal))
        {
            return BuildOgcApiCoverageUri(context.ServiceUri, coverageId, context.OutputFormat);
        }

        // WCS path (1.x or 2.x). Honor the inventory source version when the request omits one,
        // defaulting to 2.0.1 when neither specifies a supported WCS version.
        var resolvedVersion = ResolveWcsVersion(context.Version, context.Inventory.Source.Version);
        var query = BuildWcsGetCoverageQuery(context, resolvedVersion);
        return new UriBuilder(context.ServiceUri)
        {
            Query = MigrationSourceUrls.BuildQuery(context.ServiceUri.Query, query)
        }.Uri;
    }

    private static Uri BuildOgcApiCoverageUri(Uri serviceUri, string coverageId, string outputFormat)
    {
        var builder = new UriBuilder(serviceUri);
        var basePath = builder.Path.TrimEnd('/');
        if (basePath.EndsWith("/collections", StringComparison.OrdinalIgnoreCase))
        {
            basePath = basePath[..^"/collections".Length];
        }

        builder.Path = $"{basePath}/collections/{Uri.EscapeDataString(coverageId)}/coverage";
        builder.Query = MigrationSourceUrls.BuildQuery(
            builder.Query,
            new Dictionary<string, string?>
            {
                ["f"] = outputFormat == CogFormat ? "tif" : "geotiff"
            });
        return builder.Uri;
    }

    private static Dictionary<string, string?> BuildWcsGetCoverageQuery(CoverageUriContext context, string resolvedVersion)
    {
        var coverageId = context.Resource.Name;
        var format = context.OutputFormat == CogFormat
            ? "image/tiff;application=geotiff;profile=cloud-optimized"
            : "image/tiff";
        var query = new Dictionary<string, string?>
        {
            ["service"] = "WCS",
            ["version"] = resolvedVersion,
            ["request"] = "GetCoverage",
            ["format"] = format
        };

        if (resolvedVersion.StartsWith("2.", StringComparison.Ordinal))
        {
            query["coverageId"] = coverageId;
        }
        else if (resolvedVersion.StartsWith("1.1", StringComparison.Ordinal))
        {
            query["identifier"] = coverageId;
            AddWcs11CoverageParameters(query, context.Inventory, context.Resource);
        }
        else
        {
            query["coverage"] = coverageId;
            AddWcs10CoverageParameters(query, context.Inventory, context.Resource);
        }

        return query;
    }

    private static void AddWcs11CoverageParameters(
        Dictionary<string, string?> query,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        var (xAxis, yAxis) = FindSpatialAxes(inventory, resource.Id);
        if (FormatBbox(xAxis, yAxis) is not { } bbox)
        {
            return;
        }

        var crs = ResolveWcs11Crs(resource);
        query["boundingbox"] = string.IsNullOrWhiteSpace(crs) ? bbox : $"{bbox},{crs}";
    }

    private static void AddWcs10CoverageParameters(
        Dictionary<string, string?> query,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        var (xAxis, yAxis) = FindSpatialAxes(inventory, resource.Id);
        if (ResolveWcs10Crs(resource) is { } crs)
        {
            query["crs"] = crs;
        }

        if (FormatBbox(xAxis, yAxis) is { } bbox)
        {
            query["bbox"] = bbox;
        }

        if (ReadAxisValue(xAxis, "resolution") is { } resX && ReadAxisValue(yAxis, "resolution") is { } resY)
        {
            query["resx"] = resX;
            query["resy"] = resY;
        }
    }

    private static MigrationSpatialReferenceInfo? PrimarySpatialReference(MigrationInventoryResource resource)
        => resource.SpatialReferences.FirstOrDefault(
                static sr => string.Equals(sr.Role, "native", StringComparison.OrdinalIgnoreCase))
            ?? resource.SpatialReferences.FirstOrDefault();

    private static string? ResolveWcs10Crs(MigrationInventoryResource resource)
    {
        var spatialRef = PrimarySpatialReference(resource);
        if (spatialRef is null)
        {
            return null;
        }

        return spatialRef.Srid is { } srid
            ? string.Create(CultureInfo.InvariantCulture, $"EPSG:{srid}")
            : ResolveWcs11Crs(resource);
    }

    private static string? ResolveWcs11Crs(MigrationInventoryResource resource)
    {
        var spatialRef = PrimarySpatialReference(resource);
        if (spatialRef is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(spatialRef.SourceValue))
        {
            return spatialRef.SourceValue.Trim();
        }

        if (!string.IsNullOrWhiteSpace(spatialRef.CrsUri))
        {
            return spatialRef.CrsUri.Trim();
        }

        return spatialRef.Srid is { } srid
            ? string.Create(CultureInfo.InvariantCulture, $"EPSG:{srid}")
            : null;
    }

    private static (MigrationExternalDependency? X, MigrationExternalDependency? Y) FindSpatialAxes(
        MigrationSourceInventoryArtifact inventory,
        string resourceId)
    {
        MigrationExternalDependency? xAxis = null;
        MigrationExternalDependency? yAxis = null;
        foreach (var dep in inventory.ExternalDependencies)
        {
            if (!string.Equals(dep.ResourceId, resourceId, StringComparison.Ordinal)
                || !string.Equals(dep.Kind, "coverage-axis", StringComparison.Ordinal))
            {
                continue;
            }

            if (xAxis is null && IsAxisMatch(dep, "x", ["x", "lon", "long", "longitude", "easting"]))
            {
                xAxis = dep;
            }
            else if (yAxis is null && IsAxisMatch(dep, "y", ["y", "lat", "latitude", "northing"]))
            {
                yAxis = dep;
            }
        }

        return (xAxis, yAxis);
    }

    private static bool IsAxisMatch(MigrationExternalDependency dep, string expectedType, string[] names)
    {
        var axisType = dep.Metadata.GetValueOrDefault("axisType") ?? dep.DependencyType;
        return string.Equals(axisType, expectedType, StringComparison.OrdinalIgnoreCase)
            || names.Any(name => string.Equals(dep.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FormatBbox(MigrationExternalDependency? xAxis, MigrationExternalDependency? yAxis)
    {
        var minX = ReadAxisValue(xAxis, "lowerBound");
        var minY = ReadAxisValue(yAxis, "lowerBound");
        var maxX = ReadAxisValue(xAxis, "upperBound");
        var maxY = ReadAxisValue(yAxis, "upperBound");
        return minX is not null && minY is not null && maxX is not null && maxY is not null
            ? $"{minX},{minY},{maxX},{maxY}"
            : null;
    }

    private static string? ReadAxisValue(MigrationExternalDependency? axis, string key)
        => axis is not null && axis.Metadata.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw.Trim()
            : null;
}
