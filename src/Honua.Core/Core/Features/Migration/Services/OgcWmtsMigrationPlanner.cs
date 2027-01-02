// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.Migration.Services;

public static class OgcWmtsMigrationPlanner
{
    private const string SourceKindOgcWmts = "ogc-wmts";

    internal const string WellKnownScaleSetMetadataKey = "wellKnownScaleSet";
    internal const string SupportedCrsMetadataKey = "supportedCrs";
    internal const string TileMatrixCountMetadataKey = "tileMatrixCount";
    internal const string TileMatrixZoomZeroColumnsMetadataKey = "tileMatrixZoomZeroColumns";
    internal const string TileMatrixStandardOriginAndScaleMetadataKey = "tileMatrixStandardOriginAndScale";
    internal const string TileMatrixIdentifierPrefix = "tileMatrix.";
    internal const string NonStandardGridValue = "non-standard";
    internal const string StyleIsDefaultMetadataKey = "isDefault";

    private static readonly Dictionary<string, int> ZoomZeroColumnCountByWellKnownScaleSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WebMercatorQuad"] = 1,
        ["GoogleMapsCompatible"] = 1,
        ["GoogleCRS84Quad"] = 1,
        ["WorldCRS84Quad"] = 2,
        ["urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible"] = 1,
        ["http://www.opengis.net/def/wkss/OGC/1.0/GoogleMapsCompatible"] = 1,
        ["https://www.opengis.net/def/wkss/OGC/1.0/GoogleMapsCompatible"] = 1,
        ["urn:ogc:def:wkss:OGC:1.0:GoogleCRS84Quad"] = 1,
        ["http://www.opengis.net/def/wkss/OGC/1.0/GoogleCRS84Quad"] = 1,
        ["https://www.opengis.net/def/wkss/OGC/1.0/GoogleCRS84Quad"] = 1,
        ["http://www.opengis.net/def/tms/OGC/1.0/WebMercatorQuad"] = 1,
        ["http://www.opengis.net/def/tms/OGC/1.0/WorldCRS84Quad"] = 2
    };

    public static bool CanPlan(MigrationSourceInventoryArtifact inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return string.Equals(inventory.SourceKind, SourceKindOgcWmts, StringComparison.OrdinalIgnoreCase);
    }

    public static OgcRenderMigrationPlanResult Plan(
        MigrationSourceInventoryArtifact inventory,
        string containerId)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentException.ThrowIfNullOrEmpty(containerId);

        if (!CanPlan(inventory))
        {
            return OgcRenderMigrationPlanResult.Empty;
        }

        var entries = new List<MigrationManifestPlanEntry>();
        var diagnostics = new List<MigrationManifestPlanDiagnostic>();

        foreach (var resource in inventory.Resources
                     .Where(r => string.Equals(r.ContainerId, containerId, StringComparison.Ordinal))
                     .OrderBy(static r => r.Id, StringComparer.Ordinal))
        {
            entries.Add(new MigrationManifestPlanEntry
            {
                Id = $"plan:wmts:metadata:{resource.Id}",
                SourceId = resource.Id,
                SourceKind = resource.Kind,
                Category = "layer-metadata",
                AutomationStatus = MigrationFidelityAutomationStatuses.Automated,
                Code = ImportCompatibilityCodes.OgcWmtsMetadataAutomated,
                Name = resource.Name,
                Reason = "WMTS layer metadata (identifier, title, abstract, bounds, formats) projects deterministically.",
                Metadata = BuildMetadata(
                    ("capabilities", JoinOrdered(resource.Capabilities)),
                    ("tileMatrixSets", JoinOrdered(resource.ExternalDependencyIds)),
                    ("defaultStyle", ResolveDefaultStyleIdentifier(inventory, resource.Id)))
            });

            entries.Add(new MigrationManifestPlanEntry
            {
                Id = $"plan:wmts:tile-data:{resource.Id}",
                SourceId = resource.Id,
                SourceKind = resource.Kind,
                Category = "tile-data",
                AutomationStatus = MigrationFidelityAutomationStatuses.Unsupported,
                Code = ImportCompatibilityCodes.OgcWmtsTileDataUnsupported,
                Name = resource.Name,
                Reason = "WMTS exposes pre-rendered tiles and cannot supply automated feature data-copy by itself.",
                ManualSteps =
                [
                    "Pair this WMTS layer with a WFS, coverage, database, or file source before planning data import."
                ]
            });
        }

        foreach (var style in inventory.Styles
                     .Where(s => string.Equals(s.ContainerId, containerId, StringComparison.Ordinal))
                     .OrderBy(static s => s.Id, StringComparer.Ordinal))
        {
            entries.Add(new MigrationManifestPlanEntry
            {
                Id = $"plan:wmts:style:{style.Id}",
                SourceId = style.Id,
                SourceKind = style.Kind,
                Category = "style",
                AutomationStatus = MigrationFidelityAutomationStatuses.Assisted,
                Code = ImportCompatibilityCodes.OgcRenderStyleAssisted,
                Name = style.Name,
                Reason = "WMTS style reference was captured for assisted style import in a later slice; no auto-import was performed.",
                ManualSteps =
                [
                    "Confirm SLD/SE document is reachable and approve assisted style import in the follow-up slice."
                ],
                Metadata = BuildMetadata(
                    ("format", style.Format),
                    ("resources", JoinOrdered(style.ResourceIds)),
                    (StyleIsDefaultMetadataKey, style.Metadata.GetValueOrDefault(StyleIsDefaultMetadataKey)))
            });

            diagnostics.Add(new MigrationManifestPlanDiagnostic
            {
                SourceId = style.Id,
                Code = ImportCompatibilityCodes.OgcRenderStyleAssisted,
                Severity = "info",
                Message = $"WMTS style '{style.Name}' captured for assisted SLD/SE import; not auto-imported by this slice."
            });
        }

        foreach (var dependency in inventory.ExternalDependencies
                     .Where(d => string.Equals(d.ContainerId, containerId, StringComparison.Ordinal))
                     .OrderBy(static d => d.Id, StringComparer.Ordinal))
        {
            if (IsTileMatrixSet(dependency))
            {
                var trivial = IsTrivialTileMatrixSet(dependency);
                entries.Add(new MigrationManifestPlanEntry
                {
                    Id = $"plan:wmts:tile-set:{dependency.Id}",
                    SourceId = dependency.Id,
                    SourceKind = dependency.Kind,
                    Category = "tile-set",
                    AutomationStatus = trivial
                        ? MigrationFidelityAutomationStatuses.Automated
                        : MigrationFidelityAutomationStatuses.ManualReview,
                    Code = trivial
                        ? ImportCompatibilityCodes.OgcWmtsTileMatrixAutomated
                        : ImportCompatibilityCodes.OgcWmtsTileMatrixManualReview,
                    Name = dependency.Name,
                    Reason = trivial
                        ? "Tile matrix set matches a well-known XYZ/TMS-compatible grid and can be projected to a Honua tile cache automatically."
                        : "Tile matrix set is non-trivial; operator review is required before mapping to a Honua tile cache.",
                    ManualSteps = trivial
                        ? []
                        :
                        [
                            "Compare tile matrix scales, origin, tile size, and CRS against the target Honua cache and confirm the mapping."
                        ],
                    Metadata = BuildMetadata(
                        ("dependencyType", dependency.DependencyType),
                        (WellKnownScaleSetMetadataKey, dependency.Metadata.GetValueOrDefault(WellKnownScaleSetMetadataKey)),
                        (TileMatrixCountMetadataKey, dependency.Metadata.GetValueOrDefault(TileMatrixCountMetadataKey)))
                });
                continue;
            }

            if (IsTileRenderEndpoint(dependency))
            {
                entries.Add(new MigrationManifestPlanEntry
                {
                    Id = $"plan:wmts:render-endpoint:{dependency.Id}",
                    SourceId = dependency.Id,
                    SourceKind = dependency.Kind,
                    Category = "render-endpoint",
                    AutomationStatus = MigrationFidelityAutomationStatuses.ManualReview,
                    Code = ImportCompatibilityCodes.OgcRenderEndpointPlanned,
                    Name = dependency.Name,
                    Reason = "WMTS tile endpoint metadata captured for manual tile-service migration planning.",
                    ManualSteps =
                    [
                        "Review equivalent Honua tile-service routing, cache grid configuration, and client cutover URLs."
                    ],
                    Metadata = BuildMetadata(
                        ("dependencyType", dependency.DependencyType),
                        ("address", dependency.Address))
                });
            }
        }

        return new OgcRenderMigrationPlanResult(
            entries
                .OrderBy(static e => e.Id, StringComparer.Ordinal)
                .ToArray(),
            diagnostics
                .OrderBy(static d => d.SourceId, StringComparer.Ordinal)
                .ThenBy(static d => d.Code, StringComparer.Ordinal)
                .ToArray());
    }

    private static bool IsTileMatrixSet(MigrationExternalDependency dependency)
        => string.Equals(dependency.Kind, "tile-matrix-set", StringComparison.OrdinalIgnoreCase);

    private static bool IsTileRenderEndpoint(MigrationExternalDependency dependency)
        => string.Equals(dependency.Kind, "ogc-endpoint", StringComparison.OrdinalIgnoreCase) &&
           dependency.Metadata.TryGetValue("service", out var service) &&
           string.Equals(service, "WMTS", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrivialTileMatrixSet(MigrationExternalDependency dependency)
        => ResolveZoomZeroColumnCount(dependency) is not null;

    internal static int? ResolveZoomZeroColumnCount(MigrationExternalDependency dependency)
    {
        ArgumentNullException.ThrowIfNull(dependency);

        var wellKnownColumns = ResolveWellKnownScaleSetColumns(dependency);
        if (dependency.Metadata.TryGetValue(TileMatrixZoomZeroColumnsMetadataKey, out var capturedColumnsValue))
        {
            return ResolveFromCapturedGrid(dependency, capturedColumnsValue, wellKnownColumns);
        }

        return wellKnownColumns;
    }

    internal static bool HasCapturedTileMatrices(MigrationExternalDependency dependency)
    {
        if (dependency.Metadata.TryGetValue(TileMatrixCountMetadataKey, out var countValue) &&
            int.TryParse(countValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) &&
            count > 0)
        {
            return true;
        }

        return dependency.Metadata.Keys.Any(static key =>
            key.StartsWith(TileMatrixIdentifierPrefix, StringComparison.Ordinal));
    }

    internal static string? ResolveTileMatrixIdentifier(MigrationExternalDependency? dependency, int zoom)
    {
        if (dependency is null)
        {
            return zoom.ToString(CultureInfo.InvariantCulture);
        }

        var key = string.Create(CultureInfo.InvariantCulture, $"{TileMatrixIdentifierPrefix}{zoom}");
        if (dependency.Metadata.TryGetValue(key, out var matrixId) && !string.IsNullOrWhiteSpace(matrixId))
        {
            return matrixId.Trim();
        }

        return HasCapturedTileMatrices(dependency)
            ? null
            : zoom.ToString(CultureInfo.InvariantCulture);
    }

    internal static string? ResolveDefaultStyleIdentifier(
        MigrationSourceInventoryArtifact inventory,
        string resourceId)
    {
        string? firstMatching = null;
        foreach (var style in inventory.Styles)
        {
            if (string.IsNullOrWhiteSpace(style.Name) ||
                !style.ResourceIds.Contains(resourceId, StringComparer.Ordinal))
            {
                continue;
            }

            firstMatching ??= style.Name.Trim();
            if (style.Metadata.TryGetValue(StyleIsDefaultMetadataKey, out var isDefault) &&
                string.Equals(isDefault, "true", StringComparison.OrdinalIgnoreCase))
            {
                return style.Name.Trim();
            }
        }

        return firstMatching;
    }

    private static int? ResolveFromCapturedGrid(
        MigrationExternalDependency dependency,
        string capturedColumnsValue,
        int? wellKnownColumns)
    {
        if (string.Equals(capturedColumnsValue, NonStandardGridValue, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!int.TryParse(capturedColumnsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var capturedColumns) ||
            capturedColumns is not (1 or 2))
        {
            return null;
        }

        if (wellKnownColumns.HasValue)
        {
            return wellKnownColumns.Value == capturedColumns ? capturedColumns : null;
        }

        return HasCapturedTileMatrices(dependency)
               && HasVerifiedStandardOriginAndScale(dependency)
               && IsRecognizedStandardCrsGrid(dependency, capturedColumns)
            ? capturedColumns
            : null;
    }

    private static bool HasVerifiedStandardOriginAndScale(MigrationExternalDependency dependency)
        => dependency.Metadata.TryGetValue(TileMatrixStandardOriginAndScaleMetadataKey, out var value)
           && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static int? ResolveWellKnownScaleSetColumns(MigrationExternalDependency dependency)
    {
        if (!string.IsNullOrWhiteSpace(dependency.Name) &&
            ZoomZeroColumnCountByWellKnownScaleSet.TryGetValue(dependency.Name.Trim(), out var columnsByName))
        {
            return columnsByName;
        }

        if (dependency.Metadata.TryGetValue(WellKnownScaleSetMetadataKey, out var wellKnown) &&
            !string.IsNullOrWhiteSpace(wellKnown) &&
            ZoomZeroColumnCountByWellKnownScaleSet.TryGetValue(wellKnown.Trim(), out var columnsByScaleSet))
        {
            return columnsByScaleSet;
        }

        return null;
    }

    private static bool IsRecognizedStandardCrsGrid(MigrationExternalDependency dependency, int zoomZeroColumns)
    {
        var crs = dependency.Metadata.GetValueOrDefault(SupportedCrsMetadataKey);
        if (zoomZeroColumns == 1 && (IsWebMercatorToken(crs) || IsWebMercatorToken(dependency.Name)))
        {
            return true;
        }

        return IsGeographicWgs84Token(crs) || IsGeographicWgs84Token(dependency.Name);
    }

    internal static bool IsWebMercatorToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("EPSG:3857", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG::3857", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG/0/3857", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG:900913", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG::900913", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsGeographicWgs84Token(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("CRS84", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG:4326", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG::4326", StringComparison.OrdinalIgnoreCase)
            || value.Contains("EPSG/0/4326", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> BuildMetadata(params (string Key, string? Value)[] pairs)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                metadata[key] = value.Trim();
            }
        }

        return metadata;
    }

    private static string JoinOrdered(IEnumerable<string> values)
        => string.Join(",", values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal));
}
