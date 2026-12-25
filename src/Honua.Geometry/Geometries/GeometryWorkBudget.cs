// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Geometries;

// Comparisons of a vertex or segment with another that one request may make. Not safe for concurrent use.
public sealed class GeometryWorkBudget(long comparisons, CancellationToken cancellationToken)
{
    private readonly long _limit = comparisons;
    private long _remaining = comparisons;

    public void Take(long count)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _remaining -= count;
        if (_remaining < 0)
        {
            throw new GeometryWorkLimitException(_limit);
        }
    }
}

public sealed class GeometryWorkLimitException(long comparisons) : ArgumentException(string.Create(
    CultureInfo.InvariantCulture,
    $"The geometries need more than {comparisons} comparisons of vertices and segments. Send simpler or fewer geometries."));
