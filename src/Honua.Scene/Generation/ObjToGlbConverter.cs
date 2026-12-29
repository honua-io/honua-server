// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

public static class ObjToGlbConverter
{
    private const uint GlbMagic = 0x46546C67;
    private const uint GlbVersion = 2;
    private const uint JsonChunkType = 0x4E4F534A;
    private const uint BinChunkType = 0x004E4942;
    private const int MaxVertices = 500_000;
    private const int MaxFaces = 500_000;
    private const int MaxLines = 2_000_000;

    public static ObjGlbConversionResult Convert(
        byte[] objBytes,
        string? generatorTag = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(objBytes);
        if (objBytes.Length == 0)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: Wavefront OBJ payload is empty.");
        }

        var text = Encoding.UTF8.GetString(objBytes);
        var sourcePositions = new List<(float X, float Y, float Z)>();
        var sourceTexCoords = new List<(float U, float V)>();
        var sourceNormals = new List<(float X, float Y, float Z)>();
        var outPositions = new List<float>();
        var outNormals = new List<float>();
        var outTexCoords = new List<float>();
        var hasAnyTexCoord = false;
        var faceCount = 0;
        var parsedFaceCount = 0;
        var lineCount = 0;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++lineCount > MaxLines)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ exceeds the {MaxLines}-line limit.");
            }

            var trimmed = line.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed[0] == '#')
            {
                continue;
            }

            if (trimmed.StartsWith("v ", StringComparison.Ordinal) || trimmed.StartsWith("v\t", StringComparison.Ordinal))
            {
                ParseVec3(trimmed[1..], sourcePositions, "vertex position");
            }
            else if (trimmed.StartsWith("vt ", StringComparison.Ordinal) || trimmed.StartsWith("vt\t", StringComparison.Ordinal))
            {
                ParseVec2(trimmed[2..], sourceTexCoords);
            }
            else if (trimmed.StartsWith("vn ", StringComparison.Ordinal) || trimmed.StartsWith("vn\t", StringComparison.Ordinal))
            {
                ParseVec3(trimmed[2..], sourceNormals, "vertex normal");
            }
            else if (trimmed.StartsWith("f ", StringComparison.Ordinal) || trimmed.StartsWith("f\t", StringComparison.Ordinal))
            {
                var buffers = new ObjFaceBuffers(
                    (sourcePositions, sourceTexCoords, sourceNormals),
                    (outPositions, outNormals, outTexCoords));
                var state = new ObjFaceState(cancellationToken) { HasAnyTexCoord = hasAnyTexCoord, FaceCount = faceCount, ParsedFaceCount = parsedFaceCount };
                ParseFace(trimmed[1..], buffers, state);
                (hasAnyTexCoord, faceCount, parsedFaceCount) = (state.HasAnyTexCoord, state.FaceCount, state.ParsedFaceCount);
            }
        }

        var vertexCount = outPositions.Count / 3;
        if (vertexCount == 0 || faceCount == 0)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: Wavefront OBJ contains no renderable triangle faces.");
        }

        var bounds = ComputeBounds(outPositions);
        var glb = BuildGlbBytes(
            outPositions,
            outNormals,
            hasAnyTexCoord ? outTexCoords : null,
            bounds,
            generatorTag);

        return new ObjGlbConversionResult(glb, bounds, vertexCount, faceCount);
    }

    private static void ParseVec3(
        ReadOnlySpan<char> payload,
        List<(float X, float Y, float Z)> target,
        string label)
    {
        var tokens = payload.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3
            || !float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !float.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            || !float.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)
            || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: Invalid OBJ {label} entry.");
        }

        target.Add((x, y, z));
        EnsureWithinVertexLimit(target.Count, label == "vertex normal" ? "normal" : "vertex");
    }

    private static void EnsureWithinVertexLimit(int count, string kind)
    {
        if (count > MaxVertices)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ exceeds the {MaxVertices}-{kind} limit.");
        }
    }

    private static void ParseVec2(ReadOnlySpan<char> payload, List<(float U, float V)> target)
    {
        var tokens = payload.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2
            || !float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var u)
            || !float.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            || !float.IsFinite(u) || !float.IsFinite(v))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: Invalid OBJ texture coordinate entry.");
        }

        target.Add((u, 1.0f - v));
        EnsureWithinVertexLimit(target.Count, "texcoord");
    }

    private readonly record struct ObjFaceBuffers(
        (List<(float X, float Y, float Z)> Positions, List<(float U, float V)> TexCoords, List<(float X, float Y, float Z)> Normals) Source,
        (List<float> Positions, List<float> Normals, List<float> TexCoords) Output);

    private sealed class ObjFaceState(CancellationToken cancellationToken)
    {
        public bool HasAnyTexCoord { get; set; }
        public int FaceCount { get; set; }
        public int ParsedFaceCount { get; set; }
        public CancellationToken CancellationToken { get; } = cancellationToken;
    }

    private static void ParseFace(
        ReadOnlySpan<char> payload,
        ObjFaceBuffers buffers,
        ObjFaceState state)
    {
        var tokens = payload.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ face must reference at least 3 vertices.");
        }

        if (tokens.Length > MaxFaces + 2)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ exceeds the {MaxFaces}-triangle limit.");
        }

        var (corners, sawTexCoord) = ParseFaceCorners(tokens, buffers);
        if (sawTexCoord)
        {
            state.HasAnyTexCoord = true;
        }
        if (corners.Length > 3 && !IsConvexPolygon(corners, buffers.Source.Positions))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ face must be a convex polygon or be triangulated before upload.");
        }

        TriangulateFace(corners, buffers, state);
    }

    private static ((int Pos, int Tex, int Norm)[] Corners, bool SawTexCoord) ParseFaceCorners(
        string[] tokens,
        ObjFaceBuffers buffers)
    {
        var corners = new (int Pos, int Tex, int Norm)[tokens.Length];
        var sawTexCoord = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var parts = tokens[i].Split('/');
            var posIdx = ResolveObjIndex(parts[0], buffers.Source.Positions.Count, "position");
            var texIdx = parts.Length > 1 && parts[1].Length > 0
                ? ResolveObjIndex(parts[1], buffers.Source.TexCoords.Count, "texcoord")
                : -1;
            var normIdx = parts.Length > 2 && parts[2].Length > 0
                ? ResolveObjIndex(parts[2], buffers.Source.Normals.Count, "normal")
                : -1;
            corners[i] = (posIdx, texIdx, normIdx);
            if (texIdx >= 0)
            {
                sawTexCoord = true;
            }
        }

        return (corners, sawTexCoord);
    }

    private static void TriangulateFace(
        (int Pos, int Tex, int Norm)[] corners,
        ObjFaceBuffers buffers,
        ObjFaceState state)
    {
        for (var i = 1; i < corners.Length - 1; i++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (++state.ParsedFaceCount > MaxFaces)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ exceeds the {MaxFaces}-triangle limit.");
            }

            var c0 = corners[0];
            var c1 = corners[i];
            var c2 = corners[i + 1];

            var p0 = buffers.Source.Positions[c0.Pos];
            var p1 = buffers.Source.Positions[c1.Pos];
            var p2 = buffers.Source.Positions[c2.Pos];

            var faceNormal = ComputeFaceNormal(p0, p1, p2);
            if (faceNormal is null)
            {
                continue;
            }

            state.FaceCount++;
            EmitCorner(p0, c0.Norm >= 0 ? Normalize(buffers.Source.Normals[c0.Norm], faceNormal.Value) : faceNormal.Value,
                c0.Tex >= 0 ? buffers.Source.TexCoords[c0.Tex] : (0f, 0f), buffers.Output.Positions, buffers.Output.Normals, buffers.Output.TexCoords);
            EmitCorner(p1, c1.Norm >= 0 ? Normalize(buffers.Source.Normals[c1.Norm], faceNormal.Value) : faceNormal.Value,
                c1.Tex >= 0 ? buffers.Source.TexCoords[c1.Tex] : (0f, 0f), buffers.Output.Positions, buffers.Output.Normals, buffers.Output.TexCoords);
            EmitCorner(p2, c2.Norm >= 0 ? Normalize(buffers.Source.Normals[c2.Norm], faceNormal.Value) : faceNormal.Value,
                c2.Tex >= 0 ? buffers.Source.TexCoords[c2.Tex] : (0f, 0f), buffers.Output.Positions, buffers.Output.Normals, buffers.Output.TexCoords);
        }
    }

    private static bool IsConvexPolygon(
        (int Pos, int Tex, int Norm)[] corners,
        List<(float X, float Y, float Z)> positions)
    {
        var origin = positions[corners[0].Pos];
        (float X, float Y, float Z)? normal = null;
        for (var i = 1; i < corners.Length - 1 && normal is null; i++)
        {
            normal = ComputeFaceNormal(origin, positions[corners[i].Pos], positions[corners[i + 1].Pos]);
        }

        if (normal is not { } n)
        {
            return false;
        }

        var x = Math.Abs(n.X);
        var y = Math.Abs(n.Y);
        var z = Math.Abs(n.Z);
        var axis = x >= y && x >= z ? 0 : y >= z ? 1 : 2;
        var winding = 0;
        var totalTurn = 0.0;
        for (var i = 0; i < corners.Length; i++)
        {
            var previous = Project(i == 0 ? corners.Length - 1 : i - 1);
            var current = Project(i);
            var next = Project((i + 1) % corners.Length);
            var ux = current.U - previous.U;
            var uy = current.V - previous.V;
            var vx = next.U - current.U;
            var vy = next.V - current.V;
            var cross = ux * vy - uy * vx;
            var dot = ux * vx + uy * vy;
            if ((ux == 0 && uy == 0) || (cross == 0 && dot < 0))
            {
                return false;
            }

            if (cross == 0)
            {
                continue;
            }

            var turn = Math.Sign(cross);
            if (winding != 0 && winding != turn)
            {
                return false;
            }

            winding = turn;
            totalTurn += Math.Atan2(cross, dot);
        }

        // A self-crossing polygon can keep the same turn sign while winding more than once.
        return Math.Abs(Math.Abs(totalTurn) - Math.Tau) < 1e-6;

        (double U, double V) Project(int index)
        {
            var position = positions[corners[index].Pos];
            return axis switch
            {
                0 => (position.Y, position.Z),
                1 => (position.Z, position.X),
                _ => (position.X, position.Y),
            };
        }
    }

    private static int ResolveObjIndex(string raw, int count, string label)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: Invalid OBJ {label} index '{raw}'.");
        }

        var resolved = parsed > 0 ? parsed - 1 : count + parsed;
        if (resolved < 0 || resolved >= count)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: OBJ {label} index '{raw}' is out of range.");
        }

        return resolved;
    }

    private static (float X, float Y, float Z)? ComputeFaceNormal(
        (float X, float Y, float Z) a,
        (float X, float Y, float Z) b,
        (float X, float Y, float Z) c)
    {
        double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
        double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
        var nx = uy * vz - uz * vy;
        var ny = uz * vx - ux * vz;
        var nz = ux * vy - uy * vx;
        var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        if (!double.IsFinite(len) || len < 1e-12)
        {
            return null;
        }

        return ((float)(nx / len), (float)(ny / len), (float)(nz / len));
    }

    private static (float X, float Y, float Z) Normalize(
        (float X, float Y, float Z) vector,
        (float X, float Y, float Z) fallback)
    {
        var len = Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y + vector.Z * vector.Z);
        if (!double.IsFinite(len) || len < 1e-12)
        {
            return fallback;
        }

        return ((float)(vector.X / len), (float)(vector.Y / len), (float)(vector.Z / len));
    }

    private static void EmitCorner(
        (float X, float Y, float Z) pos,
        (float X, float Y, float Z) norm,
        (float U, float V) uv,
        List<float> outPositions,
        List<float> outNormals,
        List<float> outTexCoords)
    {
        outPositions.Add(pos.X);
        outPositions.Add(pos.Y);
        outPositions.Add(pos.Z);
        outNormals.Add(norm.X);
        outNormals.Add(norm.Y);
        outNormals.Add(norm.Z);
        outTexCoords.Add(uv.U);
        outTexCoords.Add(uv.V);
    }

    private static ModelLocalBounds ComputeBounds(List<float> positions)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (var i = 0; i < positions.Count; i += 3)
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

        return new ModelLocalBounds(minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static byte[] BuildGlbBytes(
        List<float> positions,
        List<float> normals,
        List<float>? texCoords,
        ModelLocalBounds bounds,
        string? generatorTag)
    {
        var vertexCount = positions.Count / 3;
        var posBytes = WriteFloats(positions);
        var normBytes = WriteFloats(normals);
        var uvBytes = texCoords is not null ? WriteFloats(texCoords) : null;

        var posOffset = 0;
        var normOffset = posBytes.Length;
        var uvOffset = normOffset + normBytes.Length;
        var totalBinUnpadded = uvOffset + (uvBytes?.Length ?? 0);
        var totalBinPadded = (totalBinUnpadded + 3) / 4 * 4;
        var binChunk = new byte[totalBinPadded];
        posBytes.CopyTo(binChunk, posOffset);
        normBytes.CopyTo(binChunk, normOffset);
        uvBytes?.CopyTo(binChunk, uvOffset);

        using var jsonStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(jsonStream))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("asset");
            writer.WriteString("version", "2.0");
            if (!string.IsNullOrWhiteSpace(generatorTag))
            {
                writer.WriteString("generator", generatorTag);
            }
            writer.WriteEndObject();

            writer.WriteNumber("scene", 0);
            writer.WriteStartArray("scenes");
            writer.WriteStartObject();
            writer.WriteStartArray("nodes");
            writer.WriteNumberValue(0);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("nodes");
            writer.WriteStartObject();
            writer.WriteNumber("mesh", 0);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("meshes");
            writer.WriteStartObject();
            writer.WriteStartArray("primitives");
            writer.WriteStartObject();
            writer.WriteStartObject("attributes");
            writer.WriteNumber("POSITION", 0);
            writer.WriteNumber("NORMAL", 1);
            if (uvBytes is not null)
            {
                writer.WriteNumber("TEXCOORD_0", 2);
            }
            writer.WriteEndObject();
            writer.WriteNumber("mode", 4);
            writer.WriteNumber("material", 0);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("materials");
            writer.WriteStartObject();
            writer.WriteString("name", "honua_obj_default");
            writer.WriteBoolean("doubleSided", true);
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
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("accessors");
            WriteAccessor(writer, 0, vertexCount, "VEC3", bounds);
            WriteAccessor(writer, 1, vertexCount, "VEC3", null);
            if (uvBytes is not null)
            {
                WriteAccessor(writer, 2, vertexCount, "VEC2", null);
            }
            writer.WriteEndArray();

            writer.WriteStartArray("bufferViews");
            WriteBufferView(writer, posOffset, posBytes.Length);
            WriteBufferView(writer, normOffset, normBytes.Length);
            if (uvBytes is not null)
            {
                WriteBufferView(writer, uvOffset, uvBytes.Length);
            }
            writer.WriteEndArray();

            writer.WriteStartArray("buffers");
            writer.WriteStartObject();
            writer.WriteNumber("byteLength", totalBinUnpadded);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        var rawJson = jsonStream.ToArray();
        var paddedJsonLength = (rawJson.Length + 3) / 4 * 4;
        var totalLength = 12 + 8 + paddedJsonLength + 8 + binChunk.Length;
        var glb = new byte[totalLength];

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLength);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)paddedJsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), JsonChunkType);
        glb.AsSpan(20, paddedJsonLength).Fill(0x20);
        rawJson.CopyTo(glb, 20);

        var binHeaderOffset = 20 + paddedJsonLength;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binHeaderOffset, 4), (uint)binChunk.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binHeaderOffset + 4, 4), BinChunkType);
        binChunk.CopyTo(glb, binHeaderOffset + 8);

        return glb;
    }

    private static void WriteAccessor(
        Utf8JsonWriter writer,
        int bufferView,
        int count,
        string type,
        ModelLocalBounds? bounds)
    {
        writer.WriteStartObject();
        writer.WriteNumber("bufferView", bufferView);
        writer.WriteNumber("componentType", 5126);
        writer.WriteNumber("count", count);
        writer.WriteString("type", type);
        if (bounds is { } b)
        {
            writer.WriteStartArray("min");
            writer.WriteNumberValue(b.MinX);
            writer.WriteNumberValue(b.MinY);
            writer.WriteNumberValue(b.MinZ);
            writer.WriteEndArray();
            writer.WriteStartArray("max");
            writer.WriteNumberValue(b.MaxX);
            writer.WriteNumberValue(b.MaxY);
            writer.WriteNumberValue(b.MaxZ);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteBufferView(Utf8JsonWriter writer, int offset, int length)
    {
        writer.WriteStartObject();
        writer.WriteNumber("buffer", 0);
        writer.WriteNumber("byteOffset", offset);
        writer.WriteNumber("byteLength", length);
        writer.WriteNumber("target", 34962);
        writer.WriteEndObject();
    }

    private static byte[] WriteFloats(List<float> values)
    {
        var bytes = new byte[values.Count * 4];
        for (var i = 0; i < values.Count; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        }
        return bytes;
    }
}

public readonly record struct ModelLocalBounds(
    double MinX,
    double MinY,
    double MinZ,
    double MaxX,
    double MaxY,
    double MaxZ);

public readonly record struct ObjGlbConversionResult(
    byte[] GlbBytes,
    ModelLocalBounds Bounds,
    int VertexCount,
    int TriangleCount);
