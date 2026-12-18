// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalTiffAndPostOpenGuardTests : IDisposable
{
    private const int TagImageWidth = 256;
    private const int TagImageLength = 257;
    private const int TagBitsPerSample = 258;
    private const int TagSamplesPerPixel = 277;
    private const int TagRowsPerStrip = 278;
    private const int TagTileWidth = 322;
    private const int TagTileLength = 323;
    private const int TagImageDepth = 32997;
    private const int TagTileDepth = 32998;

    private const int TypeByte = 1;
    private const int TypeShort = 3;
    private const int TypeLong = 4;
    private const int TypeRational = 5;
    private const int TypeSLong = 9;

    private readonly record struct ClassicEntry(int Tag, int Type, uint Count, uint ValueOrOffset);

    private readonly string _scratch = Path.Join(
        Path.GetTempPath(),
        "honua-gdal-tiff-probe-guard-" + Guid.NewGuid().ToString("N"));

    public GdalTiffAndPostOpenGuardTests()
    {
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() => GdalCli.CleanupScratch(_scratch);

    private static GdalWorkerOptions Options() => new();

    // --- Fail-closed BitsPerSample -------------------------------------------

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(TypeLong)]
    [InlineData(TypeByte)]
    [InlineData(TypeSLong)]
    [InlineData(TypeRational)]
    public void TryAdmit_NonShortBitsPerSample_FailsClosedInsteadOfDefaultingTo8Bit(int bitsTagType)
    {
        // A 22000 x 22000, 2-band TIFF with BitsPerSample typed LONG=64 would be
        // admitted if BitsPerSample silently fell back to 8-bit (~968 MB < 4 GiB),
        // whereas 64-bit is ~7.7 GB (> 4 GiB). Non-SHORT BitsPerSample must fail closed.
        var crafted = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 22_000),
                new ClassicEntry(TagImageLength, TypeLong, 1, 22_000),
                new ClassicEntry(TagBitsPerSample, bitsTagType, 1, 64),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 2),
            ]);

        GdalRasterDimensionGuard.TryReadGeoTiffDimensions(crafted, out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(crafted, Options(), out var error).Should().BeFalse();
        error.Should().Contain("malformed");
    }

    [UnitTest]
    public void TryAdmit_Short64BitPerSampleOverDecodedByteCap_IsRejected()
    {
        var oversized = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 22_000),
                new ClassicEntry(TagImageLength, TypeLong, 1, 22_000),
                new ClassicEntry(TagBitsPerSample, TypeShort, 2, PackTwoShorts(64, 64)),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 2),
            ]);

        GdalRasterDimensionGuard.TryAdmit(oversized, Options(), out var error).Should().BeFalse();
        error.Should().Contain("MaxDecodedRasterBytes");
    }

    [UnitTest]
    public void TryAdmit_MalformedOrTruncatedBitsPerSample_FailsClosed()
    {
        var zeroCount = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagBitsPerSample, TypeShort, 0, 8),
            ]);
        var zeroValue = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagBitsPerSample, TypeShort, 2, PackTwoShorts(16, 0)),
            ]);
        var outOfBoundsOffset = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagBitsPerSample, TypeShort, 3, 9999),
            ]);
        // Out-of-line 3 SHORTs requires 6 bytes, but trailing payload only supplies 4 bytes.
        var truncatedArray = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagBitsPerSample, TypeShort, 3, 50),
            ],
            trailingBytes: [16, 0, 16, 0]);

        GdalRasterDimensionGuard.TryAdmit(zeroCount, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(zeroValue, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(outOfBoundsOffset, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(truncatedArray, Options(), out _).Should().BeFalse();
    }

    // --- Tile and strip block-size inspection --------------------------------

    [UnitTest]
    public void TryAdmit_OneByOneTiffWithHugeTileDimensions_RejectsBlockPixelBomb()
    {
        // A 1 x 1 image declaring a 65536 x 65536 tile forces libtiff to allocate a
        // full tile buffer (4.29 billion pixels) despite tiny image dimensions.
        var tileBomb = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 1),
                new ClassicEntry(TagImageLength, TypeLong, 1, 1),
                new ClassicEntry(TagBitsPerSample, TypeShort, 1, 8),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 1),
                new ClassicEntry(TagTileWidth, TypeLong, 1, 65_536),
                new ClassicEntry(TagTileLength, TypeLong, 1, 65_536),
            ]);

        GdalRasterDimensionGuard.TryReadGeoTiffDimensions(tileBomb, out var dims).Should().BeTrue();
        dims.BlockWidth.Should().Be(65_536);
        dims.BlockHeight.Should().Be(65_536);
        GdalRasterDimensionGuard.TryAdmit(tileBomb, Options(), out var error).Should().BeFalse();
        error.Should().Contain("block").And.Contain("MaxRasterPixels");
    }

    [UnitTest]
    public void TryAdmit_OneByOneTiffWithOversizedTileBytes_RejectsBlockByteCap()
    {
        var tileByteBomb = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 1),
                new ClassicEntry(TagImageLength, TypeLong, 1, 1),
                new ClassicEntry(TagBitsPerSample, TypeShort, 2, PackTwoShorts(64, 64)),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 2),
                new ClassicEntry(TagTileWidth, TypeLong, 1, 20_000),
                new ClassicEntry(TagTileLength, TypeLong, 1, 20_000),
            ]);

        GdalRasterDimensionGuard.TryAdmit(tileByteBomb, Options(), out var error).Should().BeFalse();
        error.Should().Contain("block").And.Contain("MaxDecodedRasterBytes");
    }

    [UnitTest]
    public void TryAdmit_HalfTiledOr3DDepthOrInvalidStripTags_FailClosed()
    {
        var onlyTileWidth = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagTileWidth, TypeLong, 1, 256),
            ]);
        var tileDepthBomb = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagTileWidth, TypeLong, 1, 256),
                new ClassicEntry(TagTileLength, TypeLong, 1, 256),
                new ClassicEntry(TagTileDepth, TypeLong, 1, 65_536),
            ]);
        var imageDepthBomb = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagImageDepth, TypeLong, 1, 4),
            ]);
        var zeroRowsPerStrip = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 64),
                new ClassicEntry(TagImageLength, TypeLong, 1, 64),
                new ClassicEntry(TagRowsPerStrip, TypeLong, 1, 0),
            ]);

        GdalRasterDimensionGuard.TryAdmit(onlyTileWidth, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(tileDepthBomb, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(imageDepthBomb, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(zeroRowsPerStrip, Options(), out _).Should().BeFalse();
    }

    [UnitTest]
    public void TryAdmit_ValidTiledAndMaxUIntRowsPerStripTiffs_AreAdmitted()
    {
        var validTiled = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 512),
                new ClassicEntry(TagImageLength, TypeLong, 1, 512),
                new ClassicEntry(TagBitsPerSample, TypeShort, 1, 16),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 1),
                new ClassicEntry(TagTileWidth, TypeShort, 1, 256),
                new ClassicEntry(TagTileLength, TypeShort, 1, 256),
            ]);
        // TIFF 6.0 default for single-strip images is RowsPerStrip = 0xFFFFFFFF.
        var validSingleStrip = BuildClassicTiff(
            [
                new ClassicEntry(TagImageWidth, TypeLong, 1, 512),
                new ClassicEntry(TagImageLength, TypeLong, 1, 512),
                new ClassicEntry(TagBitsPerSample, TypeShort, 1, 8),
                new ClassicEntry(TagSamplesPerPixel, TypeShort, 1, 3),
                new ClassicEntry(TagRowsPerStrip, TypeLong, 1, uint.MaxValue),
            ]);

        GdalRasterDimensionGuard.TryAdmit(validTiled, Options(), out var tiledError).Should().BeTrue(tiledError);
        GdalRasterDimensionGuard.TryAdmit(validSingleStrip, Options(), out var stripError).Should().BeTrue(stripError);
    }

    // --- Post-open gdalinfo -json guard --------------------------------------

    [UnitTest]
    public void InputProbe_ParseAndAdmitJson_RejectsDisallowedDriverOversizedCanvasAndOversizedBlock()
    {
        var options = Options();

        var wrongDriver = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"PDS","size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""",
            options);
        wrongDriver.IsAdmitted.Should().BeFalse();
        wrongDriver.Failure!.ErrorMessage.Should().Contain("PDS").And.Contain("allowlist");

        var oversizedCanvas = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[200000,16],"bands":[{"band":1,"type":"Byte","block":[256,256]}]}""",
            options);
        oversizedCanvas.IsAdmitted.Should().BeFalse();
        oversizedCanvas.Failure!.ErrorMessage.Should().Contain("MaxRasterWidth");

        var oversizedBlock = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[1,1],"bands":[{"band":1,"type":"Byte","block":[65536,65536]}]}""",
            options);
        oversizedBlock.IsAdmitted.Should().BeFalse();
        oversizedBlock.Failure!.ErrorMessage.Should().Contain("MaxRasterPixels");

        var unknownBandType = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"BogusType","block":[16,16]}]}""",
            options);
        unknownBandType.IsAdmitted.Should().BeFalse();

        var missingDriver = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""",
            options);
        missingDriver.IsAdmitted.Should().BeFalse();
    }

    [UnitTest]
    public async Task SurfaceExecutor_PostOpenProbeDetectsOversizedBlock_RejectsBeforeInvokingGdaldem()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                args.Should().ContainInOrder("-if", "GTiff", "-if", "PNG", "-if", "JPEG");
                args.Should().Contain("-json");
                return new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = """{"driverShortName":"GTiff","size":[1,1],"bands":[{"band":1,"type":"Byte","block":[65536,65536]}]}""",
                };
            }

            throw new InvalidOperationException("gdaldem must not run when post-open gdalinfo probe rejects the input");
        });

        var executor = new GdalSurfaceJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalSurfaceJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalSurfaceJobExecutor.SlopeProcessId,
            ("source", GdalCli.RasterBase64("crafted")));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxRasterPixels");
        runner.Invocations.Should().ContainSingle().Which.Tool.Should().Be("gdalinfo");
    }

    private static uint PackTwoShorts(ushort first, ushort second)
        => first | ((uint)second << 16);

    private static byte[] BuildClassicTiff(ClassicEntry[] entries, byte[]? trailingBytes = null)
    {
        var headerLength = 8 + 2 + (entries.Length * 12) + 4;
        var totalLength = headerLength + (trailingBytes?.Length ?? 0);
        var bytes = new byte[totalLength];
        bytes[0] = 0x49;
        bytes[1] = 0x49;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), (ushort)entries.Length);

        for (var i = 0; i < entries.Length; i++)
        {
            var offset = 10 + (i * 12);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), (ushort)entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 2, 2), (ushort)entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4, 4), entries[i].Count);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 8, 4), entries[i].ValueOrOffset);
        }

        if (trailingBytes is not null)
        {
            trailingBytes.CopyTo(bytes, headerLength);
        }

        return bytes;
    }
}
