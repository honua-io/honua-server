// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.Generation;

public sealed class GeometryTileBuilderTriangulationTests
{
    [UnitTest]
    public void BuildGlb_ConcavePolygon_TriangulatesInsideShape()
    {
        var lShape = new[]
        {
            new SceneVertex(0.0, 0.0, 0.0),
            new SceneVertex(0.002, 0.0, 0.0),
            new SceneVertex(0.002, 0.001, 0.0),
            new SceneVertex(0.001, 0.001, 0.0),
            new SceneVertex(0.001, 0.002, 0.0),
            new SceneVertex(0.0, 0.002, 0.0),
            new SceneVertex(0.0, 0.0, 0.0),
        };
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = lShape }
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], [], extrusion: null);
        ReadPositionCount(glb).Should().Be(12);
    }

    [UnitTest]
    public void BuildGlb_PolygonWithHole_TriangulatesRingWithCourtyard()
    {
        var outer = new[]
        {
            new SceneVertex(0.0, 0.0, 0.0),
            new SceneVertex(0.010, 0.0, 0.0),
            new SceneVertex(0.010, 0.010, 0.0),
            new SceneVertex(0.0, 0.010, 0.0),
            new SceneVertex(0.0, 0.0, 0.0),
        };
        var hole = new[]
        {
            new SceneVertex(0.003, 0.003, 0.0),
            new SceneVertex(0.003, 0.007, 0.0),
            new SceneVertex(0.007, 0.007, 0.0),
            new SceneVertex(0.007, 0.003, 0.0),
            new SceneVertex(0.003, 0.003, 0.0),
        };
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = outer,
                InteriorRings = [hole],
                InteriorRingCount = 1
            }
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], [], extrusion: null);
        ReadPositionCount(glb).Should().Be(24);
    }

    private static int ReadPositionCount(byte[] glb)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(glb, 20, jsonLength));
        return doc.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32();
    }
}
