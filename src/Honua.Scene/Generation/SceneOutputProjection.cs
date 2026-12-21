// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

// Projects the vertex buffers GeometryTileBuilder will emit, so a job can be refused before the
// buffers are allocated. Mirrors the builder's triangulation per geometry kind.
public static class SceneOutputProjection
{
    // One GLB is a single managed byte array; a tile's geometry stays well below the array limit so the
    // property table and JSON chunk still fit beside it.
    public const long MaxTileBytes = 1L << 30;

    private const int PositionBytesPerVertex = 3 * sizeof(float);
    private const int FeatureIdBytesPerVertex = sizeof(float);
    private const int ColorBytesPerVertex = 4;
    private const int FlatTriangleFanOffset = 2;
    private const int VerticesPerTriangle = 3;
    private const int ExtrudedVerticesPerRingVertex = 12;
    private const int LineVerticesPerSegment = 2;

    public static long FeatureBytes(SceneFeature feature, MetadataV2ExtrusionInfo? extrusion)
        => VertexCount(feature, extrusion is not null) * BytesPerVertex(withColors: false);

    public static long TileBytes(IReadOnlyList<SceneFeature> features, MetadataV2ExtrusionInfo? extrusion, bool withColors)
    {
        ArgumentNullException.ThrowIfNull(features);
        var vertices = 0L;
        foreach (var feature in features)
        {
            vertices += VertexCount(feature, extrusion is not null);
        }

        return vertices * BytesPerVertex(withColors);
    }

    public static long VertexCount(SceneFeature feature, bool extruded)
    {
        ArgumentNullException.ThrowIfNull(feature);
        var geometry = feature.Geometry;
        var parts = geometry.Parts is { Count: > 0 } multipart ? multipart : [geometry.Vertices];
        return geometry.Kind switch
        {
            SceneGeometryKind.Point => geometry.Vertices.Count,
            SceneGeometryKind.LineString => parts.Sum(static part => LineVertexCount(part.Count)),
            SceneGeometryKind.Polygon => parts.Sum(ring => RingVertexCount(ring, extruded)),
            _ => 0
        };
    }

    private static long LineVertexCount(int pointCount)
        => pointCount < LineVerticesPerSegment ? 0 : (long)LineVerticesPerSegment * (pointCount - 1);

    private static long RingVertexCount(IReadOnlyList<SceneVertex> ring, bool extruded)
    {
        var count = ring.Count;
        if (count >= VerticesPerTriangle && SceneVertexCoordinates.IsRingClosingDuplicate(ring[0], ring[count - 1]))
        {
            count--;
        }

        if (count < VerticesPerTriangle)
        {
            return 0;
        }

        // Extruded: top and bottom fans (3(n-2) each) plus two wall triangles per edge (6n) = 12n - 12.
        return extruded
            ? ((long)ExtrudedVerticesPerRingVertex * count) - ExtrudedVerticesPerRingVertex
            : (long)VerticesPerTriangle * (count - FlatTriangleFanOffset);
    }

    private static int BytesPerVertex(bool withColors)
        => PositionBytesPerVertex + FeatureIdBytesPerVertex + (withColors ? ColorBytesPerVertex : 0);
}
