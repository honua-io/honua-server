// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class FeatureRegion
{
    private readonly NtsGeometry _geometry;
    private readonly RegionBbox? _bbox;

    private FeatureRegion(NtsGeometry geometry, RegionBbox? bbox)
    {
        _geometry = geometry;
        _bbox = bbox;
    }

    internal static FeatureRegion Read(StepInputReader inputs)
    {
        if (inputs.TryGet("wkt", out var wkt) && !string.IsNullOrWhiteSpace(wkt))
        {
            return new FeatureRegion(ReadWkt(wkt), bbox: null);
        }

        if (inputs.TryGet("bbox", out var bbox) && !string.IsNullOrWhiteSpace(bbox))
        {
            var parsed = ReadBbox(bbox);
            return new FeatureRegion(parsed.ToGeometry(), parsed);
        }

        throw new TransformInputException(
            "requires a 'bbox' (minX,minY,maxX,maxY) or a 'wkt' region option.");
    }

    internal NtsGeometry GeometryFor(NtsGeometry feature)
        => _bbox is null || _bbox.AppliesTo(feature)
            ? _geometry
            : throw new TransformInputException(
                $"'bbox' has minX greater than maxX, which needs longitude/latitude features, but SRID {feature.SRID} is projected.");

    private static NtsGeometry ReadWkt(string wkt)
    {
        try
        {
            return GeometryExecutorSupport.ReadBoundedWkt(wkt, "WKT region");
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException)
        {
            throw new TransformInputException("'wkt' region could not be parsed.");
        }
    }

    private static RegionBbox ReadBbox(string raw)
    {
        var bbox = RegionBbox.TryParse(raw)
            ?? throw new TransformInputException("'bbox' must be 'minX,minY,maxX,maxY' with four finite numeric values.");
        return bbox.DescribeInvalidExtent() is { } problem
            ? throw new TransformInputException($"'bbox' is invalid: {problem}.")
            : bbox;
    }
}
