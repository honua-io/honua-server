// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Infrastructure.Services;

internal static class SpatialReferenceHelpers
{
    public const string Crs84Uri = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string EpsgUriPrefix = "http://www.opengis.net/def/crs/EPSG/0/";
    private static readonly Regex _epsgCodePattern = new(
        @"^EPSG:(?<code>[1-9]\d*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Accepts the canonical empty-version URN (urn:ogc:def:crs:EPSG::4326), an explicit
    // version segment (urn:ogc:def:crs:EPSG:6.9:25831), and the historical x-ogc authority
    // (urn:x-ogc:def:crs:EPSG:...) so query srsName parsing matches the FES filter parser.
    private static readonly Regex _epsgUrnPattern = new(
        @"^urn:(?:x-)?ogc:def:crs:EPSG:(?:\d+(?:\.\d+)*)?:(?<code>[1-9]\d*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex _epsgUriPattern = new(
        @"^https?://www\.opengis\.net/def/crs/EPSG/\d+(?:\.\d+)*/(?<code>[1-9]\d*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex _crs84UriPattern = new(
        @"^https?://www\.opengis\.net/def/crs/OGC/\d+(?:\.\d+)*/CRS84$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex _crs84UrnPattern = new(
        @"^urn:(?:x-)?ogc:def:crs:OGC:(?:(?:(?:\d+(?:\.\d+)*)?:)?CRS84|2:84)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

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

        var normalized = TrimWrappers(crs);

        if (IsCrs84Identifier(normalized))
        {
            definition = new CrsDefinition(Crs84Uri, SpatialReference.WGS84.Wkid, AxisOrder.EastNorth, true);
            return true;
        }

        if (TryParsePositiveInt(normalized, out var srid) ||
            TryParseRegexSrid(normalized, _epsgCodePattern, out srid) ||
            TryParseRegexSrid(normalized, _epsgUrnPattern, out srid) ||
            TryParseRegexSrid(normalized, _epsgUriPattern, out srid))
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

    private static string TrimWrappers(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length > 1 &&
            ((normalized[0] == '[' && normalized[^1] == ']') ||
             (normalized[0] == '<' && normalized[^1] == '>')))
        {
            normalized = normalized[1..^1].Trim();
        }

        return normalized;
    }

    private static bool IsCrs84Identifier(string value)
    {
        return value.Equals("CRS84", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("CRS:84", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("OGC:CRS84", StringComparison.OrdinalIgnoreCase) ||
               _crs84UriPattern.IsMatch(value) ||
               _crs84UrnPattern.IsMatch(value);
    }

    // Officially northing-first projected EPSG CRSs not covered by the embedded GeoParquet
    // PROJJSON catalog (e.g. Polish CS92, SWEREF99 TM, DHDN 3-degree Gauss-Kruger zones 2-5).
    private static readonly FrozenSet<int> _additionalNorthingFirstEpsgSrids = new[]
    {
        2180,
        3006,
        31466,
        31467,
        31468,
        31469,
    }.ToFrozenSet();

    private static readonly Lazy<FrozenDictionary<int, AxisOrder>> _catalogEpsgAxisOrders =
        new(BuildCatalogEpsgAxisOrders, LazyThreadSafetyMode.ExecutionAndPublication);

    private static CrsDefinition CreateEpsgDefinition(int srid)
    {
        var isGeographic = SpatialReference.Create(srid).IsGeographic;
        var axisOrder = ResolveOfficialEpsgAxisOrder(srid)
            ?? (isGeographic ? AxisOrder.NorthEast : AxisOrder.EastNorth);
        return new CrsDefinition(
            FormattableString.Invariant($"{EpsgUriPrefix}{srid}"),
            srid,
            axisOrder,
            isGeographic);
    }

    internal static AxisOrder? ResolveOfficialEpsgAxisOrder(int epsgCode)
    {
        if (_catalogEpsgAxisOrders.Value.TryGetValue(epsgCode, out var axisOrder))
        {
            return axisOrder;
        }

        return _additionalNorthingFirstEpsgSrids.Contains(epsgCode)
            ? AxisOrder.NorthEast
            : null;
    }

    private static FrozenDictionary<int, AxisOrder> BuildCatalogEpsgAxisOrders()
    {
        var map = new Dictionary<int, AxisOrder>();
        foreach (var srid in GeoParquetProjJsonCatalog.SupportedSrids)
        {
            if (GeoParquetProjJsonCatalog.TryGetProjJson(srid, out var projJson) &&
                ParseProjJsonAxisOrder(projJson) is { } axisOrder)
            {
                map[srid] = axisOrder;
            }
        }

        return map.ToFrozenDictionary();
    }

    private static AxisOrder? ParseProjJsonAxisOrder(string projJson)
    {
        using var document = JsonDocument.Parse(projJson);
        if (!document.RootElement.TryGetProperty("coordinate_system", out var coordinateSystem) ||
            !coordinateSystem.TryGetProperty("axis", out var axes) ||
            axes.ValueKind != JsonValueKind.Array ||
            axes.GetArrayLength() < 2)
        {
            return null;
        }

        var first = axes[0].TryGetProperty("direction", out var firstDir) ? firstDir.GetString() : null;
        var second = axes[1].TryGetProperty("direction", out var secondDir) ? secondDir.GetString() : null;
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
        {
            return null;
        }

        if (IsEastWest(first) && IsNorthSouth(second))
        {
            return AxisOrder.EastNorth;
        }

        if (IsNorthSouth(first) && IsEastWest(second))
        {
            return AxisOrder.NorthEast;
        }

        return null;
    }

    private static bool IsEastWest(string direction)
        => direction.Equals("east", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("west", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("easting", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("westing", StringComparison.OrdinalIgnoreCase);

    private static bool IsNorthSouth(string direction)
        => direction.Equals("north", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("south", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("northing", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("southing", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseRegexSrid(string value, Regex regex, out int parsed)
    {
        parsed = 0;
        var match = regex.Match(value);
        return match.Success &&
               TryParsePositiveInt(match.Groups["code"].Value, out parsed);
    }

    private static bool TryParsePositiveInt(string value, out int parsed)
    {
        parsed = 0;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0;
    }
}
