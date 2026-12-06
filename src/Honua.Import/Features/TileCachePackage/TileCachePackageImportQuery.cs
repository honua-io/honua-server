// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Import.TileCachePackage;

// Bound as text so a missing or malformed value gets a message naming it; framework binding
// answers those with an empty 400 before the handler runs. A parameter given with an empty value
// is malformed, not absent, so it never falls back to a default such as a real (non-dry) import.
internal sealed class TileCachePackageImportQuery
{
    [FromQuery(Name = "tilesetId")]
    public string? TilesetId { get; init; }

    [FromQuery(Name = "fileName")]
    public string? FileName { get; init; }

    [FromQuery(Name = "minZoom")]
    public string? MinZoom { get; init; }

    [FromQuery(Name = "maxZoom")]
    public string? MaxZoom { get; init; }

    [FromQuery(Name = "dryRun")]
    public string? DryRun { get; init; }

    public TileCachePackageImportParameters? Parse(out string? error)
    {
        if (string.IsNullOrWhiteSpace(TilesetId))
        {
            error = "Query parameter 'tilesetId' is required.";
            return null;
        }

        if (!TryParseZoom(MinZoom, out var minZoom))
        {
            error = "Query parameter 'minZoom' must be an integer.";
            return null;
        }

        if (!TryParseZoom(MaxZoom, out var maxZoom))
        {
            error = "Query parameter 'maxZoom' must be an integer.";
            return null;
        }

        var dryRun = false;
        if (DryRun is not null && !bool.TryParse(DryRun, out dryRun))
        {
            error = "Query parameter 'dryRun' must be true or false.";
            return null;
        }

        error = null;
        return new TileCachePackageImportParameters(TilesetId, FileName, minZoom, maxZoom, dryRun);
    }

    private static bool TryParseZoom(string? value, out int? zoom)
    {
        zoom = null;
        if (value is null)
        {
            return true;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        zoom = parsed;
        return true;
    }
}

internal sealed record TileCachePackageImportParameters(
    string TilesetId, string? FileName, int? MinZoom, int? MaxZoom, bool DryRun);
