// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

internal static class GrpcLargeEdits
{
    // With 500 features this comes just under the 16 MB message limit.
    internal const int VerticesPerFeature = 1_600;

    public static Proto.ApplyEditsRequest Create(int featureCount)
    {
        var request = new Proto.ApplyEditsRequest { RollbackOnFailure = true };
        request.Adds.AddRange(Enumerable.Range(1, featureCount).Select(static index => new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = $"Parcel {index}" } },
            Geometry = Circle(centre: -170 + (index * 0.5)),
        }));
        return request;
    }

    private static Proto.Geometry Circle(double centre)
    {
        var ring = new Proto.CoordinateSequence();
        ring.Coords.AddRange(Enumerable.Range(0, VerticesPerFeature).Select(vertex =>
        {
            var angle = -Math.Tau * (vertex % (VerticesPerFeature - 1)) / (VerticesPerFeature - 1);
            return new Proto.Coordinate { X = centre + (0.2 * Math.Cos(angle)), Y = 20 + (0.2 * Math.Sin(angle)) };
        }));
        return new Proto.Geometry { Polygon = new Proto.PolygonGeometry { Rings = { ring } } };
    }
}
