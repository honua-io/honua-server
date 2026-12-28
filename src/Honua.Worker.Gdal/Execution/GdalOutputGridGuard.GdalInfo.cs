// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalOutputGridGuard
{
    internal static bool TryParseGdalInfoCrs(string gdalInfoJson, out bool hasCrs, out int? epsgCode)
    {
        hasCrs = false;
        epsgCode = null;
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(gdalInfoJson);
            var root = document.RootElement;

            if (root.TryGetProperty("stac", out var stac)
                && stac.ValueKind == JsonValueKind.Object
                && stac.TryGetProperty("proj:epsg", out var stacEpsg)
                && stacEpsg.ValueKind == JsonValueKind.Number
                && stacEpsg.TryGetInt32(out var parsedStacEpsg)
                && parsedStacEpsg > 0)
            {
                hasCrs = true;
                epsgCode = parsedStacEpsg;
            }

            if (root.TryGetProperty("coordinateSystem", out var cs) && cs.ValueKind == JsonValueKind.Object)
            {
                if (cs.TryGetProperty("projjson", out var projjson)
                    && projjson.ValueKind == JsonValueKind.Object
                    && projjson.TryGetProperty("id", out var idElem)
                    && idElem.ValueKind == JsonValueKind.Object
                    && idElem.TryGetProperty("authority", out var authElem)
                    && authElem.ValueKind == JsonValueKind.String
                    && string.Equals(authElem.GetString(), "EPSG", StringComparison.OrdinalIgnoreCase)
                    && idElem.TryGetProperty("code", out var codeElem))
                {
                    hasCrs = true;
                    if (codeElem.ValueKind == JsonValueKind.Number && codeElem.TryGetInt32(out var numCode) && numCode > 0)
                    {
                        epsgCode ??= numCode;
                    }
                    else if (codeElem.ValueKind == JsonValueKind.String
                        && int.TryParse(codeElem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var strCode)
                        && strCode > 0)
                    {
                        epsgCode ??= strCode;
                    }
                }

                if (cs.TryGetProperty("wkt", out var wktElem) && wktElem.ValueKind == JsonValueKind.String)
                {
                    var wkt = wktElem.GetString();
                    if (!string.IsNullOrWhiteSpace(wkt))
                    {
                        hasCrs = true;
                        epsgCode ??= TryParseRootWktEpsg(wkt);
                    }
                }
            }

            return hasCrs;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static int? TryParseRootWktEpsg(string wkt)
    {
        // Locate top-level ID["EPSG",<code>] (WKT2) or AUTHORITY["EPSG","<code>"] (WKT1)
        // at bracket depth 1 so inner GEOGCS/datum/unit authorities are never confused
        // with the root CRS EPSG code.
        var depth = 0;
        var inQuotes = false;
        int? rootEpsg = null;
        for (var i = 0; i < wkt.Length; i++)
        {
            var c = wkt[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (inQuotes)
            {
                continue;
            }

            if (c == '[')
            {
                if (depth == 1)
                {
                    var tokenStart = i - 1;
                    while (tokenStart >= 0 && (char.IsAsciiLetter(wkt[tokenStart]) || wkt[tokenStart] == '_'))
                    {
                        tokenStart--;
                    }

                    var keyword = wkt.AsSpan(tokenStart + 1, i - tokenStart - 1);
                    if (keyword.Equals("ID", StringComparison.OrdinalIgnoreCase)
                        || keyword.Equals("AUTHORITY", StringComparison.OrdinalIgnoreCase))
                    {
                        var closeBracket = wkt.IndexOf(']', i + 1);
                        if (closeBracket > i + 1
                            && TryParseWktEpsgBody(wkt.AsSpan(i + 1, closeBracket - i - 1), out var parsed))
                        {
                            rootEpsg = parsed;
                        }
                    }
                }

                depth++;
            }
            else if (c == ']')
            {
                depth = Math.Max(0, depth - 1);
            }
        }

        return rootEpsg;
    }

    private static bool TryParseWktEpsgBody(ReadOnlySpan<char> body, out int epsg)
    {
        epsg = 0;
        var comma = body.IndexOf(',');
        if (comma <= 0 || comma >= body.Length - 1)
        {
            return false;
        }

        var authority = body[..comma].Trim().Trim('"');
        if (!authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = body[(comma + 1)..];
        var nextComma = rest.IndexOf(',');
        var codeSpan = (nextComma >= 0 ? rest[..nextComma] : rest).Trim().Trim('"');
        return int.TryParse(codeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out epsg) && epsg > 0;
    }

    internal static bool TryParseGdalInfoPixelScale(string gdalInfoJson, out double scaleX, out double scaleY)
    {
        scaleX = 0d;
        scaleY = 0d;
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(gdalInfoJson);
            if (!document.RootElement.TryGetProperty("geoTransform", out var gt)
                || gt.ValueKind != System.Text.Json.JsonValueKind.Array
                || gt.GetArrayLength() < 6)
            {
                return false;
            }

            var gx = gt[1].GetDouble();
            var rx = gt[2].GetDouble();
            var ry = gt[4].GetDouble();
            var gy = gt[5].GetDouble();
            var sx = Math.Sqrt(gx * gx + ry * ry);
            var sy = Math.Sqrt(rx * rx + gy * gy);
            if (!IsPositiveFinite(sx) || !IsPositiveFinite(sy))
            {
                return false;
            }

            scaleX = sx;
            scaleY = sy;
            return true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
}
