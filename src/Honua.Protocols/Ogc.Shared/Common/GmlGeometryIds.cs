// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;

namespace Honua.Protocols.Ogc.Common;

// GML 3.2 requires a document-unique gml:id on every geometry object, members of an aggregate
// included. Geometry markup arrives from PostGIS or from the NTS writer with no id or with one id
// repeated on every member, so each geometry element is given the base id, then base.1, base.2...
internal static partial class GmlGeometryIds
{
    public static string Assign(string geometryMarkup, string baseId)
    {
        var ordinal = 0;
        return GeometryStartTag().Replace(geometryMarkup, match =>
        {
            var id = ordinal == 0 ? baseId : string.Concat(baseId, ".", ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ordinal++;
            var attributes = ExistingId().Replace(match.Groups["attributes"].Value, string.Empty);
            return $"<gml:{match.Groups["name"].Value} gml:id=\"{id}\"{attributes}{match.Groups["close"].Value}>";
        });
    }

    // An NCName starts with a letter or underscore and holds only letters, digits, '_', '-' and '.'.
    public static string ToNcName(string value)
    {
        var builder = new StringBuilder(value.Length + 1);
        foreach (var character in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' ? character : '_');
        }

        if (builder.Length == 0 || !(char.IsAsciiLetter(builder[0]) || builder[0] == '_'))
        {
            builder.Insert(0, '_');
        }

        return builder.ToString();
    }

    [GeneratedRegex(
        @"<gml:(?<name>Point|LineString|Curve|OrientableCurve|CompositeCurve|Polygon|Surface|OrientableSurface|CompositeSurface|PolyhedralSurface|TriangulatedSurface|Tin|Solid|MultiPoint|MultiCurve|MultiSurface|MultiSolid|MultiGeometry|MultiLineString|MultiPolygon)(?<attributes>(?:\s[^>]*?)?)(?<close>/?)>",
        RegexOptions.CultureInvariant)]
    private static partial Regex GeometryStartTag();

    [GeneratedRegex(@"\s+gml:id\s*=\s*(?:""[^""]*""|'[^']*')", RegexOptions.CultureInvariant)]
    private static partial Regex ExistingId();
}
