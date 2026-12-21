// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;

namespace Honua.Scene.UnitTests;

public sealed class SceneGlbAssetReaderWave4Tests
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    [UnitTest]
    public void Read_B3dmAliasedBinaryBatchTableExceedingPropertyLimit_ThrowsInvalidData()
    {
        var batchProperties = new StringBuilder();
        for (var i = 0; i < 257; i++)
        {
            if (i > 0)
            {
                batchProperties.Append(',');
            }

            batchProperties.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\",\"type\":\"SCALAR\"}}");
        }

        var b3dm = PackB3dm(
            featureJson: "{\"BATCH_LENGTH\":2}",
            batchJson: $"{{{batchProperties}}}",
            batchBinary: new byte[4],
            glb: BuildMinimalValidGlb());

        var act = () => SceneGlbAssetReader.Read(
            b3dm,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*maximum property count*");
    }

    [UnitTest]
    public void Read_B3dmAliasedBinaryBatchTableExceedingCellBudget_ThrowsInvalidData()
    {
        // 250,000 rows x 5 aliased properties = 1,250,000 cells > MaxStructuralCells (1,000,000).
        const int batchLength = 250_000;
        var batchProperties = new StringBuilder();
        for (var i = 0; i < 5; i++)
        {
            if (i > 0)
            {
                batchProperties.Append(',');
            }

            batchProperties.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\",\"type\":\"SCALAR\"}}");
        }

        var b3dm = PackB3dm(
            featureJson: string.Create(CultureInfo.InvariantCulture, $"{{\"BATCH_LENGTH\":{batchLength}}}"),
            batchJson: $"{{{batchProperties}}}",
            batchBinary: new byte[batchLength],
            glb: BuildMinimalValidGlb());

        var act = () => SceneGlbAssetReader.Read(
            b3dm,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*maximum attribute cell count*");
    }

    [UnitTest]
    public void Read_B3dmJsonArrayBatchTableExceedingStringByteBudget_ThrowsInvalidData()
    {
        // 256 rows x 10,000 chars x 2 bytes/char = 5,120,000 bytes > 4 MiB MaxStructuralStringBytes.
        const int batchLength = 256;
        var longValue = new string('a', 10_000);
        var values = new StringBuilder();
        for (var i = 0; i < batchLength; i++)
        {
            if (i > 0)
            {
                values.Append(',');
            }

            values.Append('"').Append(longValue).Append('"');
        }

        var b3dm = PackB3dm(
            featureJson: string.Create(CultureInfo.InvariantCulture, $"{{\"BATCH_LENGTH\":{batchLength}}}"),
            batchJson: $"{{\"label\":[{values}]}}",
            batchBinary: [],
            glb: BuildMinimalValidGlb());

        var act = () => SceneGlbAssetReader.Read(
            b3dm,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*string data exceeds maximum decoded byte budget*");
    }

    [UnitTest]
    public void Read_B3dmBatchTable_HonorsCancellationToken()
    {
        var b3dm = PackB3dm(
            featureJson: "{\"BATCH_LENGTH\":1}",
            batchJson: "{\"label\":[\"a\"]}",
            batchBinary: [],
            glb: BuildMinimalValidGlb());

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => SceneGlbAssetReader.Read(
            b3dm,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void Read_GlbWithZeroAreaTriangle_SkipsItAndKeepsTheRestOfTheMesh()
    {
        var bin = new byte[72];
        BuildUnitTrianglePositions().CopyTo(bin, 0);
        float[] collinear = [0f, 0f, 0f, 1f, 0f, 0f, 2f, 0f, 0f];
        for (var i = 0; i < collinear.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(36 + (i * 4), 4), collinear[i]);
        }

        var json = """
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 } }] }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 6, "type": "VEC3" }],
              "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 72 }],
              "buffers": [{ "byteLength": 72 }]
            }
            """;

        var meshes = SceneGlbAssetReader.Read(
            PackGlb(json, bin),
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        meshes.SelectMany(mesh => mesh.Triangles).Should().ContainSingle();
    }

    [UnitTest]
    public void Read_GlbRepeatedImageAcrossMaterialsAndSlots_DeduplicatesDecodedTexture()
    {
        var png = BuildValidPng(idatPayloadLength: 1024);
        const int materialCount = 20;
        var glb = BuildMultiMaterialSharedBufferViewTextureGlb(png, materialCount, aliasSecondImageToSameBufferView: true);

        var meshes = SceneGlbAssetReader.Read(
            glb,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        meshes.Should().HaveCount(materialCount);
        var firstResource = meshes[0].Textures["0"].Resource;
        firstResource.Bytes.Should().Equal(png);

        foreach (var mesh in meshes)
        {
            mesh.Textures.Should().HaveCount(5);
            foreach (var binding in mesh.Textures.Values)
            {
                binding.Resource.Should().BeSameAs(firstResource);
                binding.Resource.Bytes.Should().BeSameAs(firstResource.Bytes);
            }
        }
    }

    [UnitTest]
    public void Read_GlbCumulativeDistinctTexturesExceedingBudget_ThrowsInvalidData()
    {
        // Each texture is ~7 MiB (below the 8 MiB per-texture cap), so 5 distinct textures (~35 MiB)
        // exceed MaxTotalTextureBytes (32 MiB).
        const int perTexturePayloadBytes = 7 * 1024 * 1024;
        var pngTemplate = BuildValidPng(perTexturePayloadBytes);
        var glb = BuildDistinctRelativeUriTexturesGlb(textureCount: 5);
        var readCount = 0;

        var act = () => SceneGlbAssetReader.Read(
            glb,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ =>
            {
                readCount++;
                return (byte[])pngTemplate.Clone();
            },
            CancellationToken.None);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*Decoded textures exceed the serving byte budget*");
        readCount.Should().Be(5);
    }

    [UnitTest]
    public void Read_GlbPngValidation_HonorsCancellationToken()
    {
        var png = BuildValidPng(idatPayloadLength: 128 * 1024);
        var glb = BuildDistinctRelativeUriTexturesGlb(textureCount: 1);
        using var cts = new CancellationTokenSource();

        var act = () => SceneGlbAssetReader.Read(
            glb,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ =>
            {
                // Cancel right before PNG validation runs to prove ValidatePng checks the token.
                cts.Cancel();
                return png;
            },
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    private static byte[] BuildMinimalValidGlb()
    {
        var bin = BuildUnitTrianglePositions();
        var json = """
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 } }] }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
              "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 36 }],
              "buffers": [{ "byteLength": 36 }]
            }
            """;

        return PackGlb(json, bin);
    }

    private static byte[] BuildMultiMaterialSharedBufferViewTextureGlb(
        byte[] pngBytes,
        int materialCount,
        bool aliasSecondImageToSameBufferView)
    {
        var positions = BuildUnitTrianglePositions();
        var bin = new byte[positions.Length + pngBytes.Length];
        positions.CopyTo(bin, 0);
        pngBytes.CopyTo(bin, positions.Length);

        var primitives = new StringBuilder();
        var materials = new StringBuilder();
        for (var i = 0; i < materialCount; i++)
        {
            if (i > 0)
            {
                primitives.Append(',');
                materials.Append(',');
            }

            primitives.Append(CultureInfo.InvariantCulture, $"{{\"attributes\":{{\"POSITION\":0}},\"material\":{i}}}");
            var textureIndex = aliasSecondImageToSameBufferView && (i % 2 == 1) ? 1 : 0;
            materials.Append(CultureInfo.InvariantCulture, $$"""
                {
                  "pbrMetallicRoughness": {
                    "baseColorTexture": { "index": {{textureIndex}} },
                    "metallicRoughnessTexture": { "index": {{textureIndex}} }
                  },
                  "normalTexture": { "index": {{textureIndex}} },
                  "occlusionTexture": { "index": {{textureIndex}} },
                  "emissiveTexture": { "index": {{textureIndex}} }
                }
                """);
        }

        var imagesJson = aliasSecondImageToSameBufferView
            ? "[{\"bufferView\":1,\"mimeType\":\"image/png\"},{\"bufferView\":1,\"mimeType\":\"image/png\"}]"
            : "[{\"bufferView\":1,\"mimeType\":\"image/png\"}]";
        var texturesJson = aliasSecondImageToSameBufferView
            ? "[{\"source\":0},{\"source\":1}]"
            : "[{\"source\":0}]";

        var json = string.Create(CultureInfo.InvariantCulture, $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{{primitives}}] }],
              "materials": [{{materials}}],
              "textures": {{texturesJson}},
              "images": {{imagesJson}},
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                { "buffer": 0, "byteOffset": 36, "byteLength": {{pngBytes.Length}} }
              ],
              "buffers": [{ "byteLength": {{bin.Length}} }]
            }
            """);

        return PackGlb(json, bin);
    }

    private static byte[] BuildDistinctRelativeUriTexturesGlb(int textureCount)
    {
        var bin = BuildUnitTrianglePositions();
        var primitives = new StringBuilder();
        var materials = new StringBuilder();
        var textures = new StringBuilder();
        var images = new StringBuilder();

        for (var i = 0; i < textureCount; i++)
        {
            if (i > 0)
            {
                primitives.Append(',');
                materials.Append(',');
                textures.Append(',');
                images.Append(',');
            }

            primitives.Append(CultureInfo.InvariantCulture, $"{{\"attributes\":{{\"POSITION\":0}},\"material\":{i}}}");
            materials.Append(CultureInfo.InvariantCulture, $"{{\"pbrMetallicRoughness\":{{\"baseColorTexture\":{{\"index\":{i}}}}}}}");
            textures.Append(CultureInfo.InvariantCulture, $"{{\"source\":{i}}}");
            images.Append(CultureInfo.InvariantCulture, $"{{\"uri\":\"tex-{i}.png\"}}");
        }

        var json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{{primitives}}] }],
              "materials": [{{materials}}],
              "textures": [{{textures}}],
              "images": [{{images}}],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
              "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 36 }],
              "buffers": [{ "byteLength": 36 }]
            }
            """;

        return PackGlb(json, bin);
    }

    private static byte[] BuildUnitTrianglePositions()
    {
        var bin = new byte[36];
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(0, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(4, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(8, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(12, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(16, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(20, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(24, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(28, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(32, 4), 0f);
        return bin;
    }

    private static byte[] PackB3dm(string featureJson, string batchJson, byte[] batchBinary, byte[] glb)
    {
        var featureJsonBytes = PadToEight(Encoding.UTF8.GetBytes(featureJson), (byte)' ');
        var batchJsonBytes = PadToEight(Encoding.UTF8.GetBytes(batchJson), (byte)' ');
        var batchBinBytes = PadToEight(batchBinary, 0);
        var totalLength = 28 + featureJsonBytes.Length + batchJsonBytes.Length + batchBinBytes.Length + glb.Length;
        var result = new byte[totalLength];

        "b3dm"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)totalLength);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), (uint)featureJsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), (uint)batchJsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24, 4), (uint)batchBinBytes.Length);

        var offset = 28;
        featureJsonBytes.CopyTo(result, offset);
        offset += featureJsonBytes.Length;
        batchJsonBytes.CopyTo(result, offset);
        offset += batchJsonBytes.Length;
        batchBinBytes.CopyTo(result, offset);
        offset += batchBinBytes.Length;
        glb.CopyTo(result, offset);
        return result;
    }

    private static byte[] PadToEight(byte[] input, byte pad)
    {
        if (input.Length == 0)
        {
            return input;
        }

        var paddedLength = (input.Length + 7) / 8 * 8;
        if (paddedLength == input.Length)
        {
            return input;
        }

        var result = new byte[paddedLength];
        input.CopyTo(result, 0);
        result.AsSpan(input.Length).Fill(pad);
        return result;
    }

    private static byte[] PackGlb(string json, byte[] bin)
    {
        var rawJson = Encoding.UTF8.GetBytes(json);
        var paddedJsonLen = (rawJson.Length + 3) / 4 * 4;
        var paddedBinLen = (bin.Length + 3) / 4 * 4;
        var totalLen = 12 + 8 + paddedJsonLen + 8 + paddedBinLen;
        var glb = new byte[totalLen];

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)paddedJsonLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534A);
        glb.AsSpan(20, paddedJsonLen).Fill(0x20);
        rawJson.CopyTo(glb, 20);

        var binOff = 20 + paddedJsonLen;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff, 4), (uint)paddedBinLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff + 4, 4), 0x004E4942);
        bin.CopyTo(glb, binOff + 8);

        return glb;
    }

    private static byte[] BuildValidPng(int idatPayloadLength)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
        ihdr[8] = 8;
        ihdr[9] = 2;

        var idat = new byte[idatPayloadLength];
        idat[0] = 0x78;

        using var stream = new MemoryStream(8 + (12 + ihdr.Length) + (12 + idat.Length) + 12);
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        stream.Write(pngSignature);
        WritePngChunk(stream, "IHDR"u8, ihdr);
        WritePngChunk(stream, "IDAT"u8, idat);
        WritePngChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WritePngChunk(MemoryStream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, (uint)data.Length);
        stream.Write(lengthBytes);
        stream.Write(type);
        stream.Write(data);

        var crc = uint.MaxValue;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ~crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ value) & 0xFF];
        }

        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c >> 1) ^ ((c & 1) == 1 ? 0xedb88320u : 0);
            }

            table[i] = c;
        }

        return table;
    }
}
