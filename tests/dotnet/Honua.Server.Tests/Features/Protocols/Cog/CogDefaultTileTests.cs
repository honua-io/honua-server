// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogDefaultTileTests
{
    private const int Size = 16;

    // protects=a tile requested without render parameters keeps the pixels existing clients and caches
    // hold; fails_when=the default drawing of a stored tile changes; no_claim=compressed bytes, which follow the
    // runtime's codec.
    [UnitTheory]
    [InlineData("uint8/1/", CogTileOutputFormat.Png, "da38b20e0d556c8a")]
    [InlineData("uint8/1/17", CogTileOutputFormat.WebP, "135c38fe9736386d")]
    [InlineData("uint8/3/0", CogTileOutputFormat.Png, "1ba852e313fde140")]
    [InlineData("uint8/3/", CogTileOutputFormat.Jpeg, "4f735acac567e7f1")]
    [InlineData("uint16/1/0", CogTileOutputFormat.Png, "a1c828e2769d7d51")]
    [InlineData("uint16/3/", CogTileOutputFormat.Png, "047fba064c8e5253")]
    [InlineData("uint16/1/", CogTileOutputFormat.Jpeg, "fa68b8b518b5b7b1")]
    [InlineData("float32/1/-1", CogTileOutputFormat.Tiff, "0f89ca1f521c810f")]
    public void DecodeAndFormat_StoredTileWithoutRenderParameters_KeepsItsPixels(
        string source, CogTileOutputFormat format, string expected)
    {
        var (pixelType, bandCount, noData) = (source.Split('/')[0], source.Split('/')[1], source.Split('/')[2]);
        var bands = int.Parse(bandCount, CultureInfo.InvariantCulture);
        var bits = pixelType switch { "uint8" => 8, "uint16" => 16, _ => 32 };
        var metadata = new CogMetadata(
            Size, Size, bands, pixelType, 3857, "NONE", Size, Size, [],
            new RasterExtent { XMin = 0, YMin = 0, XMax = Size, YMax = Size, Srid = 3857 }, BitsPerSample: bits, NoData: noData.Length == 0 ? null : noData)
        {
            PhotometricInterpretation = bands == 3 ? 2 : 1,
        };
        var samples = Ramp(bits, bands);

        var tile = CogTileDecoder.DecodeAndFormat(
            new CogTileDecodeContext
            {
                RegistrationId = 1,
                Tile = new TileIndex(0, 0, 0),
                Format = RasterFormat.PNG,
                OutputFormat = format,
                Metadata = metadata,
                Overview = new CogOverviewLevel(0, Size, Size, 0, [0], [samples.Length]),
                MetadataSource = "memory",
            },
            samples,
            NullLogger.Instance);

        HashPixels(tile!.Value).Should().Be(expected);
    }

    private static byte[] Ramp(int bits, int bands)
    {
        var samples = new byte[Size * Size * bands * (bits / 8)];
        for (var i = 0; i < Size * Size * bands; i++)
        {
            switch (bits)
            {
                case 8:
                    samples[i] = (byte)(i * 7);
                    break;
                case 16:
                    BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(i * 2), (ushort)(i * 53));
                    break;
                default:
                    BinaryPrimitives.WriteSingleLittleEndian(samples.AsSpan(i * 4), (i * 0.5f) - 1);
                    break;
            }
        }

        return samples;
    }

    private static string HashPixels(RasterResult tile)
    {
        if (tile.ContentType == "image/tiff")
        {
            return Hash(tile.Data);
        }

        using var bitmap = SKBitmap.Decode(tile.Data, new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        return Hash(bitmap.GetPixelSpan());
    }

    private static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content))[..16];
}
