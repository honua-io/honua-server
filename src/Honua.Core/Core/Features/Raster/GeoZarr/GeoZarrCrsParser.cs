// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal sealed record ParsedGeoZarrCrs
{
    public string? ProjCode { get; init; }

    public string? ProjWkt2 { get; init; }

    public string? ProjJson { get; init; }

    public int ResolvedSrid { get; init; }
}

internal static partial class GeoZarrCrsParser
{
    private const int MaxWkt2Length = 64 * 1024;
    private const int MaxProjJsonLength = 128 * 1024;

    public static ParsedGeoZarrCrs Parse(JsonElement attributes)
    {
        var projCode = ReadOptionalProjCode(attributes);
        var projWkt2 = ReadOptionalWkt2(attributes);
        var (projJson, projJsonSrid) = ReadOptionalProjJson(attributes);

        var codeSrid = projCode is null ? 0 : ParseCodeSrid(projCode);
        var wktSrid = projWkt2 is null ? 0 : ExtractWktSrid(projWkt2);
        var legacySrid = ReadOptionalLegacySrid(attributes);

        var resolvedSrid = MergeSrids(codeSrid, wktSrid, projJsonSrid);
        EnsureConsistentSrid(resolvedSrid, legacySrid, "legacy CRS attribute");
        if (resolvedSrid == 0)
        {
            resolvedSrid = legacySrid;
        }

        return new ParsedGeoZarrCrs
        {
            ProjCode = projCode,
            ProjWkt2 = projWkt2,
            ProjJson = projJson,
            ResolvedSrid = resolvedSrid,
        };
    }

    public static void EnsureChildCompatible(ParsedGeoZarrCrs rootCrs, ParsedGeoZarrCrs childCrs, string assetPath)
    {
        if (childCrs.ResolvedSrid > 0 && rootCrs.ResolvedSrid > 0 && childCrs.ResolvedSrid != rootCrs.ResolvedSrid)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.ConflictingCrs,
                $"GeoZarr asset '{assetPath}' declares EPSG:{childCrs.ResolvedSrid} which conflicts with root EPSG:{rootCrs.ResolvedSrid}.");
        }
    }

    public static int ParseCodeSrid(string projCode)
    {
        var trimmed = projCode.Trim();
        if (string.Equals(trimmed, "OGC:CRS84", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        if (trimmed.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            var codeSpan = trimmed.AsSpan(5);
            if (int.TryParse(codeSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var epsg) && epsg > 0)
            {
                return epsg;
            }
        }

        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.InvalidCrs,
            $"GeoZarr proj:code '{projCode}' is malformed; expected an EPSG:<code> or OGC:CRS84 identifier.");
    }

    private static string? ReadOptionalProjCode(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("proj:code", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj:code must be a non-empty string.");
        }

        return element.GetString()!.Trim();
    }

    private static string? ReadOptionalWkt2(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("proj:wkt2", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj:wkt2 must be a string.");
        }

        var wkt = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(wkt) || wkt.Length > MaxWkt2Length || !wkt.Contains('['))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj:wkt2 must be a valid bounded WKT2 definition.");
        }

        return wkt;
    }

    private static (string? Raw, int Srid) ReadOptionalProjJson(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("proj:projjson", out var element))
        {
            return (null, 0);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj:projjson must be a JSON object.");
        }

        var raw = element.GetRawText();
        if (raw.Length > MaxProjJsonLength)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj:projjson exceeds the maximum supported metadata length.");
        }

        return (raw, ExtractProjJsonSrid(element));
    }

    private static int ExtractProjJsonSrid(JsonElement projJson)
    {
        if (!projJson.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        if (!idElement.TryGetProperty("authority", out var authElement)
            || authElement.ValueKind != JsonValueKind.String
            || !idElement.TryGetProperty("code", out var codeElement))
        {
            return 0;
        }

        var authority = authElement.GetString()?.Trim();
        if (string.Equals(authority, "OGC", StringComparison.OrdinalIgnoreCase)
            && codeElement.ValueKind == JsonValueKind.String
            && string.Equals(codeElement.GetString()?.Trim(), "CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        return string.Equals(authority, "EPSG", StringComparison.OrdinalIgnoreCase)
            ? ParseEpsgCodeElement(codeElement)
            : 0;
    }

    private static int ParseEpsgCodeElement(JsonElement codeElement)
    {
        if (codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var numericCode) && numericCode > 0)
        {
            return numericCode;
        }

        if (codeElement.ValueKind == JsonValueKind.String
            && int.TryParse(codeElement.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCode)
            && parsedCode > 0)
        {
            return parsedCode;
        }

        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.InvalidCrs,
            "GeoZarr proj:projjson id.code must be a positive integer for EPSG authority.");
    }

    private static int ExtractWktSrid(string wkt)
    {
        var trailingMatch = TrailingEpsgIdRegex().Match(wkt);
        if (trailingMatch.Success
            && int.TryParse(trailingMatch.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            && code > 0)
        {
            return code;
        }

        return 0;
    }

    private static int ReadOptionalLegacySrid(JsonElement attributes)
    {
        if (attributes.TryGetProperty("crs_wkid", out var wkidEl)
            && wkidEl.ValueKind == JsonValueKind.Number
            && wkidEl.TryGetInt32(out var wkid)
            && wkid > 0)
        {
            return wkid;
        }

        if (attributes.TryGetProperty("crs", out var crsEl)
            && crsEl.ValueKind == JsonValueKind.String
            && crsEl.GetString() is { } crsText
            && crsText.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(crsText.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return 0;
    }

    private static int MergeSrids(int codeSrid, int wktSrid, int projJsonSrid)
    {
        var resolved = codeSrid;
        EnsureConsistentSrid(resolved, wktSrid, "proj:wkt2");
        if (resolved == 0)
        {
            resolved = wktSrid;
        }

        EnsureConsistentSrid(resolved, projJsonSrid, "proj:projjson");
        if (resolved == 0)
        {
            resolved = projJsonSrid;
        }

        return resolved;
    }

    private static void EnsureConsistentSrid(int existing, int candidate, string sourceLabel)
    {
        if (existing > 0 && candidate > 0 && existing != candidate)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.ConflictingCrs,
                $"GeoZarr CRS mismatch: EPSG:{existing} conflicts with {sourceLabel} EPSG:{candidate}.");
        }
    }

    [GeneratedRegex(@"(?:ID|AUTHORITY)\[\s*""EPSG""\s*,\s*""?(\d+)""?\s*\]\s*\]\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TrailingEpsgIdRegex();
}
