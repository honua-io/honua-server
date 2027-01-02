// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using NetTopologySuite;
using NetTopologySuite.Geometries;

namespace Honua.Core.Queries.Filters.Fes20;

public static class Fes20Parser
{
    private const string FesNamespace = "http://www.opengis.net/fes/2.0";
    private const string GmlNamespace = "http://www.opengis.net/gml/3.2";

    private const int DefaultFallbackSrid = 4326;

    internal const int MaxReportedNameLength = 64;

    private const string RootElementReason =
        "Filter root element must be Filter in the FES 2.0 namespace (" + FesNamespace + ").";

    public static FilterExpression ParseFilter(XElement filterElement)
        => ParseFilter(filterElement, DefaultFallbackSrid);

    public static FilterExpression ParseFilter(XElement filterElement, int defaultSrid)
    {
        if (defaultSrid <= 0)
        {
            throw Fes20ParseException.Reportable("Default SRID must be a positive integer.");
        }

        if (filterElement.Name.NamespaceUri() != FesNamespace || filterElement.Name.LocalName != "Filter")
        {
            throw new Fes20ParseException(
                $"Expected Filter element in namespace {FesNamespace}, got {filterElement.Name.ExpandedName()}",
                RootElementReason);
        }

        var children = filterElement.Elements().ToArray();
        if (children.Length == 0)
        {
            throw Fes20ParseException.Reportable("Filter element must contain at least one child element");
        }

        var expression = children.Length == 1
            ? ParseSingleFilterChild(children[0], defaultSrid)
            : ParseMultipleFilterChildren(children);
        EnsureWithinGuard(() => FilterParserGuard.EnsureExpressionTree(expression));
        return expression;
    }

    private static FilterExpression ParseSingleFilterChild(XElement child, int defaultSrid)
    {
        ValidateExpressionDepth(child, depth: 1);
        return ParseExpression(child, defaultSrid);
    }

    private static FilterExpression ParseMultipleFilterChildren(XElement[] children)
    {
        if (!children.All(IsResourceIdElement))
        {
            throw Fes20ParseException.Reportable(
                "Filter element must contain exactly 1 predicate child element or only ResourceId elements");
        }

        EnsureWithinGuard(() => FilterParserGuard.EnsureLogicalOperandCount(children.Length));

        FilterExpression result = ParseResourceId(children[0]);
        for (var i = 1; i < children.Length; i++)
        {
            result = new BinaryExpression(result, BinaryOperator.Or, ParseResourceId(children[i]));
        }

        return result;
    }

    private static bool IsResourceIdElement(XElement element)
        => element.Name.NamespaceUri() == FesNamespace && element.Name.LocalName == "ResourceId";

    // Surfaces shared guard failures as the parser's own exception type so every
    // rejection from this parser maps to the same response.
    private static void EnsureWithinGuard(Action guard)
    {
        try
        {
            guard();
        }
        catch (ArgumentException ex)
        {
            // The shared guard messages are authored and name only the configured limit.
            throw Fes20ParseException.Reportable(ex.Message, ex);
        }
    }

    public static void EnsureGeometryTextWithinLimits(string coordinateText)
        => EnsureWithinGuard(() => FilterParserGeometryGuard.EnsureGeometryTextSize(coordinateText, "Filter geometry"));

    public static void EnsureCoordinateCountWithinLimits(int coordinateCount)
        => EnsureWithinGuard(() => FilterParserGeometryGuard.EnsureCoordinateCount(coordinateCount, "Filter geometry"));

    // An XML local name is an NCName, so it cannot carry markup, quotes or whitespace; the
    // namespace URI is arbitrary text and is never quoted back.
    private static string DescribeElementName(XName name) => DescribeName(name.LocalName);

    internal static string DescribeName(string name)
    {
        if (name.Length <= MaxReportedNameLength)
        {
            return name;
        }

        // Never split a surrogate pair: a lone surrogate cannot be written to an XML response.
        var length = char.IsHighSurrogate(name[MaxReportedNameLength - 1])
            ? MaxReportedNameLength - 1
            : MaxReportedNameLength;
        return string.Concat(name.AsSpan(0, length), "...");
    }

    public static FilterExpression ParseFilter(string filterXml)
        => ParseFilter(filterXml, DefaultFallbackSrid);

    public static FilterExpression ParseFilter(string filterXml, int defaultSrid)
        => ParseFilter(ParseFilterDocument(filterXml), defaultSrid);

    public static XElement ParseFilterDocument(string filterXml)
    {
        EnsureWithinGuard(() => FilterParserGuard.EnsureFilterTextLength(filterXml));
        try
        {
            var doc = RemoteXmlDocumentParser.ParseProhibitingDtd(filterXml, LoadOptions.None);
            return doc.Root ?? throw Fes20ParseException.Reportable("Invalid XML: no root element");
        }
        catch (XmlException ex)
        {
            throw new Fes20ParseException($"Invalid filter XML: {ex.Message}", "Filter is not well-formed XML.", ex);
        }
    }

    private static void ValidateExpressionDepth(XElement element, int depth)
    {
        try
        {
            FilterParserGuard.EnsureExpressionDepth(depth);
        }
        catch (ArgumentException ex)
        {
            throw Fes20ParseException.Reportable(ex.Message, ex);
        }

        foreach (var child in element.Elements().Where(c => c.Name.NamespaceUri() == FesNamespace))
        {
            ValidateExpressionDepth(child, depth + 1);
        }
    }

    private static FilterExpression ParseExpression(XElement element, int defaultSrid)
    {
        if (element.Name.NamespaceUri() != FesNamespace)
        {
            throw new Fes20ParseException(
                $"Unexpected namespace: {element.Name.NamespaceUri()}. Expected {FesNamespace}",
                $"Filter element '{DescribeElementName(element.Name)}' is not in the FES 2.0 namespace ({FesNamespace}).");
        }

        return element.Name.LocalName switch
        {
            // Logical operators
            "And" => ParseAnd(element, defaultSrid),
            "Or" => ParseOr(element, defaultSrid),
            "Not" => ParseNot(element, defaultSrid),

            // Comparison operators
            "PropertyIsEqualTo" => ParseComparison(element, BinaryOperator.Equal, defaultSrid),
            "PropertyIsNotEqualTo" => ParseComparison(element, BinaryOperator.NotEqual, defaultSrid),
            "PropertyIsLessThan" => ParseComparison(element, BinaryOperator.LessThan, defaultSrid),
            "PropertyIsGreaterThan" => ParseComparison(element, BinaryOperator.GreaterThan, defaultSrid),
            "PropertyIsLessThanOrEqualTo" => ParseComparison(element, BinaryOperator.LessThanOrEqual, defaultSrid),
            "PropertyIsGreaterThanOrEqualTo" => ParseComparison(element, BinaryOperator.GreaterThanOrEqual, defaultSrid),
            "PropertyIsLike" => ParseLike(element, defaultSrid),
            "PropertyIsNil" => ParseIsNull(element, defaultSrid),
            "PropertyIsNull" => ParseIsNull(element, defaultSrid),
            "PropertyIsBetween" => ParseBetween(element, defaultSrid),

            // Spatial operators
            "BBOX" => ParseBBox(element, defaultSrid),
            "Intersects" => ParseSpatialBinary(element, SpatialOperator.Intersects, defaultSrid),
            "Contains" => ParseSpatialBinary(element, SpatialOperator.Contains, defaultSrid),
            "Within" => ParseSpatialBinary(element, SpatialOperator.Within, defaultSrid),
            "Crosses" => ParseSpatialBinary(element, SpatialOperator.Crosses, defaultSrid),
            "Touches" => ParseSpatialBinary(element, SpatialOperator.Touches, defaultSrid),
            "Overlaps" => ParseSpatialBinary(element, SpatialOperator.Overlaps, defaultSrid),
            "Disjoint" => ParseSpatialBinary(element, SpatialOperator.Disjoint, defaultSrid),
            "Equals" => ParseSpatialBinary(element, SpatialOperator.Equals, defaultSrid),
            "EnvelopeIntersects" => ParseSpatialBinary(element, SpatialOperator.Intersects, defaultSrid),
            "DWithin" => ParseDWithin(element, defaultSrid),
            "Beyond" => ParseBeyond(element, defaultSrid),

            // Temporal operators
            "After" or "Before" or "Begins" or "BegunBy" or "During" or "TContains" or
                "TEquals" or "TOverlaps" or "AnyInteracts" or "EndedBy" or "Ends" or
                "Meets" or "MetBy" or "OverlappedBy" or
                "Starts" or "StartedBy" or "Finishes" or "FinishedBy" => ParseTemporal(element),

            // Resource identifier
            "ResourceId" => ParseResourceId(element),

            // Property and literal elements
            "ValueReference" => ParseValueReference(element),
            "Literal" => ParseLiteral(element),

            _ => throw Fes20ParseException.Reportable($"Unsupported filter operator '{DescribeElementName(element.Name)}'.")
        };
    }

    private static FilterExpression ParseAnd(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length < 2)
        {
            throw Fes20ParseException.Reportable("And element must contain at least 2 child elements");
        }

        EnsureWithinGuard(() => FilterParserGuard.EnsureLogicalOperandCount(children.Length));

        var result = ParseExpression(children[0], defaultSrid);
        for (int i = 1; i < children.Length; i++)
        {
            result = new BinaryExpression(result, BinaryOperator.And, ParseExpression(children[i], defaultSrid));
        }

        return result;
    }

    private static FilterExpression ParseOr(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length < 2)
        {
            throw Fes20ParseException.Reportable("Or element must contain at least 2 child elements");
        }

        EnsureWithinGuard(() => FilterParserGuard.EnsureLogicalOperandCount(children.Length));

        var result = ParseExpression(children[0], defaultSrid);
        for (int i = 1; i < children.Length; i++)
        {
            result = new BinaryExpression(result, BinaryOperator.Or, ParseExpression(children[i], defaultSrid));
        }

        return result;
    }

    private static UnaryExpression ParseNot(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 1)
        {
            throw Fes20ParseException.Reportable("Not element must contain exactly 1 child element");
        }

        return new UnaryExpression(UnaryOperator.Not, ParseExpression(children[0], defaultSrid));
    }

    private static BinaryExpression ParseComparison(XElement element, BinaryOperator op, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 2)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} element must contain exactly 2 child elements");
        }

        var left = ParseExpression(children[0], defaultSrid);
        var right = ParseExpression(children[1], defaultSrid);

        if (IsCaseInsensitive(element) && IsPropertyComparedWithText(left, right))
        {
            // CASEI is dropped again during normalization when the property is not a string field.
            left = new FunctionCall("CASEI", [left]);
            right = new FunctionCall("CASEI", [right]);
        }

        return new BinaryExpression(left, op, right);
    }

    private static bool IsCaseInsensitive(XElement element)
        => XsdBoolean.IsFalse(element.Attribute("matchCase")?.Value);

    // Property-to-property comparisons stay case-sensitive: their field types are not known here,
    // and LOWER() on a non-string column fails in SQL.
    private static bool IsPropertyComparedWithText(FilterExpression left, FilterExpression right)
        => (left, right) is (PropertyReference, Literal { Type: LiteralType.Text })
            or (Literal { Type: LiteralType.Text }, PropertyReference);

    private static BinaryExpression ParseLike(XElement element, int defaultSrid)
    {
        var wildCard = element.Attribute("wildCard")?.Value ?? "%";
        var singleChar = element.Attribute("singleChar")?.Value ?? "_";
        // Filter Encoding 1.0 names this attribute "escape"; 1.1 and 2.0 name it "escapeChar".
        var escapeChar = (element.Attribute("escapeChar") ?? element.Attribute("escape"))?.Value ?? "\\";
        var matchCase = !IsCaseInsensitive(element);

        var children = element.Elements().ToArray();
        if (children.Length != 2)
        {
            throw Fes20ParseException.Reportable("PropertyIsLike element must contain exactly 2 child elements");
        }

        var propertyRef = ParseExpression(children[0], defaultSrid);
        var pattern = ParseExpression(children[1], defaultSrid);

        // Convert FES wildcards to SQL LIKE pattern
        if (pattern is Literal literal && literal.Value is string patternStr)
        {
            var sqlPattern = ConvertFesPatternToSql(patternStr, wildCard, singleChar, escapeChar);
            if (!matchCase)
            {
                sqlPattern = sqlPattern.ToLowerInvariant();
            }

            pattern = new Literal(sqlPattern, LiteralType.Text);
        }
        else if (!matchCase)
        {
            pattern = new FunctionCall("LOWER", [pattern]);
        }

        if (!matchCase)
        {
            propertyRef = new FunctionCall("LOWER", [propertyRef]);
        }

        return new BinaryExpression(propertyRef, BinaryOperator.Like, pattern);
    }

    private static UnaryExpression ParseIsNull(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 1)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} element must contain exactly 1 child element");
        }

        var property = ParseExpression(children[0], defaultSrid);
        return new UnaryExpression(UnaryOperator.IsNull, property);
    }

    private static BinaryExpression ParseBetween(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        var valueRef = FindSingleChild(children, "ValueReference");
        var lowerBoundary = FindSingleChild(children, "LowerBoundary");
        var upperBoundary = FindSingleChild(children, "UpperBoundary");

        if (children.Length != 3 || valueRef is null || lowerBoundary is null || upperBoundary is null)
        {
            throw Fes20ParseException.Reportable(
                "PropertyIsBetween element must contain exactly 1 ValueReference, 1 LowerBoundary, and 1 UpperBoundary element");
        }

        var property = ParseExpression(valueRef, defaultSrid);
        var lower = ParseBoundaryExpression(lowerBoundary, "LowerBoundary", defaultSrid);
        var upper = ParseBoundaryExpression(upperBoundary, "UpperBoundary", defaultSrid);

        return new BinaryExpression(
            new BinaryExpression(property, BinaryOperator.GreaterThanOrEqual, lower),
            BinaryOperator.And,
            new BinaryExpression(property, BinaryOperator.LessThanOrEqual, upper));
    }

    private static XElement? FindSingleChild(XElement[] children, string localName)
        => children.Where(c => c.Name.LocalName == localName).Take(2).ToArray() is [var match] ? match : null;

    private static FilterExpression ParseBoundaryExpression(XElement boundary, string boundaryName, int defaultSrid)
    {
        var children = boundary.Elements().ToArray();
        return children.Length == 1
            ? ParseExpression(children[0], defaultSrid)
            : throw Fes20ParseException.Reportable($"{boundaryName} element must contain exactly 1 child element");
    }

    private static SpatialPredicate ParseBBox(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length is not 1 and not 2)
        {
            throw Fes20ParseException.Reportable("BBOX element must contain an Envelope and an optional ValueReference.");
        }

        XElement envelope;
        FilterExpression property;
        if (children.Length == 1)
        {
            property = new PropertyReference("geometry");
            envelope = children[0];
        }
        else
        {
            var propertyRef = children[0];
            envelope = children[1];

            if (propertyRef.Name.LocalName != "ValueReference")
            {
                throw Fes20ParseException.Reportable("First child of BBOX must be ValueReference when specified.");
            }

            property = ParseValueReference(propertyRef);
        }

        var geometry = ParseGeometry(envelope, defaultSrid);

        return new SpatialPredicate(SpatialOperator.Intersects, property, geometry);
    }

    private static SpatialPredicate ParseSpatialBinary(XElement element, SpatialOperator op, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 2)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} element must contain exactly 2 child elements");
        }

        var propertyRef = children[0];
        var geometryElement = children[1];

        if (propertyRef.Name.LocalName != "ValueReference")
        {
            throw Fes20ParseException.Reportable($"First child of {DescribeElementName(element.Name)} must be ValueReference");
        }

        var property = ParseValueReference(propertyRef);
        var geometry = ParseGeometry(geometryElement, defaultSrid);

        return new SpatialPredicate(op, property, geometry);
    }

    private static SpatialDistancePredicate ParseDWithin(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 3)
        {
            throw Fes20ParseException.Reportable("DWithin element must contain exactly 3 child elements");
        }

        var propertyRef = children[0];
        var geometryElement = children[1];
        var distance = children[2];

        if (propertyRef.Name.LocalName != "ValueReference")
        {
            throw Fes20ParseException.Reportable("First child of DWithin must be ValueReference");
        }

        if (distance.Name.LocalName != "Distance")
        {
            throw Fes20ParseException.Reportable("Third child of DWithin must be Distance");
        }

        var property = ParseValueReference(propertyRef);
        var geometry = ParseGeometry(geometryElement, defaultSrid);

        return CreateDistancePredicate(SpatialOperator.DWithin, property, geometry, distance);
    }

    private static SpatialDistancePredicate ParseBeyond(XElement element, int defaultSrid)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 3)
        {
            throw Fes20ParseException.Reportable("Beyond element must contain exactly 3 child elements");
        }

        var propertyRef = children[0];
        var geometryElement = children[1];
        var distance = children[2];

        if (propertyRef.Name.LocalName != "ValueReference")
        {
            throw Fes20ParseException.Reportable("First child of Beyond must be ValueReference");
        }

        if (distance.Name.LocalName != "Distance")
        {
            throw Fes20ParseException.Reportable("Third child of Beyond must be Distance");
        }

        var property = ParseValueReference(propertyRef);
        var geometry = ParseGeometry(geometryElement, defaultSrid);

        return CreateDistancePredicate(SpatialOperator.Beyond, property, geometry, distance);
    }

    private static TemporalPredicate ParseTemporal(XElement element)
    {
        var children = element.Elements().ToArray();
        if (children.Length != 2)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} element must contain exactly 2 child elements");
        }

        if (children[0].Name.LocalName != "ValueReference")
        {
            throw Fes20ParseException.Reportable($"First child of {DescribeElementName(element.Name)} must be ValueReference");
        }

        var property = ParseValueReference(children[0]);
        var temporalOperand = ParseTemporalOperand(children[1]);

        var op = MapTemporalOperator(element.Name.LocalName);

        return new TemporalPredicate(op, property, temporalOperand);
    }

    private static TemporalOperator MapTemporalOperator(string operatorName)
        => operatorName switch
        {
            "After" => TemporalOperator.After,
            "Before" => TemporalOperator.Before,
            "Begins" => TemporalOperator.Starts,
            "BegunBy" => TemporalOperator.StartedBy,
            "Contains" => TemporalOperator.Contains,
            "Disjoint" => TemporalOperator.Disjoint,
            "During" => TemporalOperator.During,
            "Equals" => TemporalOperator.Equals,
            "EndedBy" => TemporalOperator.FinishedBy,
            "Ends" => TemporalOperator.Finishes,
            "FinishedBy" => TemporalOperator.FinishedBy,
            "Finishes" => TemporalOperator.Finishes,
            "Intersects" => TemporalOperator.Intersects,
            "Meets" => TemporalOperator.Meets,
            "MetBy" => TemporalOperator.MetBy,
            "AnyInteracts" => TemporalOperator.Intersects,
            "OverlappedBy" => TemporalOperator.OverlappedBy,
            "Overlaps" => TemporalOperator.Overlaps,
            "StartedBy" => TemporalOperator.StartedBy,
            "Starts" => TemporalOperator.Starts,
            "TContains" => TemporalOperator.Contains,
            "TEquals" => TemporalOperator.Equals,
            "TOverlaps" => TemporalOperator.Overlaps,
            _ => throw Fes20ParseException.Reportable($"Unsupported temporal operator '{DescribeName(operatorName)}'.")
        };

    private static BinaryExpression ParseResourceId(XElement element)
    {
        var rid = element.Attribute("rid")?.Value;
        if (string.IsNullOrEmpty(rid))
        {
            throw Fes20ParseException.Reportable("ResourceId element must have a 'rid' attribute");
        }

        EnsureWithinGuard(() => FilterParserGuard.EnsureStringLiteralLength(rid.Length, "ResourceId rid"));

        // Convert to property equality: id = 'rid'
        return new BinaryExpression(
            new PropertyReference("id"),
            BinaryOperator.Equal,
            new Literal(rid, LiteralType.Text));
    }

    // Every property reference passes the shared identifier limit, whichever operator carries it.
    private static PropertyReference ParseValueReference(XElement element)
    {
        var name = element.Value.Trim();
        EnsureWithinGuard(() => FilterParserGuard.EnsureIdentifierLength(name.Length, "ValueReference"));
        return new PropertyReference(name);
    }

    private static Literal ParseLiteral(XElement element)
    {
        var value = element.Value;
        EnsureWithinGuard(() => FilterParserGuard.EnsureStringLiteralLength(value.Length, "Literal"));
        var type = element.Attribute("type")?.Value;

        return InferLiteralType(value, type);
    }

    private static GeometryLiteral ParseGeometry(XElement element, int defaultSrid)
    {
        if (element.Name.LocalName == "Envelope" &&
            (element.Name.NamespaceUri() == FesNamespace || element.Name.NamespaceUri() == GmlNamespace))
        {
            return ParseEnvelope(element, defaultSrid);
        }

        if (element.Name.NamespaceUri() == GmlNamespace)
        {
            return ParseGmlGeometry(element, defaultSrid);
        }

        throw new Fes20ParseException(
            $"Unsupported geometry element: {element.Name.ExpandedName()}",
            $"Unsupported geometry element '{DescribeElementName(element.Name)}'.");
    }

    private static GeometryLiteral ParseEnvelope(XElement element, int defaultSrid)
    {
        var (srid, axisOrder) = ResolveGeometryCrs(element, defaultSrid);
        var lowerCorner = element.Elements().FirstOrDefault(e => e.Name.LocalName == "lowerCorner")?.Value;
        var upperCorner = element.Elements().FirstOrDefault(e => e.Name.LocalName == "upperCorner")?.Value;

        if (string.IsNullOrEmpty(lowerCorner) || string.IsNullOrEmpty(upperCorner))
        {
            throw Fes20ParseException.Reportable("Envelope must contain lowerCorner and upperCorner elements");
        }

        var lowerParts = lowerCorner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var upperParts = upperCorner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (lowerParts.Length < 2 || upperParts.Length < 2)
        {
            throw Fes20ParseException.Reportable("Envelope coordinates must have at least 2 dimensions");
        }

        if (!double.TryParse(lowerParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minX) ||
            !double.TryParse(lowerParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minY) ||
            !double.TryParse(upperParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxX) ||
            !double.TryParse(upperParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxY))
        {
            throw Fes20ParseException.Reportable("Invalid envelope coordinates");
        }

        EnsureExtraOrdinatesFinite(lowerParts, "Invalid envelope coordinates");
        EnsureExtraOrdinatesFinite(upperParts, "Invalid envelope coordinates");

        var lower = CreateCoordinate(minX, minY, axisOrder);
        var upper = CreateCoordinate(maxX, maxY, axisOrder);
        var wkbGeometry = CreateEnvelopeWkb(lower.X, lower.Y, upper.X, upper.Y, srid);

        return new GeometryLiteral(
            wkbGeometry,
            srid,
            XmlDocumentSerializer.Serialize(element));
    }

    private static GeometryLiteral ParseGmlGeometry(XElement element, int defaultSrid)
    {
        var (srid, axisOrder) = ResolveGeometryCrs(element, defaultSrid);
        var geometryFactory = NtsGeometryServices.Instance.CreateGeometryFactory(srid);

        var totalVertices = 0;
        Geometry geometry;
        try
        {
            geometry = element.Name.LocalName switch
            {
                "Point" => geometryFactory.CreatePoint(ParseSingleCoordinate(element, axisOrder)),
                "LineString" or "Curve" => geometryFactory.CreateLineString(ParseCoordinateSequence(element, axisOrder, ref totalVertices)),
                "Surface" when SurfacePatches(element).Length > 1 => ParseMultiPolygonGeometry(element, geometryFactory, axisOrder, ref totalVertices),
                "Polygon" or "Surface" => ParsePolygonGeometry(element, geometryFactory, axisOrder, ref totalVertices),
                "MultiPoint" => ParseMultiPointGeometry(element, geometryFactory, axisOrder, ref totalVertices),
                "MultiLineString" or "MultiCurve" => ParseMultiLineStringGeometry(element, geometryFactory, axisOrder, ref totalVertices),
                "MultiPolygon" or "MultiSurface" => ParseMultiPolygonGeometry(element, geometryFactory, axisOrder, ref totalVertices),
                _ => throw Fes20ParseException.Reportable($"GML geometry parsing is not yet implemented for {DescribeElementName(element.Name)}")
            };
        }
        catch (Exception ex) when (ex is ArgumentException or TopologyException)
        {
            var elementName = DescribeElementName(element.Name);
            throw new Fes20ParseException(
                $"Invalid GML geometry {elementName}: {ex.Message}",
                $"Invalid GML geometry {elementName}.",
                ex);
        }

        return new GeometryLiteral(
            new GeometryWkbWriter().Write(geometry),
            srid,
            XmlDocumentSerializer.Serialize(element));
    }

    private static MultiPoint ParseMultiPointGeometry(
        XElement element,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder,
        ref int totalVertices)
    {
        var pointList = new List<Point>();
        foreach (var candidate in element.Descendants())
        {
            if (candidate.Name.NamespaceUri() == GmlNamespace && candidate.Name.LocalName == "Point")
            {
                AddAndEnsureCoordinateBudget(1, ref totalVertices);
                pointList.Add(geometryFactory.CreatePoint(ParseSingleCoordinate(candidate, axisOrder)));
            }
        }

        if (pointList.Count == 0)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain at least one point member.");
        }

        return geometryFactory.CreateMultiPoint(pointList.ToArray());
    }

    private static MultiLineString ParseMultiLineStringGeometry(
        XElement element,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder,
        ref int totalVertices)
    {
        var lineList = new List<LineString>();
        foreach (var candidate in element.Descendants())
        {
            if (candidate.Name.NamespaceUri() == GmlNamespace && candidate.Name.LocalName is "LineString" or "Curve")
            {
                lineList.Add(geometryFactory.CreateLineString(ParseCoordinateSequence(candidate, axisOrder, ref totalVertices)));
            }
        }

        if (lineList.Count == 0)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain at least one line member.");
        }

        return geometryFactory.CreateMultiLineString(lineList.ToArray());
    }

    private static Geometry ParseMultiPolygonGeometry(
        XElement element,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder,
        ref int totalVertices)
    {
        var polygonList = new List<Polygon>();
        var hasAdjoiningPatches = false;
        foreach (var candidate in element.DescendantsAndSelf().Where(static candidate =>
            candidate.Name.NamespaceUri() == GmlNamespace && candidate.Name.LocalName is "Polygon" or "Surface"))
        {
            var patches = SurfacePatches(candidate);
            hasAdjoiningPatches |= patches.Length > 1;
            foreach (var polygon in patches.DefaultIfEmpty(candidate))
            {
                polygonList.Add(ParsePolygonGeometry(polygon, geometryFactory, axisOrder, ref totalVertices));
            }
        }

        if (polygonList.Count == 0)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain at least one polygon member.");
        }

        return hasAdjoiningPatches
            ? SurfacePatchMerger.For(element).Merge(polygonList, geometryFactory)
            : geometryFactory.CreateMultiPolygon(polygonList.ToArray());
    }

    private static XElement[] SurfacePatches(XElement surface)
        => surface.Elements()
            .Where(static child => child.Name.NamespaceUri() == GmlNamespace && child.Name.LocalName == "patches")
            .Elements()
            .ToArray();

    private static FilterExpression ParseTemporalOperand(XElement element)
    {
        if (element.Name.NamespaceUri() != GmlNamespace)
        {
            throw new Fes20ParseException(
                $"Unsupported temporal operand namespace: {element.Name.NamespaceUri()}",
                $"Temporal operand '{DescribeElementName(element.Name)}' must be a GML 3.2 element.");
        }

        return element.Name.LocalName switch
        {
            "TimeInstant" => ParseTimeInstant(element),
            "TimePeriod" => ParseTimePeriod(element),
            _ => throw Fes20ParseException.Reportable($"Unsupported temporal operand: {DescribeElementName(element.Name)}")
        };
    }

    private static Literal ParseTimeInstant(XElement element)
    {
        var timePosition = element.Descendants()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == "timePosition")
            ?.Value;
        if (string.IsNullOrWhiteSpace(timePosition))
        {
            throw Fes20ParseException.Reportable("TimeInstant must contain a gml:timePosition element.");
        }

        return ParseTemporalPosition(timePosition);
    }

    private static IntervalLiteral ParseTimePeriod(XElement element)
    {
        var beginPosition = FindTimePeriodPosition(element, "begin", "beginPosition");
        var endPosition = FindTimePeriodPosition(element, "end", "endPosition");

        if (string.IsNullOrWhiteSpace(beginPosition) || string.IsNullOrWhiteSpace(endPosition))
        {
            throw Fes20ParseException.Reportable("TimePeriod must contain both begin and end positions.");
        }

        return new IntervalLiteral(
            ParseTemporalPosition(beginPosition),
            ParseTemporalPosition(endPosition));
    }

    private static string? FindTimePeriodPosition(
        XElement period,
        string containerName,
        string directPositionName)
    {
        var direct = period.Elements()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == directPositionName)
            ?.Value;
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        return period.Elements()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == containerName)
            ?.Descendants()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == "timePosition")
            ?.Value;
    }

    private static Literal ParseTemporalPosition(string value)
    {
        var trimmed = value.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return new Literal(dateOnly, LiteralType.Date);
        }

        if (DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var timestamp))
        {
            return new Literal(timestamp, LiteralType.DateTime);
        }

        throw new Fes20ParseException($"Invalid temporal position '{value}'.", "Invalid temporal position in filter.");
    }

    private static Polygon ParsePolygonGeometry(
        XElement element,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder,
        ref int totalVertices)
    {
        var exterior = element.Descendants()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == "exterior")
            ?? throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain an exterior ring.");
        var shell = geometryFactory.CreateLinearRing(ParseRingCoordinates(exterior, axisOrder, ref totalVertices));
        var holeList = new List<LinearRing>();
        foreach (var candidate in element.Descendants())
        {
            if (candidate.Name.NamespaceUri() == GmlNamespace && candidate.Name.LocalName == "interior")
            {
                holeList.Add(geometryFactory.CreateLinearRing(ParseRingCoordinates(candidate, axisOrder, ref totalVertices)));
            }
        }

        return geometryFactory.CreatePolygon(shell, holeList.ToArray());
    }

    private static Coordinate[] ParseRingCoordinates(XElement ringContainer, AxisOrder axisOrder, ref int totalVertices)
    {
        var ring = ringContainer.Descendants()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == "LinearRing")
            ?? ringContainer;
        return ParseCoordinateSequence(ring, axisOrder, ref totalVertices);
    }

    private static Coordinate ParseSingleCoordinate(XElement element, AxisOrder axisOrder)
    {
        var pos = element.Descendants()
            .FirstOrDefault(candidate => candidate.Name.NamespaceUri() == GmlNamespace &&
                                         candidate.Name.LocalName == "pos");
        if (pos is null || string.IsNullOrWhiteSpace(pos.Value))
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain a gml:pos element.");
        }

        return ParseCoordinate(pos, axisOrder);
    }

    private static Coordinate[] ParseCoordinateSequence(XElement element, AxisOrder axisOrder, ref int totalVertices)
    {
        ValidateCurveSegments(element);
        var positions = new List<Coordinate>();
        foreach (var candidate in element.Descendants().Where(static candidate => candidate.Name.NamespaceUri() == GmlNamespace))
        {
            if (candidate.Name.LocalName == "posList" && !string.IsNullOrWhiteSpace(candidate.Value))
            {
                // Each segment of a curve repeats the position where the one before it ends.
                var segment = ParsePosList(candidate, axisOrder, ref totalVertices);
                var continuesCurve = positions.Count > 0 && positions[^1].Equals2D(segment[0]);
                positions.AddRange(continuesCurve ? segment[1..] : segment);
            }
            else if (candidate.Name.LocalName == "pos")
            {
                AddAndEnsureCoordinateBudget(1, ref totalVertices);
                positions.Add(ParseCoordinate(candidate, axisOrder));
            }
        }

        if (positions.Count == 0)
        {
            throw Fes20ParseException.Reportable($"{DescribeElementName(element.Name)} must contain coordinate positions.");
        }

        return positions.ToArray();
    }

    private static void ValidateCurveSegments(XElement element)
    {
        foreach (var segment in element.Descendants()
            .Where(static node => node.Name.NamespaceUri() == GmlNamespace && node.Name.LocalName == "segments")
            .SelectMany(static container => container.Elements()))
        {
            if (segment.Name.NamespaceUri() != GmlNamespace || segment.Name.LocalName != "LineStringSegment")
            {
                throw Fes20ParseException.Reportable($"Unsupported GML curve segment '{DescribeElementName(segment.Name)}'.");
            }
        }
    }

    private static Coordinate[] ParsePosList(XElement posListElement, AxisOrder axisOrder, ref int totalVertices)
    {
        // A 3D posList holds (x, y, z) triples. Reading it in pairs would regroup the ordinates
        // into different horizontal positions, so step by the declared dimension and keep
        // the two horizontal ordinates of each position.
        var dimension = ResolveSrsDimension(posListElement) ?? 2;
        var values = posListElement.Value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length < dimension || values.Length % dimension != 0)
        {
            throw Fes20ParseException.Reportable(dimension == 2
                ? "gml:posList must contain an even number of ordinates."
                : $"gml:posList ordinate count must be a multiple of srsDimension ({dimension}).");
        }

        var coordinateCount = values.Length / dimension;
        AddAndEnsureCoordinateBudget(coordinateCount, ref totalVertices);

        var coordinates = new Coordinate[coordinateCount];
        for (var i = 0; i < values.Length; i += dimension)
        {
            if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var first) ||
                !double.TryParse(values[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var second))
            {
                throw Fes20ParseException.Reportable("gml:posList contains invalid numeric ordinates.");
            }

            if (!double.IsFinite(first) || !double.IsFinite(second))
            {
                throw Fes20ParseException.Reportable("Coordinate ordinates must be finite numbers.");
            }

            for (var extra = 2; extra < dimension; extra++)
            {
                if (!double.TryParse(values[i + extra], NumberStyles.Float, CultureInfo.InvariantCulture, out var extraOrd))
                {
                    throw Fes20ParseException.Reportable("gml:posList contains invalid numeric ordinates.");
                }

                if (!double.IsFinite(extraOrd))
                {
                    throw Fes20ParseException.Reportable("Coordinate ordinates must be finite numbers.");
                }
            }

            coordinates[i / dimension] = CreateCoordinate(first, second, axisOrder);
        }

        return coordinates;
    }

    private static void AddAndEnsureCoordinateBudget(int addedVertices, ref int totalVertices)
    {
        var updated = addedVertices > FilterParserGuard.MaxGeometryVertices - totalVertices
            ? FilterParserGuard.MaxGeometryVertices + 1
            : totalVertices + addedVertices;
        try
        {
            FilterParserGeometryGuard.EnsureCoordinateCount(updated, "FES geometry literal");
        }
        catch (ArgumentException ex)
        {
            throw Fes20ParseException.Reportable(ex.Message, ex);
        }

        totalVertices = updated;
    }

    private static Coordinate ParseCoordinate(XElement posElement, AxisOrder axisOrder)
    {
        var ordinates = posElement.Value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ordinates.Length < 2)
        {
            throw Fes20ParseException.Reportable("Coordinate position must contain at least two ordinates.");
        }

        if (ResolveSrsDimension(posElement) is { } dimension && ordinates.Length != dimension)
        {
            throw Fes20ParseException.Reportable(
                $"gml:pos must contain exactly srsDimension ({dimension}) ordinates.");
        }

        if (!double.TryParse(ordinates[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var first) ||
            !double.TryParse(ordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var second))
        {
            throw Fes20ParseException.Reportable("Coordinate position contains invalid numeric ordinates.");
        }

        // NumberStyles.Float parses "NaN"/"Infinity" and silently returns Infinity on
        // exponent overflow. Either would produce a topologically invalid geometry.
        if (!double.IsFinite(first) || !double.IsFinite(second))
        {
            throw Fes20ParseException.Reportable("Coordinate ordinates must be finite numbers.");
        }

        EnsureExtraOrdinatesFinite(ordinates, "Coordinate ordinates must be finite numbers.");
        return CreateCoordinate(first, second, axisOrder);
    }

    private static void EnsureExtraOrdinatesFinite(string[] ordinates, string errorMessage)
    {
        for (var extra = 2; extra < ordinates.Length; extra++)
        {
            if (!double.TryParse(ordinates[extra], NumberStyles.Float, CultureInfo.InvariantCulture, out var extraOrd) ||
                !double.IsFinite(extraOrd))
            {
                throw Fes20ParseException.Reportable(errorMessage);
            }
        }
    }

    private static int? ResolveSrsDimension(XElement coordinateElement)
    {
        var attribute = coordinateElement.AncestorsAndSelf()
            .Select(candidate => candidate.Attribute("srsDimension"))
            .FirstOrDefault(candidate => candidate is not null);
        if (attribute is null)
        {
            return null;
        }

        if (!int.TryParse(attribute.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var dimension) ||
            dimension is < 2 or > 3)
        {
            throw Fes20ParseException.Reportable("srsDimension must be 2 or 3; other coordinate dimensions are not supported.");
        }

        return dimension;
    }

    private static Coordinate CreateCoordinate(double first, double second, AxisOrder axisOrder)
        => axisOrder == AxisOrder.NorthEast
            ? new Coordinate(second, first)
            : new Coordinate(first, second);

    private static (int Srid, AxisOrder AxisOrder) ResolveGeometryCrs(XElement element, int defaultSrid)
    {
        var srsName = element.Attribute("srsName")?.Value;
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return (defaultSrid, EpsgAxisOrderCatalog.ResolveAxisOrder(defaultSrid));
        }

        var srid = ParseSrid(srsName);
        return (srid, IsCrs84SrsName(srsName) ? AxisOrder.EastNorth : EpsgAxisOrderCatalog.ResolveAxisOrder(srid));
    }

    private static bool IsCrs84SrsName(string srsName)
    {
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return false;
        }

        var trimmed = srsName.Trim();
        return trimmed.Contains("CRS84", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("CRS:84", StringComparison.OrdinalIgnoreCase) ||
               ((trimmed.StartsWith("urn:ogc:def:crs:OGC:", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("urn:x-ogc:def:crs:OGC:", StringComparison.OrdinalIgnoreCase)) &&
                trimmed.EndsWith(":84", StringComparison.OrdinalIgnoreCase)) ||
               (trimmed.Contains("://www.opengis.net/def/crs/OGC/", StringComparison.OrdinalIgnoreCase) &&
                trimmed.EndsWith("/84", StringComparison.OrdinalIgnoreCase));
    }

    private static Literal InferLiteralType(string value, string? typeHint)
    {
        if (typeHint is null)
        {
            // An untyped FES literal takes its type from the property schema during
            // normalization. Preserve its lexical form here (including leading zeroes).
            return new Literal(value, LiteralType.Text);
        }

        try
        {
            return ParseTypedLiteralValue(value, typeHint);
        }
        catch (FormatException ex)
        {
            throw new Fes20ParseException(
                $"Cannot parse literal value '{value}' as {typeHint}: {ex.Message}",
                $"Invalid literal value for type '{DescribeName(typeHint)}'.",
                ex);
        }
        catch (OverflowException ex)
        {
            throw new Fes20ParseException(
                $"Literal value '{value}' overflows type {typeHint}: {ex.Message}",
                $"Literal value overflows type '{DescribeName(typeHint)}'.",
                ex);
        }
    }

    private static Literal ParseTypedLiteralValue(string value, string typeHint) => typeHint.ToLowerInvariant() switch
    {
        "string" or "xs:string" => new Literal(value, LiteralType.Text),
        "int" or "xs:int" => new Literal(int.Parse(value, CultureInfo.InvariantCulture), LiteralType.Number),
        "integer" or "xs:integer" => new Literal(ParseTypedInteger(value), LiteralType.Number),
        "double" or "xs:double" or "decimal" or "xs:decimal" => new Literal(ParseFiniteDouble(value, typeHint), LiteralType.Number),
        "boolean" or "xs:boolean" => new Literal(ParseTypedBoolean(value), LiteralType.Boolean),
        "date" or "xs:date" or "datetime" or "xs:datetime" => new Literal(
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
            LiteralType.DateTime),
        _ => new Literal(value, LiteralType.Text)
    };

    private static object ParseTypedInteger(string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
        {
            return longValue;
        }

        if (decimal.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimalValue))
        {
            return decimalValue;
        }

        throw new FormatException("Invalid integer literal.");
    }

    private static bool ParseTypedBoolean(string value)
        => XsdBoolean.ParseOrNull(value) ?? throw new FormatException("Invalid boolean literal.");

    private static double ParseFiniteDouble(string value, string typeHint)
    {
        var parsed = double.Parse(value, CultureInfo.InvariantCulture);
        if (!double.IsFinite(parsed))
        {
            throw new Fes20ParseException(
                $"Literal value '{value}' is not a finite {typeHint} number.",
                $"Literal value must be a finite {typeHint} number.");
        }

        return parsed;
    }

    private static string ConvertFesPatternToSql(string pattern, string wildCard, string singleChar, string escapeChar)
    {
        if (string.IsNullOrEmpty(wildCard) || string.IsNullOrEmpty(singleChar) || string.IsNullOrEmpty(escapeChar))
        {
            throw Fes20ParseException.Reportable("PropertyIsLike wildcard, singleChar, and escapeChar values must be non-empty.");
        }

        var builder = new StringBuilder(pattern.Length * 2);

        for (var index = 0; index < pattern.Length;)
        {
            if (MatchesToken(pattern, escapeChar, index))
            {
                index += escapeChar.Length;
                if (index >= pattern.Length)
                {
                    AppendEscapedSqlLikeText(builder, escapeChar);
                    break;
                }

                if (MatchesToken(pattern, wildCard, index))
                {
                    AppendEscapedSqlLikeText(builder, wildCard);
                    index += wildCard.Length;
                    continue;
                }

                if (MatchesToken(pattern, singleChar, index))
                {
                    AppendEscapedSqlLikeText(builder, singleChar);
                    index += singleChar.Length;
                    continue;
                }

                if (MatchesToken(pattern, escapeChar, index))
                {
                    AppendEscapedSqlLikeText(builder, escapeChar);
                    index += escapeChar.Length;
                    continue;
                }

                AppendEscapedSqlLikeCharacter(builder, pattern[index]);
                index++;
                continue;
            }

            if (MatchesToken(pattern, wildCard, index))
            {
                builder.Append('%');
                index += wildCard.Length;
                continue;
            }

            if (MatchesToken(pattern, singleChar, index))
            {
                builder.Append('_');
                index += singleChar.Length;
                continue;
            }

            AppendEscapedSqlLikeCharacter(builder, pattern[index]);
            index++;
        }

        return builder.ToString();
    }

    private static SpatialDistancePredicate CreateDistancePredicate(
        SpatialOperator spatialOperator,
        FilterExpression property,
        FilterExpression geometry,
        XElement distanceElement)
        => new(spatialOperator, property, geometry, ParseDistanceLiteral(distanceElement))
        {
            // A uom-qualified distance is metres from here on; translators convert it to a
            // projected layer's native unit. A bare value keeps its native reading.
            DistanceInMeters = !string.IsNullOrEmpty(distanceElement.Attribute("uom")?.Value)
        };

    private static Literal ParseDistanceLiteral(XElement distanceElement)
    {
        if (!double.TryParse(distanceElement.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance) ||
            !double.IsFinite(distance) ||
            distance < 0)
        {
            throw Fes20ParseException.Reportable("Distance element must contain a finite non-negative numeric value.");
        }

        // FES 2.0 §7.8.3 (DistanceBufferType): the uom attribute is mandatory.
        // Convert to metres so the downstream translator always receives a
        // consistent unit (ST_DWithin on the geography path interprets the
        // distance as metres).
        var uom = distanceElement.Attribute("uom")?.Value;
        distance = ConvertDistanceToMetres(distance, uom);
        if (!double.IsFinite(distance) || distance < 0)
        {
            throw Fes20ParseException.Reportable("Distance element value overflows to a non-finite distance.");
        }

        return new Literal(distance, LiteralType.Number);
    }

    private static double ConvertDistanceToMetres(double value, string? uom)
    {
        if (string.IsNullOrEmpty(uom))
        {
            // The attribute is mandatory per FES 2.0.  Accept a missing uom as
            // metres for tolerance with non-conformant clients, matching the
            // original behaviour (silent pass-through of the raw value).
            return value;
        }

        return uom switch
        {
            // Exact SI metre representations
            "m" or "M" or "metre" or "metres" or "meter" or "meters"
                or "urn:ogc:def:uom:OGC::m"
                or "http://www.opengis.net/def/uom/OGC/1.0/metre" => value,

            // Kilometre
            "km" or "kilometre" or "kilometres" or "kilometer" or "kilometers"
                or "urn:ogc:def:uom:OGC::km"
                or "http://www.opengis.net/def/uom/OGC/1.0/kilometre" => value * 1_000.0,

            // Foot (international)
            "ft" or "foot" or "feet"
                or "urn:ogc:def:uom:OGC::ft"
                or "[ft_i]"   // UCUM
                or "http://www.opengis.net/def/uom/OGC/1.0/foot" => value * 0.3048,

            // US survey foot
            "us-ft" or "[ft_us]" => value * (1200.0 / 3937.0),

            // Mile (statute)
            "mi" or "mile" or "miles"
                or "urn:ogc:def:uom:OGC::mi"
                or "[mi_i]"   // UCUM
                or "http://www.opengis.net/def/uom/OGC/1.0/StatuteMile" => value * 1_609.344,

            // Nautical mile
            "NM" or "nmi" or "[nmi_i]"
                or "urn:ogc:def:uom:OGC::nmi"
                or "http://www.opengis.net/def/uom/OGC/1.0/NauticalMile" => value * 1_852.0,

            // Yard
            "yd" or "yard" or "yards"
                or "[yd_i]"   // UCUM
                or "http://www.opengis.net/def/uom/OGC/1.0/yard" => value * 0.9144,

            _ => throw new Fes20ParseException(
                $"Unrecognised or unsupported distance unit-of-measure '{uom}'. " +
                "Use a standard linear unit (m, km, ft, mi, NM, yd or an OGC URN/URL equivalent).",
                "Unrecognised or unsupported distance unit-of-measure. " +
                "Use a standard linear unit (m, km, ft, mi, NM, yd or an OGC URN/URL equivalent).")
        };
    }

    private static bool MatchesToken(string text, string token, int index)
        => index + token.Length <= text.Length &&
           string.CompareOrdinal(text, index, token, 0, token.Length) == 0;

    private static void AppendEscapedSqlLikeText(StringBuilder builder, string value)
    {
        foreach (var character in value)
        {
            AppendEscapedSqlLikeCharacter(builder, character);
        }
    }

    private static void AppendEscapedSqlLikeCharacter(StringBuilder builder, char character)
    {
        if (character is '%' or '_' or '\\')
        {
            builder.Append('\\');
        }

        builder.Append(character);
    }

    private static int ParseSrid(string srsName)
        => TryParseSrid(srsName, out var srid)
            ? srid
            : throw new Fes20ParseException(
                $"Unsupported or unrecognized srsName '{srsName}'.",
                "Unsupported or unrecognized srsName on a filter geometry.");

    private static bool TryParseSrid(string srsName, out int srid)
    {
        srid = 0;
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return false;
        }

        // CRS84 (bare token or OGC URI/URN form) is WGS 84 in lon,lat axis order. The axis order
        // is applied separately in ResolveGeometryCrs; here it resolves to EPSG:4326.
        if (IsCrs84SrsName(srsName))
        {
            srid = 4326;
            return true;
        }

        if (srsName.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(srsName[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsgCode)
            && epsgCode > 0)
        {
            srid = epsgCode;
            return true;
        }

        // OGC URN forms. The authority may be `ogc` or the historical `x-ogc`, and the version
        // segment between `EPSG:` and the code may be empty (urn:ogc:def:crs:EPSG::4326) or an
        // explicit version (urn:ogc:def:crs:EPSG:6.9:25831). Only the trailing code segment is
        // authoritative, so parse it regardless of the version form.
        if ((srsName.StartsWith("urn:ogc:def:crs:EPSG:", StringComparison.OrdinalIgnoreCase)
                || srsName.StartsWith("urn:x-ogc:def:crs:EPSG:", StringComparison.OrdinalIgnoreCase))
            && srsName.LastIndexOf(':') is var lastColon
            && lastColon >= 0
            && int.TryParse(srsName[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var urnEpsgCode)
            && urnEpsgCode > 0)
        {
            srid = urnEpsgCode;
            return true;
        }

        // OGC URL form: http[s]://www.opengis.net/def/crs/EPSG/<version>/<code>
        const string OgcUrlPrefix = "://www.opengis.net/def/crs/";
        var urlMarker = srsName.IndexOf(OgcUrlPrefix, StringComparison.OrdinalIgnoreCase);
        if (urlMarker > 0)
        {
            var remainder = srsName[(urlMarker + OgcUrlPrefix.Length)..];
            var segments = remainder.Split('/');
            if (segments.Length >= 3
                && string.Equals(segments[0], "EPSG", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(segments[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var urlEpsgCode)
                && urlEpsgCode > 0)
            {
                srid = urlEpsgCode;
                return true;
            }
        }

        return false;
    }

    private static byte[] CreateEnvelopeWkb(double minX, double minY, double maxX, double maxY, int srid)
    {
        var geometryFactory = NtsGeometryServices.Instance.CreateGeometryFactory(srid);
        var isGeographic = SpatialReference.Create(srid).IsGeographic;
        ValidateEnvelopeCoordinates(minX, minY, maxX, maxY, isGeographic);
        Geometry geometry;

        if (isGeographic && minX > maxX)
        {
            var eastHemisphere = CreateEnvelopePolygon(geometryFactory, minX, minY, 180.0, maxY);
            var westHemisphere = CreateEnvelopePolygon(geometryFactory, -180.0, minY, maxX, maxY);
            geometry = geometryFactory.CreateMultiPolygon([eastHemisphere, westHemisphere]);
        }
        else
        {
            geometry = geometryFactory.ToGeometry(new Envelope(minX, maxX, minY, maxY));
        }

        return new GeometryWkbWriter().Write(geometry);
    }

    private static void ValidateEnvelopeCoordinates(
        double minX,
        double minY,
        double maxX,
        double maxY,
        bool isGeographic)
    {
        if (!IsValidCoordinate(minX) || !IsValidCoordinate(minY) ||
            !IsValidCoordinate(maxX) || !IsValidCoordinate(maxY) ||
            minY >= maxY ||
            (!isGeographic && minX >= maxX) ||
            (isGeographic && Math.Abs(minX - maxX) < CoordinateEpsilon))
        {
            throw Fes20ParseException.Reportable("Invalid envelope coordinates");
        }

        if (isGeographic &&
            (!IsValidLongitude(minX) || !IsValidLongitude(maxX) ||
             !IsValidLatitude(minY) || !IsValidLatitude(maxY)))
        {
            throw Fes20ParseException.Reportable("Invalid envelope coordinates");
        }
    }

    // Tolerance for comparing envelope longitude bounds; avoids exact floating-point
    // equality checks when detecting a degenerate (zero-width) geographic envelope.
    private const double CoordinateEpsilon = 1e-9;

    private static bool IsValidCoordinate(double coordinate)
        => !double.IsNaN(coordinate) &&
           !double.IsInfinity(coordinate) &&
           coordinate >= -40_000_000 &&
           coordinate <= 40_000_000;

    private static bool IsValidLongitude(double coordinate)
        => coordinate >= -180.0 && coordinate <= 180.0;

    private static bool IsValidLatitude(double coordinate)
        => coordinate >= -90.0 && coordinate <= 90.0;

    private static Polygon CreateEnvelopePolygon(
        GeometryFactory geometryFactory,
        double minX,
        double minY,
        double maxX,
        double maxY)
        => geometryFactory.CreatePolygon(
            [
                new Coordinate(minX, minY),
                new Coordinate(maxX, minY),
                new Coordinate(maxX, maxY),
                new Coordinate(minX, maxY),
                new Coordinate(minX, minY)
            ]);
}

public sealed class Fes20ParseException : Exception
{
    public Fes20ParseException(string message) : base(message) { }

    public Fes20ParseException(string message, Exception innerException) : base(message, innerException) { }

    public Fes20ParseException(string message, string clientReason, Exception? innerException = null)
        : base(message, innerException)
    {
        ClientReason = clientReason;
    }

    public string? ClientReason { get; }

    public static Fes20ParseException Reportable(string reason, Exception? innerException = null)
        => new(reason, reason, innerException);
}
