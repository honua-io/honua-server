// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Protocols.Ogc.Api.Coverages.Services;

internal sealed partial class ZarrCoverageService
{
    // Both parts are null for a segment whose axis has no coordinates; it is then read as grid indices.
    private static (ZarrCoverageDimensionSubset? Subset, string? Error) ResolveCoordinateSubset(
        (ZarrStoreMetadata Metadata, ZarrArrayMetadata Array) target,
        string segment)
    {
        var spatial = ResolveSpatialSubset(target, segment);
        if (spatial is not (null, null))
        {
            return spatial;
        }

        // A subset targeting a declared additional coordinate axis
        // (vertical/elevation/named) is resolved from coordinate values to a
        // grid-index slice through the shared coordinate-axis indexer.
        if (!TryMatchCoordinateAxis(target.Metadata, segment, out var axis))
        {
            return (null, null);
        }

        return TryResolveCoordinateSubset(axis!, segment, out var subset, out var error) ? (subset, null) : (null, error);
    }

    // null for a segment that names no spatial axis of a georeferenced store; those keep their own rules.
    private static (ZarrCoverageDimensionSubset? Subset, string? Error) ResolveSpatialSubset(
        (ZarrStoreMetadata Metadata, ZarrArrayMetadata Array) target,
        string segment)
    {
        var (metadata, array) = target;
        var axisName = segment.Split('(', 2)[0].Trim();
        var axis = metadata.Srid > 0 ? ResolveSpatialAxis(target, axisName) : ZarrSpatialAxis.None;
        if (axis == ZarrSpatialAxis.None)
        {
            return (null, null);
        }

        var dimension = Array.FindIndex(array.DimensionNames, name => axis == ZarrSpatialAxis.X
            ? IsXDimension(metadata, name)
            : IsYDimension(metadata, name));
        var extent = metadata.Extent;
        var (min, max) = axis == ZarrSpatialAxis.X ? (extent.XMin, extent.XMax) : (extent.YMin, extent.YMax);
        if (dimension < 0 || array.Shape[dimension] <= 0 || !(max > min))
        {
            return (null, $"Variable '{array.Name}' has no axis '{axisName}' to subset by coordinate.");
        }

        var (bounds, error) = ParseCoordinateBounds(axisName, segment);
        if (bounds is not { } range)
        {
            return (null, error);
        }

        var (low, high) = (Math.Max(range.Low ?? min, min), Math.Min(range.High ?? max, max));
        var isReversed = range.Low > range.High || low > high;
        var cells = axis == ZarrSpatialAxis.X
            ? ZarrSpatialAxisCells.AlongX(metadata, array.Shape[dimension])
            : ZarrSpatialAxisCells.AlongY(metadata, array.Shape[dimension]);
        var (start, stop) = isReversed ? (0, 0) : low < high ? cells.Overlapping(low, high) : cells.Containing(low);
        return stop > start
            ? (new ZarrCoverageDimensionSubset(array.DimensionNames[dimension], start, stop), null)
            : (null, $"Subset '{segment.Trim()}' must satisfy low <= high and intersect the coverage extent in storage-CRS coordinates.");
    }

    private static ((double? Low, double? High)? Bounds, string? Error) ParseCoordinateBounds(string axisName, string segment)
    {
        var trimmed = segment.Trim();
        var open = trimmed.IndexOf('(', StringComparison.Ordinal);
        var spec = open > 0 && trimmed.EndsWith(')') ? trimmed[(open + 1)..^1].Trim() : string.Empty;
        if (spec.Length == 0)
        {
            return (null, $"Invalid subset expression '{trimmed}'. Use subset={axisName}(value) or subset={axisName}(low:high).");
        }

        var separator = spec.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0)
        {
            return TryParseCoordinate(spec, out var coordinate)
                ? ((coordinate, coordinate), null)
                : (null, CreateCoordinateError(trimmed, axisName));
        }

        // Open-ended bounds: `axis(*:high)` / `axis(low:*)` per OGC subsetting.
        var low = ParseOpenBound(spec[..separator].Trim(), out var lowOk);
        var high = ParseOpenBound(spec[(separator + 1)..].Trim(), out var highOk);
        return lowOk && highOk ? ((low, high), null) : (null, CreateCoordinateError(trimmed, axisName));
    }
}
