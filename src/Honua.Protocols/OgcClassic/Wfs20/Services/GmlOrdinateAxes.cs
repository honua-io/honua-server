// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Queries.Filters.Fes20;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal static class GmlOrdinateAxes
{
    private const int PlanarDimension = 2;

    public static IEnumerable<XElement> TopLevelGeometries(XElement root)
        => root.Descendants().Where(element =>
            (element.Name.NamespaceUri() == Wfs20Utilities.GmlNamespace &&
             element.Parent?.Name.NamespaceUri() != Wfs20Utilities.GmlNamespace) ||
            (element.Name.NamespaceUri() == Wfs20Utilities.FesNamespace && element.Name.LocalName == "Envelope"));

    public static void SwapHorizontalAxes(XElement geometry)
    {
        foreach (var coordinates in geometry.Descendants().Where(element =>
                     element.Name.LocalName is "pos" or "posList" or "lowerCorner" or "upperCorner"))
        {
            coordinates.Value = coordinates.Name.LocalName == "posList"
                ? SwapFirstTwoOrdinates(coordinates.Value, ResolveDimension(coordinates))
                : SwapFirstTwoOrdinatesOfPosition(coordinates.Value);
        }
    }

    // A single position keeps any trailing ordinates, as the parser reads only the first two.
    private static string SwapFirstTwoOrdinatesOfPosition(string coordinateText)
    {
        Fes20Parser.EnsureGeometryTextWithinLimits(coordinateText);
        var ordinates = coordinateText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (ordinates.Length < PlanarDimension)
        {
            return coordinateText;
        }

        (ordinates[0], ordinates[1]) = (ordinates[1], ordinates[0]);
        return string.Join(' ', ordinates);
    }

    private static string SwapFirstTwoOrdinates(string coordinateText, int dimension)
    {
        Fes20Parser.EnsureGeometryTextWithinLimits(coordinateText);
        var ordinates = coordinateText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (ordinates.Length % dimension != 0)
        {
            throw Fes20ParseException.Reportable("Filter coordinates do not match the geometry dimension.");
        }

        Fes20Parser.EnsureCoordinateCountWithinLimits(ordinates.Length / dimension);
        for (var index = 0; index < ordinates.Length; index += dimension)
        {
            (ordinates[index], ordinates[index + 1]) = (ordinates[index + 1], ordinates[index]);
        }

        return string.Join(' ', ordinates);
    }

    private static int ResolveDimension(XElement coordinates)
    {
        var declared = coordinates.AncestorsAndSelf()
            .Select(element => element.Attribute("srsDimension")?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return int.TryParse(declared, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimension) &&
               dimension >= PlanarDimension
            ? dimension
            : PlanarDimension;
    }
}
