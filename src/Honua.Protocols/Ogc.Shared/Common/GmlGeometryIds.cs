// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Protocols.Ogc.Common;

// GML 3.2 requires a document-unique gml:id on every geometry object, members of an aggregate
// included. Geometry markup arrives from PostGIS or from the NTS writer with no id or with one id
// repeated on every member, so each geometry element is given the base id, then base-1, base-2...
// Feature ids end in a number after a dot or underscore, so a hyphenated suffix never collides with one.
internal static partial class GmlGeometryIds
{
    public static string ForOrdinal(string baseId, int ordinal)
        => ordinal == 0 ? baseId : string.Concat(baseId, "-", ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static string Assign(string geometryMarkup, string baseId)
    {
        var ordinal = 0;
        return GeometryStartTag().Replace(geometryMarkup, match =>
        {
            var id = ForOrdinal(baseId, ordinal++);
            var attributes = ExistingId().Replace(match.Groups["attributes"].Value, string.Empty);
            return $"<gml:{match.Groups["name"].Value} gml:id=\"{id}\"{attributes}{match.Groups["close"].Value}>";
        });
    }

    [GeneratedRegex(
        @"<gml:(?<name>Point|LineString|Curve|OrientableCurve|CompositeCurve|Polygon|Surface|OrientableSurface|CompositeSurface|PolyhedralSurface|TriangulatedSurface|Tin|Solid|MultiPoint|MultiCurve|MultiSurface|MultiSolid|MultiGeometry|MultiLineString|MultiPolygon)(?<attributes>(?:\s[^>]*?)?)(?<close>/?)>",
        RegexOptions.CultureInvariant)]
    private static partial Regex GeometryStartTag();

    [GeneratedRegex(@"\s+gml:id\s*=\s*(?:""[^""]*""|'[^']*')", RegexOptions.CultureInvariant)]
    private static partial Regex ExistingId();
}
