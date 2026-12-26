// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.Triangulate.Polygon;

namespace Honua.Core.Features.Scene.Generation;

public static class GeometryTileBuilder
{
    private const int GlbHeaderLength = 12;
    private const int ChunkHeaderLength = 8;
    private const uint GlbMagic = 0x46546C67; // "glTF"
    private const uint GlbVersion = 2;

    internal const int VertexColorBytes = 4 * sizeof(ushort);

    private const int MaxExactFloatFeatureCount = 1 << 24;
    private const uint JsonChunkType = 0x4E4F534A; // "JSON"
    private const uint BinChunkType = 0x004E4942; // "BIN\0"

    public static byte[] BuildGlb(
        IReadOnlyList<SceneFeature> features,
        IReadOnlyList<SceneAttributeSchema> metadataAttributes,
        MetadataV2ExtrusionInfo? extrusion,
        string? generatorTag = null,
        IList<string>? warnings = null,
        IReadOnlyList<ResolvedSymbology>? perFeatureSymbology = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(metadataAttributes);

        if (features.Count == 0)
        {
            throw new ArgumentException("At least one feature is required to build a tile.", nameof(features));
        }

        if (features.Count > MaxExactFloatFeatureCount)
        {
            // The per-vertex feature id is carried through a float32 buffer (the
            // _FEATURE_ID_0 accessor and the COLOR_0 baking lookup). Past 2^24
            // distinct integer ids alias, so refuse to emit a corrupt tile and
            // require the caller to split the feature set instead.
            throw new ArgumentException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "A single tile cannot carry more than {0} features; split the feature set across tiles.",
                    MaxExactFloatFeatureCount),
                nameof(features));
        }

        if (perFeatureSymbology is not null && perFeatureSymbology.Count != features.Count)
        {
            throw new ArgumentException(
                "perFeatureSymbology must have exactly one entry per feature.",
                nameof(perFeatureSymbology));
        }

        var kind = features[0].Geometry.Kind;
        for (var i = 1; i < features.Count; i++)
        {
            if (features[i].Geometry.Kind != kind)
            {
                throw new ArgumentException(
                    "All features in a tile must share the same geometry kind.",
                    nameof(features));
            }
        }

        // 1. Build geometry buffers (positions + per-vertex feature ids).
        // Positions are accumulated in double-precision ECEF meters so the RTC
        // centroid (computed below) can be subtracted BEFORE the float cast; a
        // direct float cast of absolute ECEF would already have lost ~1 m before
        // any recentering could help.
        var positions = new List<double>(features.Count * 8);
        var featureIds = new List<float>(features.Count * 8);
        var primitiveMode = kind switch
        {
            SceneGeometryKind.Point => 0, // POINTS
            SceneGeometryKind.LineString => 1, // LINES
            SceneGeometryKind.Polygon => 4, // TRIANGLES
            _ => throw new InvalidOperationException(
                $"Unsupported scene geometry kind '{kind}'.")
        };

        for (var i = 0; i < features.Count; i++)
        {
            AppendFeature(features[i], (float)i, kind, extrusion, positions, featureIds);
        }

        var vertexCount = positions.Count / 3;
        if (vertexCount == 0)
        {
            throw new InvalidOperationException(
                $"No renderable vertices produced for tile: all {features.Count} feature(s) of kind " +
                $"'{kind}' are degenerate (e.g. LineString with <2 vertices, empty Point, or Polygon ring " +
                "with <3 distinct vertices). Callers should drop such tiles before BuildGlb rather than " +
                "routing a vertex-less feature set into it.");
        }

        // 1b. Recenter positions about the tile's ECEF centroid (RTC). Vertex
        // positions are absolute ECEF meters (magnitude ~6.3e6 near the
        // surface); a float32 has ~24 bits of mantissa, so storing absolute
        // ECEF quantizes every vertex to ~0.5-1 m. Subtract a per-tile centroid
        // (accumulated in double precision in AppendVertex) BEFORE the float
        // cast and emit the centroid as the glTF node `translation`, so the
        // float positions stay small-magnitude and retain sub-centimeter
        // precision. This mirrors the PNTS path's RTC_CENTER (PntsTileWriter).
        // The centroid is the arithmetic mean of the double-precision vertex
        // positions, so it is deterministic for identical input.
        var translation = ComputeCentroid(positions, vertexCount);
        var positionFloats = RecenterToFloat(positions, translation);

        // 2. Build the per-feature property table buffers.
        var propertyTable = SceneMetadataTable.Build(features, metadataAttributes, warnings);

        // 2b. Bake per-vertex colors from the resolved symbology (if any). The
        // color for vertex v is the resolved color of the feature that owns v;
        // featureIds already carries that ownership in vertex order, so the
        // color buffer stays in lockstep with positions deterministically.
        byte[]? colorBytes = null;
        if (perFeatureSymbology is not null)
        {
            var featureColors = Array.ConvertAll([.. perFeatureSymbology], EncodeVertexColor);
            colorBytes = new byte[checked(vertexCount * VertexColorBytes)];
            for (var v = 0; v < vertexCount; v++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(colorBytes.AsSpan(v * VertexColorBytes), featureColors[(int)featureIds[v]]);
            }
        }

        // 3. Lay out the binary buffer: positions, feature ids, optional vertex
        // colors, then each property column.
        var positionBytes = FloatsToByteArray(positionFloats);
        var featureIdBytes = AsByteSpan(featureIds);

        var bufferViews = new List<BufferViewDescriptor>(3 + propertyTable.Columns.Count);

        // Pre-size the binary buffer to the exact payload total plus per-append
        // alignment slack, so the backing array is allocated once instead of
        // repeatedly doubling onto the LOH. Output bytes are unchanged (the
        // alignment math below is unaffected); this only reserves capacity.
        var estimatedCapacity = checked(positionBytes.Length + featureIdBytes.Length + (colorBytes?.Length ?? 0));
        foreach (var column in propertyTable.Columns)
        {
            estimatedCapacity = checked(estimatedCapacity + column.Bytes.Length + (column.StringOffsetBytes?.Length ?? 0));
        }

        // Reserve worst-case alignment padding: positions/feature-ids/colors are
        // 4-aligned and each property column (plus its optional string-offset
        // view) can pad up to its component alignment; budget a fixed-8 pad per
        // appended view to stay an upper bound regardless of alignment.
        estimatedCapacity = checked(estimatedCapacity + (8 * (3 + (propertyTable.Columns.Count * 2))));
        var binaryWriter = new BinaryBufferBuilder(estimatedCapacity);

        var positionView = binaryWriter.Append(positionBytes);
        bufferViews.Add(new BufferViewDescriptor(positionView, BufferViewTarget.ArrayBuffer));

        var featureIdView = binaryWriter.Append(featureIdBytes);
        bufferViews.Add(new BufferViewDescriptor(featureIdView, BufferViewTarget.ArrayBuffer));

        var colorViewIndex = -1;
        if (colorBytes is not null)
        {
            var colorView = binaryWriter.Append(colorBytes);
            colorViewIndex = bufferViews.Count;
            bufferViews.Add(new BufferViewDescriptor(colorView, BufferViewTarget.ArrayBuffer));
        }

        var propertyViewIndices = new int[propertyTable.Columns.Count];
        for (var i = 0; i < propertyTable.Columns.Count; i++)
        {
            var column = propertyTable.Columns[i];
            var view = binaryWriter.Append(column.Bytes, column.ByteAlignment);
            propertyViewIndices[i] = bufferViews.Count;
            bufferViews.Add(new BufferViewDescriptor(view, BufferViewTarget.None));

            if (column.StringOffsetBytes is { } offsetBytes)
            {
                var offsetView = binaryWriter.Append(offsetBytes);
                column.StringOffsetBufferView = bufferViews.Count;
                bufferViews.Add(new BufferViewDescriptor(offsetView, BufferViewTarget.None));
            }
        }

        var binaryPayload = binaryWriter.GetPayloadWithPadding();

        // 4. Compose JSON document.
        var jsonBytes = BuildJsonChunk(
            primitiveMode,
            vertexCount,
            positionFloats,
            translation,
            bufferViews,
            positionViewIndex: 0,
            featureIdViewIndex: 1,
            colorViewIndex,
            featureCount: features.Count,
            propertyTable,
            propertyViewIndices,
            binaryPayload.Length,
            generatorTag);

        var paddedJson = PadJsonToFourBytes(jsonBytes);

        // 5. Assemble GLB.
        var totalLength = checked(GlbHeaderLength
            + ChunkHeaderLength + paddedJson.Length
            + ChunkHeaderLength + binaryPayload.Length);

        var glb = new byte[totalLength];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLength);

        var offset = GlbHeaderLength;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)paddedJson.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), JsonChunkType);
        offset += ChunkHeaderLength;
        paddedJson.CopyTo(glb.AsSpan(offset, paddedJson.Length));
        offset += paddedJson.Length;

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)binaryPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), BinChunkType);
        offset += ChunkHeaderLength;
        binaryPayload.CopyTo(glb.AsSpan(offset, binaryPayload.Length));

        return glb;
    }

    // glTF vertex colors are linear, while symbology is authored in sRGB. Eight bits per linear channel
    // would merge the dark tones, so each channel takes sixteen: red lowest, then green, blue and alpha.
    private static ulong EncodeVertexColor(ResolvedSymbology symbology)
    {
        return LinearChannel(symbology.Color.Red)
            | (LinearChannel(symbology.Color.Green) << 16)
            | (LinearChannel(symbology.Color.Blue) << 32)
            | (Channel(symbology.Opacity) << 48);

        static ulong LinearChannel(byte encoded) => Channel(SrgbTransfer.ToLinear(encoded / 255.0));
        static ulong Channel(double value) => (ulong)Math.Round(Math.Clamp(value, 0.0, 1.0) * ushort.MaxValue);
    }

    private static void AppendFeature(
        SceneFeature feature,
        float featureIndex,
        SceneGeometryKind kind,
        MetadataV2ExtrusionInfo? extrusion,
        List<double> positions,
        List<float> featureIds)
    {
        var vertices = feature.Geometry.Vertices;
        switch (kind)
        {
            case SceneGeometryKind.Point:
                for (var i = 0; i < vertices.Count; i++)
                {
                    AppendVertex(vertices[i], heightOverride: null, positions, featureIds, featureIndex);
                }
                break;

            case SceneGeometryKind.LineString:
                if (feature.Geometry.Parts is { Count: > 0 } lineParts)
                {
                    foreach (var part in lineParts)
                    {
                        for (var i = 0; i < part.Count - 1; i++)
                        {
                            AppendVertex(part[i], heightOverride: null, positions, featureIds, featureIndex);
                            AppendVertex(part[i + 1], heightOverride: null, positions, featureIds, featureIndex);
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < vertices.Count - 1; i++)
                    {
                        AppendVertex(vertices[i], heightOverride: null, positions, featureIds, featureIndex);
                        AppendVertex(vertices[i + 1], heightOverride: null, positions, featureIds, featureIndex);
                    }
                }
                break;

            case SceneGeometryKind.Polygon:
                if (feature.Geometry.Parts is { Count: > 0 } polygonParts)
                {
                    foreach (var ring in polygonParts)
                    {
                        AppendPolygonRingTriangles(feature, ring, interiorRings: null, featureIndex, extrusion, positions, featureIds);
                    }
                }
                else
                {
                    AppendPolygonRingTriangles(feature, vertices, feature.Geometry.InteriorRings, featureIndex, extrusion, positions, featureIds);
                }
                break;
        }
    }

    private static void AppendVertex(
        SceneVertex vertex,
        double? heightOverride,
        List<double> positions,
        List<float> featureIds,
        float featureIndex)
    {
        var height = heightOverride ?? vertex.Height ?? 0.0;
        var (xEcef, yEcef, zEcef) = EcefCoordinateTransform.ToEcef(vertex.Longitude, vertex.Latitude, height);
        // glTF 2.0 defines +Y as up, +Z as forward, and +X as right, whereas
        // 3D Tiles 1.1 / WGS-84 ECEF is Z-up. Emit glTF Y-up coordinates
        // (X_gltf, Y_gltf, Z_gltf) = (X_ecef, Z_ecef, -Y_ecef) so standard
        // glTF 2.0 / 3D Tiles Y-up-to-Z-up transforms place vertices and the
        // node RTC translation at the exact ECEF coordinates.
        var (xGltf, yGltf, zGltf) = EcefCoordinateTransform.ToGltfYUp(xEcef, yEcef, zEcef);
        positions.Add(xGltf);
        positions.Add(yGltf);
        positions.Add(zGltf);
        featureIds.Add(featureIndex);
    }

    private static readonly GeometryFactory TriangulationGeometryFactory = new();

    private static void AppendPolygonRingTriangles(
        SceneFeature feature,
        IReadOnlyList<SceneVertex> ring,
        IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings,
        float featureIndex,
        MetadataV2ExtrusionInfo? extrusion,
        List<double> positions,
        List<float> featureIds)
    {
        var ringCount = TrimClosingDuplicateCount(ring);
        if (ringCount < 3)
        {
            return;
        }

        var shell = BuildLinearRing(ring, ringCount);
        var holes = BuildHoleRings(interiorRings);
        var triangleVertices = TriangulatePolygon(shell, holes, ring, ringCount, interiorRings);
        if (triangleVertices.Count == 0)
        {
            return;
        }

        var hasExtrusion = extrusion is not null;
        var topHeight = hasExtrusion
            ? SceneExtrusionResolver.ResolveTopHeightMeters(feature, extrusion!)
            : 0.0;

        if (!hasExtrusion)
        {
            foreach (var (a, b, c) in triangleVertices)
            {
                AppendVertex(a, heightOverride: null, positions, featureIds, featureIndex);
                AppendVertex(b, heightOverride: null, positions, featureIds, featureIndex);
                AppendVertex(c, heightOverride: null, positions, featureIds, featureIndex);
            }
            return;
        }

        var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(feature, extrusion!);
        var topZ = baseHeight + topHeight;

        foreach (var (a, b, c) in triangleVertices)
        {
            AppendVertex(a, topZ, positions, featureIds, featureIndex);
            AppendVertex(b, topZ, positions, featureIds, featureIndex);
            AppendVertex(c, topZ, positions, featureIds, featureIndex);
        }

        if (topHeight == 0)
        {
            return;
        }

        foreach (var (a, b, c) in triangleVertices)
        {
            AppendVertex(a, baseHeight, positions, featureIds, featureIndex);
            AppendVertex(c, baseHeight, positions, featureIds, featureIndex);
            AppendVertex(b, baseHeight, positions, featureIds, featureIndex);
        }

        AppendWallRing(ring, ringCount, baseHeight, topZ, reverseWinding: false, positions, featureIds, featureIndex);
        if (interiorRings is { Count: > 0 })
        {
            foreach (var hole in interiorRings)
            {
                var holeCount = TrimClosingDuplicateCount(hole);
                if (holeCount >= 3)
                {
                    AppendWallRing(hole, holeCount, baseHeight, topZ, reverseWinding: true, positions, featureIds, featureIndex);
                }
            }
        }
    }

    private static int TrimClosingDuplicateCount(IReadOnlyList<SceneVertex> ring)
    {
        var count = ring.Count;
        if (count >= 3 && SceneVertexCoordinates.IsRingClosingDuplicate(ring[0], ring[count - 1]))
        {
            count--;
        }

        return count;
    }

    private static LinearRing? BuildLinearRing(IReadOnlyList<SceneVertex> ring, int count)
    {
        if (count < 3)
        {
            return null;
        }

        var coords = new Coordinate[count + 1];
        for (var i = 0; i < count; i++)
        {
            coords[i] = new CoordinateZ(ring[i].Longitude, ring[i].Latitude, ring[i].Height ?? 0.0);
        }

        coords[count] = coords[0].Copy();
        try
        {
            return TriangulationGeometryFactory.CreateLinearRing(coords);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static LinearRing[] BuildHoleRings(IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings)
    {
        if (interiorRings is not { Count: > 0 })
        {
            return [];
        }

        var holes = new List<LinearRing>(interiorRings.Count);
        foreach (var hole in interiorRings)
        {
            var holeCount = TrimClosingDuplicateCount(hole);
            if (BuildLinearRing(hole, holeCount) is { } linearRing)
            {
                holes.Add(linearRing);
            }
        }

        return holes.ToArray();
    }

    private static List<(SceneVertex A, SceneVertex B, SceneVertex C)> TriangulatePolygon(
        LinearRing? shell,
        LinearRing[] holes,
        IReadOnlyList<SceneVertex> fallbackRing,
        int fallbackCount,
        IReadOnlyList<IReadOnlyList<SceneVertex>>? interiorRings)
    {
        var result = new List<(SceneVertex A, SceneVertex B, SceneVertex C)>();
        if (shell is not null)
        {
            try
            {
                var polygon = TriangulationGeometryFactory.CreatePolygon(shell, holes);
                var triangles = PolygonTriangulator.Triangulate(polygon);
                for (var i = 0; i < triangles.NumGeometries; i++)
                {
                    if (triangles.GetGeometryN(i) is Polygon tri && tri.ExteriorRing.Coordinates is { Length: >= 4 } c)
                    {
                        result.Add((ToSceneVertex(c[0]), ToSceneVertex(c[1]), ToSceneVertex(c[2])));
                    }
                }

                if (result.Count > 0)
                {
                    return result;
                }
            }
            catch (Exception ex) when (ex is TopologyException or ArgumentException)
            {
                // Fall back to simple fan triangulation only when no holes exist and NTS rejects the ring.
            }
        }

        if (interiorRings is null || interiorRings.Count == 0)
        {
            for (var i = 1; i < fallbackCount - 1; i++)
            {
                result.Add((fallbackRing[0], fallbackRing[i], fallbackRing[i + 1]));
            }
        }

        return result;
    }

    private static SceneVertex ToSceneVertex(Coordinate coordinate)
        => new(coordinate.X, coordinate.Y, double.IsNaN(coordinate.Z) ? null : coordinate.Z);

    private static void AppendWallRing(
        IReadOnlyList<SceneVertex> ring,
        int ringCount,
        double baseHeight,
        double topZ,
        bool reverseWinding,
        List<double> positions,
        List<float> featureIds,
        float featureIndex)
    {
        for (var i = 0; i < ringCount; i++)
        {
            var current = reverseWinding ? ring[(i + 1) % ringCount] : ring[i];
            var next = reverseWinding ? ring[i] : ring[(i + 1) % ringCount];
            AppendVertex(current, baseHeight, positions, featureIds, featureIndex);
            AppendVertex(next, baseHeight, positions, featureIds, featureIndex);
            AppendVertex(next, topZ, positions, featureIds, featureIndex);

            AppendVertex(current, baseHeight, positions, featureIds, featureIndex);
            AppendVertex(next, topZ, positions, featureIds, featureIndex);
            AppendVertex(current, topZ, positions, featureIds, featureIndex);
        }
    }

    private static byte[] AsByteSpan(List<float> values)
    {
        var bytes = new byte[checked(values.Count * sizeof(float))];
        for (var i = 0; i < values.Count; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        }
        return bytes;
    }

    private static byte[] FloatsToByteArray(float[] values)
    {
        var bytes = new byte[checked(values.Length * sizeof(float))];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        }
        return bytes;
    }

    private static double[] ComputeCentroid(List<double> positions, int vertexCount)
    {
        double cx = 0, cy = 0, cz = 0;
        for (var i = 0; i < positions.Count; i += 3)
        {
            cx += positions[i];
            cy += positions[i + 1];
            cz += positions[i + 2];
        }
        return new[] { cx / vertexCount, cy / vertexCount, cz / vertexCount };
    }

    private static float[] RecenterToFloat(List<double> positions, double[] translation)
    {
        var result = new float[positions.Count];
        for (var i = 0; i < positions.Count; i += 3)
        {
            result[i] = (float)(positions[i] - translation[0]);
            result[i + 1] = (float)(positions[i + 1] - translation[1]);
            result[i + 2] = (float)(positions[i + 2] - translation[2]);
        }
        return result;
    }

    private static byte[] PadJsonToFourBytes(byte[] json)
    {
        var padding = (4 - (json.Length & 3)) & 3;
        if (padding == 0)
        {
            return json;
        }
        var padded = new byte[json.Length + padding];
        json.CopyTo(padded, 0);
        for (var i = 0; i < padding; i++)
        {
            padded[json.Length + i] = 0x20;
        }
        return padded;
    }

    private static byte[] BuildJsonChunk(
        int primitiveMode,
        int vertexCount,
        float[] positions,
        double[] translation,
        List<BufferViewDescriptor> bufferViews,
        int positionViewIndex,
        int featureIdViewIndex,
        int colorViewIndex,
        int featureCount,
        SceneMetadataTable propertyTable,
        int[] propertyViewIndices,
        int totalBinaryLength,
        string? generatorTag)
    {
        var hasVertexColors = colorViewIndex >= 0;
        var (minX, minY, minZ, maxX, maxY, maxZ) = ComputePositionBounds(positions);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false, SkipValidation = true }))
        {
            writer.WriteStartObject();

            writer.WritePropertyName("asset");
            writer.WriteStartObject();
            writer.WriteString("version", "2.0");
            writer.WriteStartObject("extras");
            writer.WriteString("honuaUpAxis", "Y");
            writer.WriteEndObject();
            if (!string.IsNullOrEmpty(generatorTag))
            {
                writer.WriteString("generator", generatorTag);
            }
            writer.WriteEndObject();

            writer.WriteStartArray("extensionsUsed");
            writer.WriteStringValue("EXT_mesh_features");
            writer.WriteStringValue("EXT_structural_metadata");
            writer.WriteEndArray();

            writer.WriteStartArray("scenes");
            writer.WriteStartObject();
            writer.WriteStartArray("nodes");
            writer.WriteNumberValue(0);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteNumber("scene", 0);

            writer.WriteStartArray("nodes");
            writer.WriteStartObject();
            writer.WriteNumber("mesh", 0);
            // RTC translation: the absolute ECEF centroid subtracted from every
            // vertex above. Emitting it as the node translation lets the client
            // reconstruct absolute ECEF (translation + position) while the stored
            // float positions stay small-magnitude and precise. This replaces the
            // former bare {"mesh":0} node (which left absolute ECEF in float32).
            writer.WriteStartArray("translation");
            writer.WriteNumberValue(translation[0]);
            writer.WriteNumberValue(translation[1]);
            writer.WriteNumberValue(translation[2]);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("meshes");
            writer.WriteStartObject();
            writer.WriteStartArray("primitives");
            writer.WriteStartObject();

            writer.WriteStartObject("attributes");
            writer.WriteNumber("POSITION", 0);
            writer.WriteNumber("_FEATURE_ID_0", 1);
            if (hasVertexColors)
            {
                // Accessor 2 holds the baked normalized RGBA vertex colors.
                writer.WriteNumber("COLOR_0", 2);
            }
            writer.WriteEndObject();

            writer.WriteNumber("mode", primitiveMode);
            // Reference the doubleSided default material so triangle-mode
            // primitives are not culled by glTF's CCW-front-face rule when
            // source rings ship with CW winding. The material has no
            // visual effect on POINTS/LINES modes; emitting it
            // unconditionally keeps the GLB self-consistent across kinds.
            writer.WriteNumber("material", 0);

            writer.WriteStartObject("extensions");
            writer.WriteStartObject("EXT_mesh_features");
            writer.WriteStartArray("featureIds");
            writer.WriteStartObject();
            writer.WriteNumber("featureCount", featureCount);
            writer.WriteNumber("attribute", 0);
            writer.WriteNumber("propertyTable", 0);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("accessors");
            writer.WriteStartObject();
            writer.WriteNumber("bufferView", positionViewIndex);
            writer.WriteNumber("componentType", 5126);
            writer.WriteNumber("count", vertexCount);
            writer.WriteString("type", "VEC3");
            writer.WriteStartArray("min");
            writer.WriteNumberValue(minX);
            writer.WriteNumberValue(minY);
            writer.WriteNumberValue(minZ);
            writer.WriteEndArray();
            writer.WriteStartArray("max");
            writer.WriteNumberValue(maxX);
            writer.WriteNumberValue(maxY);
            writer.WriteNumberValue(maxZ);
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteNumber("bufferView", featureIdViewIndex);
            writer.WriteNumber("componentType", 5126);
            writer.WriteNumber("count", vertexCount);
            writer.WriteString("type", "SCALAR");
            writer.WriteEndObject();

            if (hasVertexColors)
            {
                // COLOR_0 accessor: normalized unsigned-short linear RGBA, which
                // glTF readers expand to [0,1] floats.
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", colorViewIndex);
                writer.WriteNumber("componentType", 5123); // UNSIGNED_SHORT
                writer.WriteBoolean("normalized", true);
                writer.WriteNumber("count", vertexCount);
                writer.WriteString("type", "VEC4");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            // Default double-sided material — referenced by `material: 0`
            // on every primitive. glTF 2.0 §3.6.4 says doubleSided=false is
            // the default; without an override, viewers cull triangles that
            // face away from the camera. Source PostGIS polygon rings can
            // be CW or CCW, so a double-sided material keeps both faces visible.
            writer.WriteStartArray("materials");
            writer.WriteStartObject();
            writer.WriteString("name", "honua_default");
            writer.WriteBoolean("doubleSided", true);
            if (hasVertexColors)
            {
                // Per-vertex COLOR_0 multiplies against baseColorFactor in the
                // glTF PBR model. A neutral white, fully-rough, non-metal base
                // lets the baked symbology color pass through unaltered while
                // staying a valid metallic-roughness material. alphaMode BLEND
                // honors the per-vertex alpha channel (resolved opacity).
                writer.WriteStartObject("pbrMetallicRoughness");
                writer.WriteStartArray("baseColorFactor");
                writer.WriteNumberValue(1.0);
                writer.WriteNumberValue(1.0);
                writer.WriteNumberValue(1.0);
                writer.WriteNumberValue(1.0);
                writer.WriteEndArray();
                writer.WriteNumber("metallicFactor", 0.0);
                writer.WriteNumber("roughnessFactor", 1.0);
                writer.WriteEndObject();
                writer.WriteString("alphaMode", "BLEND");
            }
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("bufferViews");
            foreach (var view in bufferViews)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", view.ByteOffset);
                writer.WriteNumber("byteLength", view.ByteLength);
                if (view.Target != BufferViewTarget.None)
                {
                    writer.WriteNumber("target", (int)view.Target);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("buffers");
            writer.WriteStartObject();
            writer.WriteNumber("byteLength", totalBinaryLength);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartObject("extensions");
            writer.WriteStartObject("EXT_structural_metadata");
            WriteSchema(writer, propertyTable);

            writer.WriteStartArray("propertyTables");
            writer.WriteStartObject();
            writer.WriteString("class", SceneMetadataTable.SchemaClassName);
            writer.WriteNumber("count", featureCount);
            writer.WriteStartObject("properties");
            for (var i = 0; i < propertyTable.Columns.Count; i++)
            {
                var column = propertyTable.Columns[i];
                writer.WriteStartObject(column.PropertyId);
                writer.WriteNumber("values", propertyViewIndices[i]);
                if (column.StringOffsetBufferView is { } offsetView)
                {
                    writer.WriteNumber("stringOffsets", offsetView);
                    writer.WriteString("stringOffsetType", "UINT32");
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static (double, double, double, double, double, double) ComputePositionBounds(float[] positions)
    {
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var maxZ = double.NegativeInfinity;

        for (var i = 0; i < positions.Length; i += 3)
        {
            var x = positions[i];
            var y = positions[i + 1];
            var z = positions[i + 2];
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }
        return (minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static void WriteSchema(Utf8JsonWriter writer, SceneMetadataTable table)
    {
        writer.WriteStartObject("schema");
        writer.WriteString("id", "honua_scene_schema");
        writer.WriteStartObject("classes");
        writer.WriteStartObject(SceneMetadataTable.SchemaClassName);
        writer.WriteString("name", SceneMetadataTable.SchemaClassName);
        writer.WriteStartObject("properties");
        foreach (var column in table.Columns)
        {
            writer.WriteStartObject(column.PropertyId);
            writer.WriteString("type", column.SchemaType);
            if (!string.IsNullOrEmpty(column.SchemaComponentType))
            {
                writer.WriteString("componentType", column.SchemaComponentType);
            }
            if (column.NoDataJson is { } noData)
            {
                writer.WritePropertyName("noData");
                writer.WriteRawValue(noData);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private enum BufferViewTarget
    {
        None = 0,
        ArrayBuffer = 34962
    }

    private readonly record struct BufferViewDescriptor(BufferRange Range, BufferViewTarget Target)
    {
        public int ByteOffset => Range.ByteOffset;
        public int ByteLength => Range.ByteLength;
    }

    private readonly record struct BufferRange(int ByteOffset, int ByteLength);

    private sealed class BinaryBufferBuilder
    {
        // Single pre-sized backing array. Each Append copies its payload exactly
        // once (the prior List<byte>-backed implementation copied every payload
        // three times: AsByteSpan -> AddRange -> ToArray). The estimated
        // capacity passed by BuildGlb is an upper bound that includes worst-case
        // alignment slack, so _buffer never reallocates; GetPayloadWithPadding
        // returns the exact-length slice (zero-trailing-pad included).
        private readonly byte[] _buffer;
        private int _length;

        public BinaryBufferBuilder(int capacity)
        {
            // capacity is a guaranteed upper bound from BuildGlb. Allocate once.
            _buffer = new byte[capacity > 0 ? capacity : 0];
        }

        public BufferRange Append(byte[] payload, int alignment = 4)
        {
            // glTF 2.0 requires bufferView byteOffset to be aligned to the
            // accessor's component size (4 bytes for FLOAT/UINT32).
            // EXT_structural_metadata extends this for property-table values,
            // requiring alignment equal to the component byte length (8 for
            // INT64/UINT64/FLOAT64). Pad with zeros to keep alignment deterministic.
            var mask = alignment - 1;
            var pad = (alignment - (_length & mask)) & mask;
            // _buffer is zero-initialized so advancing past the pad bytes leaves
            // them at 0 without an explicit write.
            _length += pad;
            var offset = _length;
            payload.CopyTo(_buffer.AsSpan(_length));
            _length += payload.Length;
            return new BufferRange(offset, payload.Length);
        }

        public byte[] GetPayloadWithPadding()
        {
            var pad = (4 - (_length & 3)) & 3;
            _length += pad;
            // One final copy to the exact tile length. This is unavoidable: the
            // GLB assembler needs a byte[] of the precise padded length to splice
            // into the BIN chunk, and the backing array is an upper-bound size.
            if (_length == _buffer.Length)
            {
                return _buffer;
            }
            return _buffer.AsSpan(0, _length).ToArray();
        }
    }
}

public sealed record SceneAttributeSchema
{
    public required string PropertyId { get; init; }

    public required string FieldName { get; init; }

    public required string SchemaType { get; init; }

    public string SchemaComponentType { get; init; } = string.Empty;

    public Symbology3DOperandKind OperandKind
        => SchemaType == SceneMetadataColumn.StringSchemaType ? Symbology3DOperandKind.Text : Symbology3DOperandKind.Number;

    public static IReadOnlyDictionary<string, Symbology3DOperandKind> OperandKinds(IReadOnlyList<SceneAttributeSchema>? schemas)
    {
        var kinds = new Dictionary<string, Symbology3DOperandKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var schema in schemas ?? [])
        {
            kinds.TryAdd(schema.FieldName, schema.OperandKind);
        }

        return kinds;
    }
}

internal sealed class SceneMetadataTable
{
    internal const string SchemaClassName = "honua_feature_class";

    internal IReadOnlyList<SceneMetadataColumn> Columns { get; }

    private SceneMetadataTable(IReadOnlyList<SceneMetadataColumn> columns)
    {
        Columns = columns;
    }

    internal static SceneMetadataTable Build(
        IReadOnlyList<SceneFeature> features,
        IReadOnlyList<SceneAttributeSchema> attributes,
        IList<string>? warnings = null)
    {
        var columns = new List<SceneMetadataColumn>(attributes.Count);
        foreach (var attribute in attributes)
        {
            columns.Add(SceneMetadataColumn.Build(attribute, features, warnings));
        }
        return new SceneMetadataTable(columns);
    }
}

internal sealed class SceneMetadataColumn
{
    internal const string StringSchemaType = "STRING";

    public required string PropertyId { get; init; }
    public required string SchemaType { get; init; }
    public required string SchemaComponentType { get; init; }
    public required byte[] Bytes { get; init; }
    public byte[]? StringOffsetBytes { get; init; }
    public int? StringOffsetBufferView { get; set; }

    public int ByteAlignment { get; init; } = 4;

    public string? NoDataJson { get; init; }

    public static SceneMetadataColumn Build(
        SceneAttributeSchema schema,
        IReadOnlyList<SceneFeature> features,
        IList<string>? warnings = null)
    {
        return schema.SchemaType switch
        {
            "SCALAR" when schema.SchemaComponentType == "FLOAT32" => BuildScalarColumn(schema, ReadColumn(schema, features, ToFloat)),
            "SCALAR" when schema.SchemaComponentType == "FLOAT64" => BuildScalarColumn(schema, ReadColumn(schema, features, ToDouble)),
            "SCALAR" when schema.SchemaComponentType == "INT32" => BuildScalarInt32(schema, features, warnings),
            "SCALAR" when schema.SchemaComponentType == "INT64" => BuildScalarInt64(schema, features, warnings),
            StringSchemaType => BuildString(schema, features),
            _ => throw new InvalidOperationException(
                $"Unsupported attribute schema {schema.SchemaType}/{schema.SchemaComponentType}")
        };
    }

    private static SceneMetadataColumn BuildScalarInt32(
        SceneAttributeSchema schema,
        IReadOnlyList<SceneFeature> features,
        IList<string>? warnings)
    {
        var clamped = 0;
        var column = BuildScalarColumn(schema, ReadColumn(schema, features, value => ToInt32(value, ref clamped)));
        if (clamped > 0 && warnings is not null)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Attribute '{0}' clamped {1} value(s) to INT32 range; widen the schema mapping if exact values are required.",
                schema.FieldName,
                clamped));
        }
        return column;
    }

    private static SceneMetadataColumn BuildScalarInt64(
        SceneAttributeSchema schema,
        IReadOnlyList<SceneFeature> features,
        IList<string>? warnings)
    {
        var coerced = 0;
        var column = BuildScalarColumn(schema, ReadColumn(schema, features, value => ToInt64(value, ref coerced)));
        if (coerced > 0 && warnings is not null)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Attribute '{0}' coerced {1} non-integral value(s) to INT64; check the source layer for unexpected types.",
                schema.FieldName,
                coerced));
        }
        return column;
    }

    private static T?[] ReadColumn<T>(
        SceneAttributeSchema schema,
        IReadOnlyList<SceneFeature> features,
        Func<object?, T?> convert)
        where T : struct
    {
        var values = new T?[features.Count];
        for (var i = 0; i < features.Count; i++)
        {
            features[i].Attributes.TryGetValue(schema.FieldName, out var value);
            values[i] = convert(value);
        }
        return values;
    }

    // A property table has a cell for every feature, so a missing value is written as a number that no
    // feature has, and the schema declares that number as noData.
    private static SceneMetadataColumn BuildScalarColumn<T>(SceneAttributeSchema schema, T?[] values)
        where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        T? noData = Array.Exists(values, static value => value is null) ? FindUnusedValue(values) : null;
        var cells = Array.ConvertAll(values, value => value ?? noData.GetValueOrDefault());
        return new SceneMetadataColumn
        {
            PropertyId = schema.PropertyId,
            SchemaType = schema.SchemaType,
            SchemaComponentType = schema.SchemaComponentType,
            Bytes = MemoryMarshal.AsBytes(cells.AsSpan()).ToArray(),
            ByteAlignment = Unsafe.SizeOf<T>(),
            NoDataJson = noData is { } missing ? FormatNoData(missing) : null
        };
    }

    private static T FindUnusedValue<T>(T?[] values)
        where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        var used = values.OfType<T>().ToHashSet();
        var divisor = T.One;
        while (used.Contains(T.MinValue / divisor))
        {
            divisor++;
        }
        return T.MinValue / divisor;
    }

    // JSON numbers are read as doubles, so a FLOAT32 value needs its widened digits to match the stored cell.
    private static string FormatNoData<T>(T value)
        where T : unmanaged, INumber<T>
        => value is float single
            ? ((double)single).ToString(CultureInfo.InvariantCulture)
            : value.ToString(null, CultureInfo.InvariantCulture);

    private static SceneMetadataColumn BuildString(SceneAttributeSchema schema, IReadOnlyList<SceneFeature> features)
    {
        // Two-pass build: encode each value once into a reusable per-feature byte
        // buffer to compute offsets/total length, then allocate the values array
        // exactly once and write each segment into its slice. This avoids the
        // List<byte> grow-by-doubling churn AND the final ToArray copy the prior
        // AddRange+ToArray approach paid, mirroring the single-allocation pattern
        // BuildGlb already uses for its binary buffers. Output bytes are identical.
        var encoded = new byte[features.Count][];
        var offsets = new uint[features.Count + 1];
        offsets[0] = 0;
        var total = 0;
        for (var i = 0; i < features.Count; i++)
        {
            features[i].Attributes.TryGetValue(schema.FieldName, out var raw);
            // Format with the invariant culture so byte output is locale-stable
            // (the class-level byte-identical guarantee). For plain strings this
            // is a no-op; for an IFormattable (numeric/date/decimal value routed
            // to a STRING column) it pins invariant formatting instead of the
            // thread culture's (e.g. "1234.5" not "1234,5").
            encoded[i] = Encoding.UTF8.GetBytes(FormatStringValue(raw));
            total = checked(total + encoded[i].Length);
            offsets[i + 1] = (uint)total;
        }

        // glTF 2.0 requires bufferView.byteLength >= 1, so a column whose
        // values are all null/empty would otherwise emit an invalid zero-byte
        // values view. Pad with a single 0x00 byte; every offset stays at 0
        // and every string therefore decodes as empty (length = next - prev).
        byte[] values;
        if (total == 0)
        {
            values = new byte[] { 0 };
        }
        else
        {
            values = new byte[total];
            var written = 0;
            for (var i = 0; i < encoded.Length; i++)
            {
                var segment = encoded[i];
                Buffer.BlockCopy(segment, 0, values, written, segment.Length);
                written += segment.Length;
            }
        }

        var offsetBytes = new byte[checked(offsets.Length * 4)];
        for (var i = 0; i < offsets.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(offsetBytes.AsSpan(i * 4, 4), offsets[i]);
        }

        return new SceneMetadataColumn
        {
            PropertyId = schema.PropertyId,
            SchemaType = StringSchemaType,
            SchemaComponentType = string.Empty,
            Bytes = values,
            StringOffsetBytes = offsetBytes
        };
    }

    internal static string FormatStringValue(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static float? ToFloat(object? value) => value switch
    {
        float f => f,
        string s => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        _ => (float?)ToDouble(value)
    };

    private static double? ToDouble(object? value) => value switch
    {
        float f => f,
        double d => d,
        int i => i,
        long l => l,
        short s => s,
        decimal m => (double)m,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static int? ToInt32(object? value, ref int clampedCount)
    {
        switch (value)
        {
            case null: return null;
            case int i: return i;
            case long l:
                if (l < int.MinValue || l > int.MaxValue)
                {
                    clampedCount++;
                    return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
                }
                return (int)l;
            case short s: return s;
            case float f:
                return ClampFiniteFloatingToInt32(f, ref clampedCount);
            case double d:
                return ClampFiniteFloatingToInt32(d, ref clampedCount);
            case decimal m:
                return ClampDecimalToInt32(m, ref clampedCount);
            case string s:
                return ParseStringToInt32(s, ref clampedCount);
            default: return null;
        }
    }

    private static int? ParseStringToInt32(string s, ref int clampedCount)
    {
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
        {
            return v;
        }
        // Postgres scene feature source reads JSONB attributes through
        // `attributes ->> @field` which always returns TEXT. A native
        // bigint or numeric value lands here as the text "2147483648" or
        // "9999999999.5" — the documented INT32 clamping warning has to
        // fire, otherwise out-of-range numeric strings silently flatten to
        // 0 with no operator signal.
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            if (l < int.MinValue || l > int.MaxValue)
            {
                clampedCount++;
                return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            }
            return (int)l;
        }
        if (decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec))
        {
            return ClampDecimalToInt32(dec, ref clampedCount);
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl))
        {
            return ClampFiniteFloatingToInt32(dbl, ref clampedCount);
        }
        return null;
    }

    private static long? ToInt64(object? value, ref int coercedCount)
    {
        switch (value)
        {
            case null: return null;
            case long l: return l;
            case int i: return i;
            case short s: return s;
            case byte b: return b;
            case sbyte sb: return sb;
            case ushort us: return us;
            case uint ui: return ui;
            case ulong ul:
                if (ul > long.MaxValue)
                {
                    coercedCount++;
                    return long.MaxValue;
                }
                return (long)ul;
            case float f:
                return CoerceFiniteFloatingToInt64(f, ref coercedCount);
            case double d:
                return CoerceFiniteFloatingToInt64(d, ref coercedCount);
            case decimal m:
                return CoerceDecimalToInt64(m, ref coercedCount);
            case string s:
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
                coercedCount++;
                return null;
            default:
                coercedCount++;
                return null;
        }
    }

    private static int ClampFiniteFloatingToInt32(double value, ref int clampedCount)
    {
        // NaN and ±Infinity have no defensible Int32 representation; treat as
        // "outside INT32 range" so the documented clamping warning fires
        // rather than letting the implementation-defined cast surface
        // garbage.
        if (!double.IsFinite(value))
        {
            clampedCount++;
            return 0;
        }
        if (value <= int.MinValue)
        {
            clampedCount++;
            return int.MinValue;
        }
        if (value >= (double)int.MaxValue + 1.0)
        {
            clampedCount++;
            return int.MaxValue;
        }
        return (int)value;
    }

    private static int ClampDecimalToInt32(decimal value, ref int clampedCount)
    {
        // (int)decimal cast is checked in C# and throws OverflowException for
        // out-of-range values, which would crash generation rather than
        // surface as the documented non-fatal warning. Clamp explicitly
        // before the cast.
        if (value < int.MinValue)
        {
            clampedCount++;
            return int.MinValue;
        }
        if (value > int.MaxValue)
        {
            clampedCount++;
            return int.MaxValue;
        }
        return (int)value;
    }

    private static long CoerceFiniteFloatingToInt64(double value, ref int coercedCount)
    {
        // Non-finite (NaN / ±Infinity) is non-integral by definition; emit
        // the documented coercion warning and return zero so the buffer is
        // deterministic.
        if (!double.IsFinite(value))
        {
            coercedCount++;
            return 0L;
        }
        // (double)long.MinValue is exactly -2^63 (representable). The cast
        // (long)(-2^63) is well-defined and equals long.MinValue, so values
        // strictly less than it must clamp.
        if (value < long.MinValue)
        {
            coercedCount++;
            return long.MinValue;
        }
        // (double)long.MaxValue rounds UP to 2^63 because (2^63 - 1) is not
        // representable as a finite double; values >= 2^63 are NOT valid
        // longs and the cast is implementation-defined, so clamp them.
        if (value >= (double)long.MaxValue)
        {
            coercedCount++;
            return long.MaxValue;
        }
        // In-range fractional values are still non-integral per the doc
        // contract — truncating 12.5 to 12 silently would lose the warning
        // that callers rely on to catch unexpected source types.
        //
        // Intentional exact comparison: Math.Truncate is a bit-exact operation with
        // no intervening arithmetic, so this reliably detects "value has a fractional
        // part" with no floating-point rounding risk. An epsilon comparison would be
        // wrong here — it would silently treat small fractional values (e.g. 1e-7) as
        // integral and drop the coercion warning above.
        var truncated = Math.Truncate(value);
        if (!truncated.Equals(value))
        {
            coercedCount++;
        }
        return (long)truncated;
    }

    private static long CoerceDecimalToInt64(decimal value, ref int coercedCount)
    {
        // (long)decimal cast is checked in C# and throws OverflowException
        // outside [Int64.MinValue, Int64.MaxValue]. Clamp explicitly so a
        // non-integral source value produces the documented warning instead
        // of a 503-equivalent crash.
        if (value < long.MinValue)
        {
            coercedCount++;
            return long.MinValue;
        }
        if (value > long.MaxValue)
        {
            coercedCount++;
            return long.MaxValue;
        }
        var truncated = decimal.Truncate(value);
        if (truncated != value)
        {
            coercedCount++;
        }
        return (long)truncated;
    }
}
