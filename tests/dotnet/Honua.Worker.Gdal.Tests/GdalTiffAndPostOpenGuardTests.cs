// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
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

    private sealed record ClassicEntry
    {
        public required int Tag { get; init; }
        public required int Type { get; init; }
        public uint Count { get; init; } = 1;
        public required uint ValueOrOffset { get; init; }
    }

    private readonly string _scratch = Path.Join(
        Path.GetTempPath(),
        "honua-gdal-tiff-probe-guard-" + Guid.NewGuid().ToString("N"));

    public GdalTiffAndPostOpenGuardTests()
    {
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() => GdalCli.CleanupScratch(_scratch);

    private static GdalWorkerOptions Options() => new();

    private static ClassicEntry Entry(int tag, int type, uint valueOrOffset)
        => new() { Tag = tag, Type = type, ValueOrOffset = valueOrOffset };

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(TypeLong)]
    [InlineData(TypeByte)]
    [InlineData(TypeSLong)]
    [InlineData(TypeRational)]
    public void TryAdmit_NonShortBitsPerSample_FailsClosedInsteadOfDefaultingTo8Bit(int bitsTagType)
    {
        var crafted = BuildClassicTiff(
            [
                Entry(TagImageWidth, TypeLong, 22_000),
                Entry(TagImageLength, TypeLong, 22_000),
                Entry(TagBitsPerSample, bitsTagType, 64),
                Entry(TagSamplesPerPixel, TypeShort, 2),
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
                Entry(TagImageWidth, TypeLong, 22_000),
                Entry(TagImageLength, TypeLong, 22_000),
                new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 2, ValueOrOffset = PackTwoShorts(64, 64) },
                Entry(TagSamplesPerPixel, TypeShort, 2),
            ]);

        GdalRasterDimensionGuard.TryAdmit(oversized, Options(), out var error).Should().BeFalse();
        error.Should().Contain("MaxDecodedRasterBytes");
    }

    [UnitTest]
    public void TryAdmit_MalformedOrTruncatedBitsPerSample_FailsClosed()
    {
        var zeroCount = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 0, ValueOrOffset = 8 }]);
        var zeroValue = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 2, ValueOrOffset = PackTwoShorts(16, 0) }]);
        var outOfBoundsOffset = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 3, ValueOrOffset = 9999 }]);
        var truncatedArray = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 3, ValueOrOffset = 50 }],
            trailingBytes: [16, 0, 16, 0]);

        GdalRasterDimensionGuard.TryAdmit(zeroCount, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(zeroValue, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(outOfBoundsOffset, Options(), out _).Should().BeFalse();
        GdalRasterDimensionGuard.TryAdmit(truncatedArray, Options(), out _).Should().BeFalse();
    }

    [UnitTest]
    public void TryAdmit_OneByOneTiffWithHugeTileDimensions_RejectsBlockPixelBomb()
    {
        var tileBomb = BuildClassicTiff(
            [
                Entry(TagImageWidth, TypeLong, 1),
                Entry(TagImageLength, TypeLong, 1),
                Entry(TagBitsPerSample, TypeShort, 8),
                Entry(TagSamplesPerPixel, TypeShort, 1),
                Entry(TagTileWidth, TypeLong, 65_536),
                Entry(TagTileLength, TypeLong, 65_536),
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
                Entry(TagImageWidth, TypeLong, 1),
                Entry(TagImageLength, TypeLong, 1),
                new ClassicEntry { Tag = TagBitsPerSample, Type = TypeShort, Count = 2, ValueOrOffset = PackTwoShorts(64, 64) },
                Entry(TagSamplesPerPixel, TypeShort, 2),
                Entry(TagTileWidth, TypeLong, 20_000),
                Entry(TagTileLength, TypeLong, 20_000),
            ]);

        GdalRasterDimensionGuard.TryAdmit(tileByteBomb, Options(), out var error).Should().BeFalse();
        error.Should().Contain("block").And.Contain("MaxDecodedRasterBytes");
    }

    [UnitTest]
    public void TryAdmit_HalfTiledOr3DDepthOrInvalidStripTags_FailClosed()
    {
        var onlyTileWidth = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), Entry(TagTileWidth, TypeLong, 256)]);
        var tileDepthBomb = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), Entry(TagTileWidth, TypeLong, 256), Entry(TagTileLength, TypeLong, 256), Entry(TagTileDepth, TypeLong, 65_536)]);
        var imageDepthBomb = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), Entry(TagImageDepth, TypeLong, 4)]);
        var zeroRowsPerStrip = BuildClassicTiff(
            [Entry(TagImageWidth, TypeLong, 64), Entry(TagImageLength, TypeLong, 64), Entry(TagRowsPerStrip, TypeLong, 0)]);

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
                Entry(TagImageWidth, TypeLong, 512),
                Entry(TagImageLength, TypeLong, 512),
                Entry(TagBitsPerSample, TypeShort, 16),
                Entry(TagSamplesPerPixel, TypeShort, 1),
                Entry(TagTileWidth, TypeShort, 256),
                Entry(TagTileLength, TypeShort, 256),
            ]);
        var validSingleStrip = BuildClassicTiff(
            [
                Entry(TagImageWidth, TypeLong, 512),
                Entry(TagImageLength, TypeLong, 512),
                Entry(TagBitsPerSample, TypeShort, 8),
                Entry(TagSamplesPerPixel, TypeShort, 3),
                Entry(TagRowsPerStrip, TypeLong, uint.MaxValue),
            ]);

        GdalRasterDimensionGuard.TryAdmit(validTiled, Options(), out var tiledError).Should().BeTrue(tiledError);
        GdalRasterDimensionGuard.TryAdmit(validSingleStrip, Options(), out var stripError).Should().BeTrue(stripError);
    }

    [UnitTest]
    public void InputProbe_ParseAndAdmitJson_RejectsDisallowedDriverOversizedCanvasAndOversizedBlock()
    {
        var options = Options();

        var wrongDriver = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"PDS","size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""", options);
        wrongDriver.IsAdmitted.Should().BeFalse();
        wrongDriver.Failure!.ErrorMessage.Should().Contain("PDS").And.Contain("allowlist");

        var oversizedCanvas = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[200000,16],"bands":[{"band":1,"type":"Byte","block":[256,256]}]}""", options);
        oversizedCanvas.IsAdmitted.Should().BeFalse();
        oversizedCanvas.Failure!.ErrorMessage.Should().Contain("MaxRasterWidth");

        var oversizedBlock = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[1,1],"bands":[{"band":1,"type":"Byte","block":[65536,65536]}]}""", options);
        oversizedBlock.IsAdmitted.Should().BeFalse();
        oversizedBlock.Failure!.ErrorMessage.Should().Contain("MaxRasterPixels");

        var unknownBandType = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"BogusType","block":[16,16]}]}""", options);
        unknownBandType.IsAdmitted.Should().BeFalse();

        var missingDriver = GdalRasterInputProbe.ParseAndAdmitJson(
            """{"size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""", options);
        missingDriver.IsAdmitted.Should().BeFalse();
    }

    [UnitTest]
    public async Task InputProbe_InvalidAllowlistConfiguration_ReturnsGenericErrorWithoutLeakingExceptionText()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("internal-secret-detail-must-not-leak"));
        var options = new GdalWorkerOptions { AllowedRasterInputFormats = [] };

        var probe = await GdalRasterInputProbe.VerifyAsync(
            new RasterInputProbeRequest
            {
                Runner = runner,
                InputPath = Path.Join(_scratch, "input.tif"),
                Workspace = _scratch,
                Options = options,
                ErrorPrefix = "Invalid raster inputs",
            },
            default);

        probe.IsAdmitted.Should().BeFalse();
        probe.Failure!.ErrorMessage.Should().Contain("driver allowlist configuration is invalid");
        probe.Failure.ErrorMessage.Should().NotContain("AllowedRasterInputFormats");
        probe.Failure.ErrorMessage.Should().NotContain("internal-secret-detail-must-not-leak");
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
        var job = GdalJobFactory.Job(GdalSurfaceJobExecutor.SlopeProcessId, ("source", GdalCli.RasterBase64("crafted")));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxRasterPixels");
        runner.Invocations.Should().ContainSingle().Which.Tool.Should().Be("gdalinfo");
    }

    [UnitTest]
    public async Task SpectralIndexExecutor_RemoteOversizedRaster_ProbesBeforeStagingAndNeverRunsGdalTranslate()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                args.Should().Contain("/vsis3/imagery/nir.tif");
                return new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = """{"driverShortName":"GTiff","size":[200000,16],"bands":[{"band":1,"type":"UInt16","block":[256,256]}]}""",
                };
            }

            throw new InvalidOperationException($"{tool} must not run when remote post-open probe rejects the input");
        });

        var executor = new GdalRasterSpectralIndexJobExecutor(
            runner, GdalJobFactory.Options(_scratch), NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalRasterSpectralIndexJobExecutor.HandledProcessId,
            ("index", "NDVI"),
            ("red", GdalCli.RasterBase64("red")));
        ((Dictionary<string, string>)job.Spec.Parameters)[GdalWorkerParameterKeys.StepRasterSourcePrefix + "nir"] =
            RasterSourceJson.Serialize(CreateRemoteCogDescriptor("nir.tif"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxRasterWidth");
        runner.Invocations.Should().ContainSingle().Which.Tool.Should().Be("gdalinfo");
    }

    private static ObjectStoreCogRasterSourceDescriptor CreateRemoteCogDescriptor(string objectKey)
        => new()
        {
            Provider = CloudStorageProvider.AwsS3,
            StoreReference = "imagery",
            ObjectKey = objectKey,
            DeclaredDimensions = new RasterSourceDimensions(16, 16, 1, 16),
            Version = "v1",
            Content = new RasterContentIdentity { SizeBytes = 1024, MediaType = "image/tiff", ETag = "etag-nir" },
            SecurityContext = new RasterSecurityContextReference { TenantId = "tenant-a", AuthorizationSnapshotReference = "catalog:1" },
        };

    [GdalCliFact("gdalinfo", "gdal_translate")]
    [Protocol(Honua.TestKit.Constants.ProtocolNames.TestQuality)]
    [Operation(Honua.TestKit.Constants.Operations.TestInfrastructure)]
    public async Task RealGdal_PostOpenProbe_RejectsTiffExceedingConfiguredDimensionCap()
    {
        var runner = new ProcessGdalCommandRunner(
            Microsoft.Extensions.Options.Options.Create(new GdalHardeningOptions()),
            Microsoft.Extensions.Options.Options.Create(new AwsS3Options()),
            Microsoft.Extensions.Options.Options.Create(new AzureBlobOptions()),
            NullLogger<ProcessGdalCommandRunner>.Instance);

        var ascPath = Path.Join(_scratch, "grid.asc");
        await File.WriteAllTextAsync(ascPath, "ncols 8\nnrows 8\nxllcorner 0\nyllcorner 0\ncellsize 1\n" + string.Join('\n', Enumerable.Repeat("1 1 1 1 1 1 1 1", 8)));
        var tifPath = Path.Join(_scratch, "grid.tif");
        using (GdalDriverAllowlistScope.Allow("AAIGrid", "GTiff"))
        {
            var createResult = await runner.RunAsync("gdal_translate", ["-of", "GTiff", ascPath, tifPath], _scratch, default);
            createResult.Succeeded.Should().BeTrue(createResult.StandardError);
        }

        var probe = await GdalRasterInputProbe.VerifyAsync(
            new RasterInputProbeRequest
            {
                Runner = runner,
                InputPath = tifPath,
                Workspace = _scratch,
                Options = new GdalWorkerOptions { ScratchRoot = _scratch, MaxRasterWidth = 4 },
            },
            default);

        probe.IsAdmitted.Should().BeFalse();
        probe.Failure!.ErrorMessage.Should().Contain("MaxRasterWidth");
    }

    private static uint PackTwoShorts(ushort first, ushort second) => first | ((uint)second << 16);

    private static byte[] BuildClassicTiff(ClassicEntry[] entries, byte[]? trailingBytes = null)
    {
        var headerLength = 8 + 2 + (entries.Length * 12) + 4;
        var bytes = new byte[headerLength + (trailingBytes?.Length ?? 0)];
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

        trailingBytes?.CopyTo(bytes, headerLength);
        return bytes;
    }
}
