// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Protocols.GeoServices.ImageServer.Models;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal interface IImageServerMultidimensionalInfoBuilder
{
    Task<ImageServerMultidimensionalInfo?> BuildAsync(
        int layerId,
        CancellationToken cancellationToken);

    Task<ImageServerCoverageGrid?> DescribeGridAsync(
        int layerId,
        CancellationToken cancellationToken);
}

internal sealed class ImageServerMultidimensionalInfoBuilder(
    IMultidimensionalCoverageStore? coverageStore = null) : IImageServerMultidimensionalInfoBuilder
{
    private int _loadedLayer = int.MinValue;
    private MultidimensionalCoverageRegistration[]? _loaded;

    private const int MaxEnumerableSize = 10_000;

    // GSR standard dimension axis names.
    private const string StdTimeDimension = "StdTime";
    private const string StdZDimension = "StdZ";

    // CF coordinate names commonly used for vertical / temporal axes.
    private static readonly HashSet<string> TimeDimensionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "time", "t", "stdtime", "valid_time", "forecast_time"
    };

    private static readonly HashSet<string> VerticalDimensionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "z", "level", "depth", "altitude", "height", "pressure", "plev", "lev", "stdz"
    };

    public async Task<ImageServerMultidimensionalInfo?> BuildAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var registrations = await LoadAsync(layerId, cancellationToken).ConfigureAwait(false);
        var scanned = registrations
            .Where(static r => r.Metadata is not null && r.Metadata.Variables.Count > 0)
            .ToArray();

        if (scanned.Length == 0)
        {
            return null;
        }

        var variables = scanned
            .SelectMany(static r => r.Metadata!.Variables.Select(v => (Metadata: r.Metadata!, Variable: v)))
            .Select(static pair => MapVariable(pair.Metadata, pair.Variable))
            .ToArray();

        return new ImageServerMultidimensionalInfo { Variables = variables };
    }

    public async Task<ImageServerCoverageGrid?> DescribeGridAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var registrations = await LoadAsync(layerId, cancellationToken).ConfigureAwait(false);
        foreach (var registration in registrations)
        {
            if (registration.Metadata is { } metadata &&
                ImageServerCoverageRaster.TryDescribe(metadata) is { } grid)
            {
                return grid;
            }
        }

        return null;
    }

    private async Task<MultidimensionalCoverageRegistration[]> LoadAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        if (_loaded is not null && _loadedLayer == layerId)
        {
            return _loaded;
        }

        var loaded = coverageStore is null
            ? []
            : await coverageStore.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        _loadedLayer = layerId;
        _loaded = loaded;
        return loaded;
    }

    private static ImageServerMultidimensionalVariable MapVariable(
        MultidimensionalCoverageMetadata metadata,
        MultidimensionalCoverageVariable variable)
    {
        var dimensions = variable.Dimensions
            .Select(dimension => MapDimension(metadata, dimension))
            .Where(static dimension => dimension is not null)
            .Select(static dimension => dimension!)
            .ToArray();

        return new ImageServerMultidimensionalVariable
        {
            Name = variable.Name,
            Description = variable.LongName ?? variable.StandardName,
            Unit = variable.Units,
            Dimensions = dimensions
        };
    }

    private static ImageServerMultidimensionalDimension? MapDimension(
        MultidimensionalCoverageMetadata metadata,
        MultidimensionalCoverageDimension dimension)
    {
        // Horizontal axes are the raster grid, not slice dimensions. the reference GSR server
        // advertises only StdTime, StdZ, and other non-spatial axes.
        if (dimension.Axis is MultidimensionalAxisKind.HorizontalX or MultidimensionalAxisKind.HorizontalY)
        {
            return null;
        }

        var isTime = dimension.Axis == MultidimensionalAxisKind.Temporal ||
                     TimeDimensionNames.Contains(dimension.Name);
        if (isTime && metadata.Temporal is { } temporal)
        {
            var min = (double)temporal.Start.ToUnixTimeMilliseconds();
            var max = (double)temporal.End.ToUnixTimeMilliseconds();
            var size = temporal.StepCount > 0 ? temporal.StepCount : dimension.Size;
            var values = EnumerateRegularValues(min, max, size);
            return new ImageServerMultidimensionalDimension
            {
                Name = StdTimeDimension,
                Unit = "ISO8601",
                Extent = [min, max],
                // A regular axis whose coordinate values we can enumerate; surfacing the
                // values lets the slices operation enumerate one slice per coordinate.
                // Irregular/extent-only axes leave Values null.
                Values = values,
                HasRegularIntervals = values is not null,
                DimensionSize = size
            };
        }

        var isVertical = dimension.Axis == MultidimensionalAxisKind.Vertical ||
                         VerticalDimensionNames.Contains(dimension.Name);
        if (isVertical && metadata.Vertical is { } vertical)
        {
            var size = dimension.Size > 0 ? dimension.Size : vertical.StepCount;
            var values = ReadStoredLevels(vertical, size);
            return new ImageServerMultidimensionalDimension
            {
                Name = StdZDimension,
                Unit = string.IsNullOrWhiteSpace(vertical.Units) ? null : vertical.Units,
                Extent = [vertical.Min, vertical.Max],
                Values = values,
                HasRegularIntervals = values is not null && IsEvenlySpaced(values),
                DimensionSize = size
            };
        }

        // Generic / spatial axis: expose name + size only, no synthetic extent.
        return new ImageServerMultidimensionalDimension
        {
            Name = dimension.Name,
            HasRegularIntervals = false,
            DimensionSize = dimension.Size
        };
    }

    private static double[]? ReadStoredLevels(VerticalExtent vertical, long size)
        => vertical.StoredLevels is { Length: <= MaxEnumerableSize } levels && levels.Length == size ? levels : null;

    private static bool IsEvenlySpaced(double[] values)
    {
        const double RelativeTolerance = 1e-6;
        if (values.Length < 2)
        {
            return true;
        }

        var step = (values[^1] - values[0]) / (values.Length - 1);
        return Math.Abs(step) > 0 && values.Zip(values.Skip(1), static (previous, next) => next - previous)
            .All(gap => Math.Abs(gap - step) <= Math.Abs(step) * RelativeTolerance);
    }

    // A regular axis that advertises dimensionSize N must emit N coordinates, and an axis that cannot be enumerated safely contributes no slices.
    private static double[]? EnumerateRegularValues(double min, double max, long size)
    {
        if (size <= 0 || size > MaxEnumerableSize)
        {
            return null;
        }

        if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(max - min))
        {
            return null;
        }

        var count = (int)size;
        var values = new double[count];
        if (count == 1)
        {
            // A single-coordinate axis pins to its lower bound (== upper bound for a
            // degenerate extent).
            values[0] = min;
            return values;
        }

        var step = (max - min) / (count - 1);
        for (var i = 0; i < count; i++)
        {
            // Anchor the final value exactly on max to avoid floating-point drift at the
            // inclusive upper bound.
            values[i] = i == count - 1 ? max : min + (step * i);
        }

        return values;
    }
}
