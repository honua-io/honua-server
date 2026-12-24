// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.Generation;

public sealed class SceneOutputProjectionTests
{
    private const int BytesPerVertex = 16;

    // The height field extrudes polygons; null leaves the geometry flat.
    public static TheoryData<SceneGeometryKind, string?> Shapes => new()
    {
        { SceneGeometryKind.Polygon, "height" },
        { SceneGeometryKind.Polygon, null },
        { SceneGeometryKind.LineString, null },
        { SceneGeometryKind.Point, null }
    };

    [UnitTheory]
    [MemberData(nameof(Shapes))]
    public void TileBytes_MatchesTheVerticesTheBuilderEmits(SceneGeometryKind kind, string? heightField)
    {
        SceneFeature[] features = [Feature(kind, ringPoints: 6), Feature(kind, ringPoints: 4)];
        var extrusion = heightField is null ? null : new MetadataV2ExtrusionInfo { HeightField = heightField };

        var glb = GeometryTileBuilder.BuildGlb(features, [], extrusion);

        SceneOutputProjection.TileBytes(features, new SceneTileLayout(extrusion, [], Symbology: null))
            .Should().Be(PositionAccessorCount(glb) * BytesPerVertex);
    }

    [UnitTest]
    public void TileBytes_WithAttributeColumns_MatchesEveryBufferTheBuilderEmits()
    {
        SceneAttributeSchema[] attributes =
        [
            Schema("height", "SCALAR", "FLOAT64"),
            Schema("objectid", "SCALAR", "INT32"),
            Schema("label", "STRING", string.Empty),
            Schema("missing", "STRING", string.Empty)
        ];
        SceneFeature[] features =
        [
            WithLabel(Feature(SceneGeometryKind.Polygon, ringPoints: 6), new string('x', 4096)),
            WithLabel(Feature(SceneGeometryKind.Polygon, ringPoints: 4), "caf\u00e9")
        ];
        var extrusion = new MetadataV2ExtrusionInfo { HeightField = "height" };

        var glb = GeometryTileBuilder.BuildGlb(features, attributes, extrusion);

        SceneOutputProjection.TileBytes(features, new SceneTileLayout(extrusion, attributes, Symbology: null))
            .Should().Be(BufferViewBytes(glb));
    }

    [UnitTest]
    public void TileBytes_WithSymbology_MatchesEveryBufferTheBuilderEmits()
    {
        SceneFeature[] features = [Feature(SceneGeometryKind.Polygon, ringPoints: 6), Feature(SceneGeometryKind.Polygon, ringPoints: 4)];

        var glb = GeometryTileBuilder.BuildGlb(
            features, [], extrusion: null, perFeatureSymbology: [ResolvedSymbology.Default, ResolvedSymbology.Default]);

        SceneOutputProjection.TileBytes(features, new SceneTileLayout(Extrusion: null, [], new Symbology3D()))
            .Should().Be(BufferViewBytes(glb));
    }

    [UnitTest]
    public void VertexCount_ExtrudedRing_IsTwelvePerVertexLessTwelve()
    {
        SceneOutputProjection.VertexCount(
                Feature(SceneGeometryKind.Polygon, ringPoints: 5),
                new MetadataV2ExtrusionInfo { HeightField = "height" })
            .Should().Be((12 * 5) - 12);
    }

    private static SceneFeature Feature(SceneGeometryKind kind, int ringPoints)
    {
        var vertices = Enumerable.Range(0, ringPoints)
            .Select(i => new SceneVertex(
                -122.5 + (0.01 * Math.Cos(2 * Math.PI * i / ringPoints)),
                37.7 + (0.01 * Math.Sin(2 * Math.PI * i / ringPoints)),
                0))
            .ToList();
        vertices.Add(vertices[0]);
        return new SceneFeature
        {
            Id = ringPoints,
            Geometry = new SceneFeatureGeometry { Kind = kind, Vertices = vertices },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = 10 }
        };
    }

    private static SceneAttributeSchema Schema(string field, string type, string componentType)
        => new() { PropertyId = field, FieldName = field, SchemaType = type, SchemaComponentType = componentType };

    private static SceneFeature WithLabel(SceneFeature feature, string label)
        => feature with
        {
            Attributes = new Dictionary<string, object?>(feature.Attributes, StringComparer.Ordinal) { ["label"] = label }
        };

    private static long PositionAccessorCount(byte[] glb)
    {
        using var json = ReadJsonChunk(glb);
        return json.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt64();
    }

    private static long BufferViewBytes(byte[] glb)
    {
        using var json = ReadJsonChunk(glb);
        return json.RootElement.GetProperty("bufferViews").EnumerateArray()
            .Sum(static view => view.GetProperty("byteLength").GetInt64());
    }

    private static JsonDocument ReadJsonChunk(byte[] glb)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        return JsonDocument.Parse(Encoding.UTF8.GetString(glb.AsSpan(20, jsonLength)).TrimEnd('\0', ' '));
    }
}
