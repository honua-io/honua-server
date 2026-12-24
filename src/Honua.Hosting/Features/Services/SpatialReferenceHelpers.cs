// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Infrastructure.Services;

internal static class SpatialReferenceHelpers
{
    public const string Crs84Uri = CrsIdentifier.Crs84Uri;

    public static int? TryParseSrid(string? crs)
        => TryParseCrsDefinition(crs, out var definition)
            ? definition.Srid
            : null;

    public static bool TryParseCrsDefinition(string? crs, out CrsDefinition definition)
    {
        definition = default;

        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        if (CrsIdentifier.IsCrs84(crs))
        {
            definition = new CrsDefinition(Crs84Uri, SpatialReference.WGS84.Wkid, AxisOrder.EastNorth, true);
            return true;
        }

        var normalized = CrsIdentifier.Unwrap(crs);
        if (TryParsePositiveInt(normalized, out var srid) || CrsIdentifier.TryParseEpsgCode(normalized, out srid))
        {
            definition = CreateEpsgDefinition(srid);
            return true;
        }

        if (normalized.Length > 1 && normalized[0] == '{' &&
            TryParseEsriSpatialReferenceJson(normalized, out srid))
        {
            definition = CreateEpsgDefinition(srid);
            return true;
        }

        return false;
    }

    private static bool TryParseEsriSpatialReferenceJson(string value, out int srid)
    {
        srid = 0;

        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("wkid", out var wkidElement) &&
                wkidElement.ValueKind == JsonValueKind.Number &&
                wkidElement.TryGetInt32(out var wkid) &&
                wkid > 0)
            {
                srid = wkid;
                return true;
            }

            if (root.TryGetProperty("latestWkid", out var latestElement) &&
                latestElement.ValueKind == JsonValueKind.Number &&
                latestElement.TryGetInt32(out var latestWkid) &&
                latestWkid > 0)
            {
                srid = latestWkid;
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static CrsDefinition CreateEpsgDefinition(int srid)
    {
        var isGeographic = SpatialReference.Create(srid).IsGeographic || EpsgAxisOrderCatalog.IsGeographic(srid);
        var axisOrder = EpsgAxisOrderCatalog.ResolveOfficialEpsgAxisOrder(srid)
            ?? (isGeographic ? AxisOrder.NorthEast : AxisOrder.EastNorth);
        return new CrsDefinition(
            FormattableString.Invariant($"{CrsIdentifier.EpsgUriPrefix}{srid}"),
            srid,
            axisOrder,
            isGeographic);
    }

    private static bool TryParsePositiveInt(string value, out int parsed)
    {
        parsed = 0;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0;
    }
}
