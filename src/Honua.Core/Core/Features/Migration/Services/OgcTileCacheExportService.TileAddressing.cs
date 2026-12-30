// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcTileCacheExportService
{
    private readonly record struct FetchedTilePayload(byte[] Content, string ContentType);

    private readonly record struct TileCoordinate(string TileMatrixIdentifier, int Column, int Row);

    private sealed class TileAddressContext
    {
        public string? Template { get; init; }

        public required Uri ServiceUri { get; init; }

        public required string LayerIdentifier { get; init; }

        public required string TileMatrixSetIdentifier { get; init; }

        public required string StyleIdentifier { get; init; }

        public required string TileFormat { get; init; }
    }

    private sealed class ExportCompletionContext
    {
        public required OgcTileCacheExportRequest Request { get; init; }

        public required string SafeSourceUrl { get; init; }

        public int TileSetsPlanned { get; init; }

        public int TileSetsExported { get; init; }

        public int TileSetsSkipped { get; init; }

        public int TilesPersisted { get; init; }

        public int TilesAlreadyPresent { get; init; }

        public int TilesFailed { get; init; }

        public int TileSetExceptions { get; init; }

        public required List<OgcTileCacheExportedTileSet> TileSets { get; init; }

        public required List<string> Warnings { get; init; }

        public required MigrationManifestArtifact Manifest { get; init; }

        public TimeSpan Duration { get; init; }
    }

    private static string ResolveLayerStyleIdentifier(
        string? requestedStyleIdentifier,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource layerResource)
    {
        if (!string.IsNullOrWhiteSpace(requestedStyleIdentifier))
        {
            return requestedStyleIdentifier.Trim();
        }

        return OgcWmtsMigrationPlanner.ResolveDefaultStyleIdentifier(inventory, layerResource.Id)
            ?? DefaultStyle;
    }

    private static MigrationExternalDependency? FindTileMatrixDependency(
        MigrationSourceInventoryArtifact inventory,
        MigrationManifestPlanEntry tileSetEntry)
        => inventory.ExternalDependencies.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, tileSetEntry.SourceId, StringComparison.Ordinal));

    private static void AddWarningIfEmpty(List<string> warnings, string warning)
    {
        if (warnings.Count == 0)
        {
            warnings.Add(warning);
        }
    }

    private static OgcTileCacheExportedTileSet BuildDisallowedHostOutcome(
        OgcTileCacheDescriptor descriptor,
        string host)
    {
        var warning = $"WMTS tile URL host '{host}' is not allowed by the migration host policy. Tile fetches were skipped.";
        return new OgcTileCacheExportedTileSet
        {
            LayerIdentifier = descriptor.LayerIdentifier,
            TileMatrixSetIdentifier = descriptor.TileMatrixSetIdentifier,
            TargetTileCacheId = null,
            MinZoom = descriptor.MinZoom,
            MaxZoom = descriptor.MaxZoom,
            TilesPersisted = 0,
            TilesAlreadyPresent = 0,
            TilesFailed = 0,
            Classification = MigrationFidelityAutomationStatuses.ManualReview,
            Code = ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed,
            Warnings = [warning]
        };
    }

    private static OgcTileCacheExportResult BuildCompletedExportResult(ExportCompletionContext context)
    {
        var errorMessage = BuildTerminalFailureMessage(context);
        if (errorMessage is not null)
        {
            context.Warnings.Add(errorMessage);
        }

        return new OgcTileCacheExportResult
        {
            Success = errorMessage is null,
            ErrorMessage = errorMessage,
            WasDryRun = context.Request.DryRun,
            SourceServiceUrl = context.SafeSourceUrl,
            TileSetsPlanned = context.TileSetsPlanned,
            TileSetsExported = context.TileSetsExported,
            TileSetsSkipped = context.TileSetsSkipped,
            TilesPersisted = context.TilesPersisted,
            TilesAlreadyPresent = context.TilesAlreadyPresent,
            TilesFailed = context.TilesFailed,
            TileSets = context.TileSets,
            Warnings = context.Warnings,
            Manifest = context.Manifest,
            Duration = context.Duration
        };
    }

    private static string? BuildTerminalFailureMessage(ExportCompletionContext context)
    {
        if (context.Request.DryRun || context.TilesPersisted > 0 || context.TilesAlreadyPresent > 0)
        {
            return null;
        }

        if (context.TilesFailed > 0)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"WMTS tile-cache export failed: all {context.TilesFailed} attempted tile request(s) failed and no tiles were persisted.");
        }

        if (context.TileSetExceptions > 0)
        {
            return "WMTS tile-cache export failed: all attempted tile sets failed before any tiles could be persisted.";
        }

        if (context.TileSets.Any(IsPolicyRefusedTileSet))
        {
            return "WMTS tile-cache export failed: tile URL host was rejected by the migration host policy and no tiles were persisted.";
        }

        return null;
    }

    private static bool IsPolicyRefusedTileSet(OgcTileCacheExportedTileSet tileSet)
        => string.Equals(tileSet.Code, ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed, StringComparison.Ordinal)
           && tileSet.TilesFailed == 0
           && tileSet.TargetTileCacheId is null;

    private static Uri BuildTileUri(TileAddressContext address, TileCoordinate tile)
    {
        if (!string.IsNullOrWhiteSpace(address.Template))
        {
            var resolved = ReplaceTemplatePlaceholder(address.Template, "TileMatrixSet", address.TileMatrixSetIdentifier);
            resolved = ReplaceTemplatePlaceholder(resolved, "TileMatrix", tile.TileMatrixIdentifier);
            resolved = ReplaceTemplatePlaceholder(resolved, "TileCol", tile.Column.ToString(CultureInfo.InvariantCulture));
            resolved = ReplaceTemplatePlaceholder(resolved, "TileRow", tile.Row.ToString(CultureInfo.InvariantCulture));
            resolved = ReplaceTemplatePlaceholder(resolved, "Style", address.StyleIdentifier);
            resolved = ReplaceTemplatePlaceholder(resolved, "Layer", address.LayerIdentifier);
            if (!MigrationSourceUrls.IsSourceRelativeHref(resolved) &&
                Uri.TryCreate(resolved, UriKind.Absolute, out var templateUri))
            {
                return templateUri;
            }
        }

        var query = MigrationSourceUrls.BuildQuery(
            address.ServiceUri.Query,
            new Dictionary<string, string?>
            {
                ["service"] = "WMTS",
                ["version"] = "1.0.0",
                ["request"] = "GetTile",
                ["layer"] = address.LayerIdentifier,
                ["style"] = address.StyleIdentifier,
                ["tilematrixset"] = address.TileMatrixSetIdentifier,
                ["tilematrix"] = tile.TileMatrixIdentifier,
                ["tilerow"] = tile.Row.ToString(CultureInfo.InvariantCulture),
                ["tilecol"] = tile.Column.ToString(CultureInfo.InvariantCulture),
                ["format"] = address.TileFormat
            });
        var builder = new UriBuilder(address.ServiceUri) { Query = query };
        return builder.Uri;
    }

    private static string ReplaceTemplatePlaceholder(string template, string placeholderName, string value)
    {
        var escaped = Uri.EscapeDataString(value);
        return template
            .Replace($"{{{placeholderName}}}", escaped, StringComparison.Ordinal)
            .Replace($"%7B{placeholderName}%7D", escaped, StringComparison.Ordinal)
            .Replace($"%7b{placeholderName}%7d", escaped, StringComparison.Ordinal)
            .Replace($"%7B{placeholderName}%7d", escaped, StringComparison.Ordinal)
            .Replace($"%7b{placeholderName}%7D", escaped, StringComparison.Ordinal);
    }
}
