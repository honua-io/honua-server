// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Xml;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class GmlFormatReader
{
    private readonly record struct GmlSrs(int? Srid, bool SwapAxes, int? SrsDimension = null)
    {
        public static readonly GmlSrs None = new(null, false, null);
    }

    private static GmlSrs ResolveElementSrs(XmlReader reader, GmlSrs inherited)
        => ResolveElementSrs(
            reader.GetAttribute("srsName"),
            reader.GetAttribute("srsDimension") ?? reader.GetAttribute("dimension"),
            inherited);

    private static GmlSrs ResolveElementSrs(string? srsName, GmlSrs inherited)
        => ResolveElementSrs(srsName, null, inherited);

    private static GmlSrs ResolveElementSrs(string? srsName, string? srsDimensionText, GmlSrs inherited)
    {
        var dimension = ParseSrsDimension(srsDimensionText) ?? inherited.SrsDimension;
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return inherited with { SrsDimension = dimension };
        }

        var srid = ParseSrsNameToSrid(srsName);
        if (srid is null)
        {
            return inherited with { SrsDimension = dimension };
        }

        return new GmlSrs(srid, RequiresAxisSwap(srsName, srid.Value), dimension);
    }

    private static int? ParseSrsDimension(string? srsDimensionText)
    {
        if (!string.IsNullOrWhiteSpace(srsDimensionText) &&
            int.TryParse(srsDimensionText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dim) &&
            dim is 2 or 3)
        {
            return dim;
        }

        return null;
    }

    private static bool RequiresAxisSwap(string srsName, int srid)
        => UsesAuthorityAxisOrder(srsName) && EpsgAxisOrderCatalog.ResolveAxisOrder(srid) == AxisOrder.NorthEast;

    private static bool UsesAuthorityAxisOrder(string srsName)
    {
        var s = srsName.Trim();

        // CRS84 (in any spelling) is explicitly long/lat regardless of its URN wrapper.
        if (s.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return s.StartsWith("urn:", StringComparison.OrdinalIgnoreCase)
            || s.Contains("/def/crs/", StringComparison.OrdinalIgnoreCase);
    }

    private static void SwapXy(Coordinate coordinate)
        => (coordinate.X, coordinate.Y) = (coordinate.Y, coordinate.X);

    private static void SwapXy(Coordinate[] coordinates)
    {
        foreach (var coordinate in coordinates)
        {
            SwapXy(coordinate);
        }
    }

    // -----------------------------------------------------------------------
    // Coordinate parsers
    // -----------------------------------------------------------------------

    private static Coordinate? ParsePos(string posText, int? srsDimension = null)
    {
        if (posText.Contains(','))
        {
            return ParseGml2Coordinates(posText.Trim()) is [var tuple] ? tuple : null;
        }

        var parts = posText.Trim().Split(_coordinateSeparators, MaxPositionOrdinates + 1, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return null;
        }

        if (srsDimension != 2 && parts.Length >= 3)
        {
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ||
                !double.IsFinite(z))
            {
                return null;
            }

            return new CoordinateZ(x, y, z);
        }

        return new Coordinate(x, y);
    }

    // Every position has at most three tokens.
    private static void EnsureRoomForPositions(XmlFeatureBudget budget, string text)
        => budget.EnsureRoomForVertices(BoundedXmlCoordinateTextReader.CountTokens(text) / MaxPositionOrdinates);

    private static readonly FrozenSet<int> _known3DSrids = FrozenSet.ToFrozenSet(
    [
        4327, 4937, 4957, 4959, 4965, 4978, 4979, 5498, 6319, 6667, 7405, 7843, 7912, 9989
    ]);

    private static Coordinate[] ParsePosList(string text, int? srsDimension = null, int? srid = null)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return [];
        }

        // GML 2 coordinates element uses comma-delimited tuples
        if (trimmed.Contains(','))
        {
            return ParseGml2Coordinates(trimmed);
        }

        // GML 3 posList: flat space-separated ordinates
        return ParseGml3PosList(trimmed, srsDimension, srid);
    }

    private static Coordinate[] EnsureClosedRing(Coordinate[] coordinates)
    {
        if (coordinates.Length >= 3 && !coordinates[0].Equals2D(coordinates[^1]))
        {
            var closed = new Coordinate[coordinates.Length + 1];
            Array.Copy(coordinates, closed, coordinates.Length);
            closed[^1] = coordinates[0].Copy();
            return closed;
        }

        return coordinates;
    }

    private static Coordinate[] ParseGml2Coordinates(string text)
    {
        var tuples = text.Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);

        return tuples
            .Select(tuple => ParseGml2CoordinateTuple(tuple)
                ?? throw new UnreadableGeometryException("a coordinates tuple is not an x,y[,z] number list"))
            .ToArray();
    }

    private static Coordinate? ParseGml2CoordinateTuple(string tuple)
    {
        var parts = tuple.Split(',', MaxPositionOrdinates + 1);
        if (parts.Length < 2)
        {
            return null;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return null;
        }

        if (parts.Length >= 3)
        {
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ||
                !double.IsFinite(z))
            {
                return null;
            }

            return new CoordinateZ(x, y, z);
        }

        return new Coordinate(x, y);
    }

    private static double ParseOrdinate(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw new UnreadableGeometryException("the posList holds a value that is not a finite number");

    private static Coordinate[] ParseGml3PosList(string text, int? srsDimension = null, int? srid = null)
    {
        var parts = text.Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        var stride = ResolvePosListStride(parts.Length, srsDimension, srid);
        if (parts.Length % stride != 0)
        {
            throw new UnreadableGeometryException($"the posList has {parts.Length} values, not a whole number of {stride}-value positions");
        }

        var coords = new List<Coordinate>(parts.Length / stride);
        for (var i = 0; i < parts.Length; i += stride)
        {
            var ordinates = parts.AsSpan(i, stride).ToArray().Select(ParseOrdinate).ToArray();
            coords.Add(stride == 3 ? new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]) : new Coordinate(ordinates[0], ordinates[1]));
        }

        return coords.ToArray();
    }

    private static int ResolvePosListStride(int ordinateCount, int? srsDimension, int? srid)
    {
        if (srsDimension is 2 or 3)
        {
            return srsDimension.Value;
        }

        if (ordinateCount >= 6 && ordinateCount % 6 == 0)
        {
            return ResolveCrsDimension(srid)
                ?? throw new UnreadableGeometryException(
                    $"the posList has {ordinateCount} values without srsDimension or a CRS whose dimension is known");
        }

        return ordinateCount >= 3 && ordinateCount % 3 == 0 && ordinateCount % 2 != 0 ? 3 : 2;
    }

    private static int? ResolveCrsDimension(int? srid)
    {
        if (srid is null)
        {
            return null;
        }

        if (_known3DSrids.Contains(srid.Value))
        {
            return 3;
        }

        if (GeoParquetProjJsonCatalog.IsSupported(srid.Value)
            || EpsgAxisOrderCatalog.ResolveOfficialEpsgAxisOrder(srid.Value) is not null
            || EpsgLinearUnitCatalog.GetLinearUnitToMeters(srid.Value) is not null)
        {
            return 2;
        }

        return null;
    }

    // -----------------------------------------------------------------------
    // SRS / namespace helpers
    // -----------------------------------------------------------------------

    internal static int? ParseSrsNameToSrid(string? srsName)
    {
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return null;
        }

        var trimmed = srsName.Trim();

        // OGC CRS84 (urn:ogc:def:crs:OGC:1.3:CRS84, CRS:84, .../def/crs/OGC/1.3/CRS84) is WGS 84 in long/lat order,
        // the order this reader reads as written. It precedes the trailing-code parse, which would read "CRS:84" as 84.
        if (trimmed.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        // "EPSG:4326", "http://www.opengis.net/gml/srs/epsg.xml#4326", "http://www.opengis.net/def/crs/EPSG/0/4326"
        return PositiveCodeAfter(trimmed, ':')
            ?? PositiveCodeAfter(trimmed, '#')
            ?? (trimmed.Contains("/def/crs/EPSG/", StringComparison.OrdinalIgnoreCase) ? PositiveCodeAfter(trimmed, '/') : null);
    }

    private static int? PositiveCodeAfter(string srsName, char separator)
    {
        var separatorIndex = srsName.LastIndexOf(separator);
        return separatorIndex >= 0
            && int.TryParse(srsName.AsSpan(separatorIndex + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            && code > 0
                ? code
                : null;
    }
}
