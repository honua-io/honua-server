// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

// A tile carries per-vertex colors exactly when its layer declares 3D symbology.
public sealed record SceneTileLayout(
    MetadataV2ExtrusionInfo? Extrusion,
    IReadOnlyList<SceneAttributeSchema> Attributes,
    Symbology3D? Symbology);

// Projects the binary buffers GeometryTileBuilder will emit (vertex buffers and property table
// columns), so a job can be refused before the buffers are allocated. Mirrors the builder's
// triangulation per geometry kind and its column encodings.
public static class SceneOutputProjection
{
    // One GLB is a single managed byte array; a tile's buffers stay well below the array limit so the
    // JSON chunk and alignment padding still fit beside them.
    public const long MaxTileBytes = 1L << 30;

    private const int PositionBytesPerVertex = 3 * sizeof(float);
    private const int FeatureIdBytesPerVertex = sizeof(float);
    private const int ColorBytesPerVertex = 4;
    private const int StringOffsetBytes = sizeof(uint);
    private const int EmptyStringColumnPadBytes = 1;
    private const int FlatTriangleFanOffset = 2;
    private const int VerticesPerTriangle = 3;
    private const int ExtrudedVerticesPerRingVertex = 12;
    private const int LineVerticesPerSegment = 2;

    public static long FeatureBytes(SceneFeature feature, SceneTileLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var vertexBytes = VertexCount(feature, layout.Extrusion) * BytesPerVertex(layout);
        var attributeBytes = 0L;
        foreach (var attribute in layout.Attributes)
        {
            attributeBytes += CellBytes(attribute, feature);
        }

        return checked(vertexBytes + attributeBytes);
    }

    public static long TileBytes(IReadOnlyList<SceneFeature> features, SceneTileLayout layout)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(layout);
        var bytes = 0L;
        foreach (var feature in features)
        {
            bytes = checked(bytes + FeatureBytes(feature, layout));
        }

        foreach (var attribute in layout.Attributes)
        {
            bytes = checked(bytes + ColumnFixedBytes(attribute, features));
        }

        return bytes;
    }

    public static long VertexCount(SceneFeature feature, MetadataV2ExtrusionInfo? extrusion)
    {
        ArgumentNullException.ThrowIfNull(feature);
        var geometry = feature.Geometry;
        var parts = geometry.Parts is { Count: > 0 } multipart ? multipart : [geometry.Vertices];
        return geometry.Kind switch
        {
            SceneGeometryKind.Point => geometry.Vertices.Count,
            SceneGeometryKind.LineString => parts.Sum(static part => LineVertexCount(part.Count)),
            SceneGeometryKind.Polygon => extrusion is null
                ? parts.Sum(static ring => FlatRingVertexCount(DistinctRingVertexCount(ring)))
                : parts.Sum(static ring => ExtrudedRingVertexCount(DistinctRingVertexCount(ring))),
            _ => 0
        };
    }

    // A string cell is its UTF-8 bytes plus one offset; a numeric cell is one component.
    private static long CellBytes(SceneAttributeSchema attribute, SceneFeature feature)
    {
        if (attribute.SchemaType != SceneMetadataColumn.StringSchemaType)
        {
            return ComponentBytes(attribute.SchemaComponentType);
        }

        feature.Attributes.TryGetValue(attribute.FieldName, out var value);
        return Encoding.UTF8.GetByteCount(SceneMetadataColumn.FormatStringValue(value)) + StringOffsetBytes;
    }

    // A string column carries one offset more than it has features, and one pad byte when every value is empty.
    private static long ColumnFixedBytes(SceneAttributeSchema attribute, IReadOnlyList<SceneFeature> features)
    {
        if (attribute.SchemaType != SceneMetadataColumn.StringSchemaType)
        {
            return 0;
        }

        var allEmpty = features.All(feature =>
            !feature.Attributes.TryGetValue(attribute.FieldName, out var value)
            || SceneMetadataColumn.FormatStringValue(value).Length == 0);
        return StringOffsetBytes + (allEmpty ? EmptyStringColumnPadBytes : 0);
    }

    private static int ComponentBytes(string componentType) => componentType switch
    {
        "FLOAT32" or "INT32" => sizeof(int),
        _ => sizeof(long)
    };

    private static long LineVertexCount(int pointCount)
        => pointCount < LineVerticesPerSegment ? 0 : (long)LineVerticesPerSegment * (pointCount - 1);

    private static int DistinctRingVertexCount(IReadOnlyList<SceneVertex> ring)
    {
        var count = ring.Count;
        return count >= VerticesPerTriangle && SceneVertexCoordinates.IsRingClosingDuplicate(ring[0], ring[count - 1])
            ? count - 1
            : count;
    }

    private static long FlatRingVertexCount(int count)
        => count < VerticesPerTriangle ? 0 : (long)VerticesPerTriangle * (count - FlatTriangleFanOffset);

    // Top and bottom fans (3(n-2) each) plus two wall triangles per edge (6n) = 12n - 12.
    private static long ExtrudedRingVertexCount(int count)
        => count < VerticesPerTriangle ? 0 : ((long)ExtrudedVerticesPerRingVertex * count) - ExtrudedVerticesPerRingVertex;

    private static int BytesPerVertex(SceneTileLayout layout)
        => PositionBytesPerVertex + FeatureIdBytesPerVertex + (layout.Symbology is null ? 0 : ColorBytesPerVertex);
}
