// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// Projects every WGS84 point to one fixed point in the target SRID, or reports the SRID unsupported when the point is null.
internal sealed class FixedPointTransformService((double X, double Y)? projected) : ICoordinateTransformService
{
    public List<(double X, double Y, int FromSrid, int ToSrid)> Calls { get; } = [];

    public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((x, y, fromSrid, toSrid));
        return ValueTask.FromResult(projected);
    }
}
