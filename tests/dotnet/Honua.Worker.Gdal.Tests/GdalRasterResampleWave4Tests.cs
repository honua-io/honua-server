// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterResampleWave4Tests
{
    private const string ScratchSuite = "honua-gdal-resample-wave4";

    [UnitTest]
    public async Task Resample_ShearedModelTransformationGeoTiff_RejectsAnalyticallyBeforeGdalWarp()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("gdalwarp must not run for a sheared ModelTransformationTag grid bomb"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterResampleJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 100_000, maxRasterHeight: 100_000),
                NullLogger<GdalRasterResampleJobExecutor>.Instance);

            // 100x100 with shear m0=1, m1=10000, m4=0, m5=1 -> MaxX - MinX = 1,000,100.
            // cellSize=0.01 yields width ~100,010,000 (>> MaxRasterWidth=100,000), while naive width*scaleX=100/0.01=10,000 would admit.
            var sheared = BuildClassicTiffWithTransformation(
                width: 100,
                height: 100,
                m0: 1d,
                m1: 10_000d,
                m4: 0d,
                m5: 1d);
            var job = GdalJobFactory.Job(
                GdalRasterResampleJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(sheared)),
                ("cellSize", "0.01"),
                ("cellSizeY", "10000"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Resample_GcpOnlyGeoTiff_ProbesVrtAndRejectsOversizedOutputBeforeMaterialization()
    {
        var materialized = false;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            tool.Should().Be("gdalwarp");
            if (IsVrtProbe(args))
            {
                File.WriteAllText(
                    args[^1],
                    "<VRTDataset rasterXSize=\"1000000\" rasterYSize=\"1000000\"><VRTRasterBand dataType=\"Byte\" band=\"1\"/></VRTDataset>");
                return new GdalCommandResult { ExitCode = 0 };
            }

            materialized = true;
            return new GdalCommandResult { ExitCode = 0 };
        });

        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterResampleJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterResampleJobExecutor>.Instance);

            var gcpOnly = BuildClassicGcpTiff(width: 8, height: 8, includePixelScale: false);
            var job = GdalJobFactory.Job(
                GdalRasterResampleJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(gcpOnly)),
                ("cellSize", "1"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            materialized.Should().BeFalse("oversized GCP-georeferenced resample must never materialize GTiff");
            runner.Invocations.Should().ContainSingle(inv => IsVrtProbe(inv.Arguments));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Resample_MultiGcpGeoTiffWithTinyPixelScale_StillProbesVrtAndRejectsOversizedOutput()
    {
        var materialized = false;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (IsVrtProbe(args))
            {
                File.WriteAllText(
                    args[^1],
                    "<VRTDataset rasterXSize=\"500000\" rasterYSize=\"500000\"><VRTRasterBand dataType=\"Byte\" band=\"1\"/></VRTDataset>");
                return new GdalCommandResult { ExitCode = 0 };
            }

            materialized = true;
            return new GdalCommandResult { ExitCode = 0 };
        });

        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterResampleJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterResampleJobExecutor>.Instance);

            var multiGcpWithScale = BuildClassicGcpTiff(width: 8, height: 8, includePixelScale: true);
            var job = GdalJobFactory.Job(
                GdalRasterResampleJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(multiGcpWithScale)),
                ("cellSize", "1"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            materialized.Should().BeFalse();
            runner.Invocations.Should().ContainSingle(inv => IsVrtProbe(inv.Arguments));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Resample_AllowedNonTiffFormatWithoutManagedDimensions_ProbesVrtBeforeMaterialization()
    {
        var materialized = false;
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = """{"driverShortName":"JP2OpenJPEG","size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""",
                };
            }

            if (IsVrtProbe(args))
            {
                File.WriteAllText(
                    args[^1],
                    "<VRTDataset rasterXSize=\"200000\" rasterYSize=\"200000\"><VRTRasterBand dataType=\"Byte\" band=\"1\"/></VRTDataset>");
                return new GdalCommandResult { ExitCode = 0 };
            }

            materialized = true;
            File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("gtiff"));
            return new GdalCommandResult { ExitCode = 0 };
        });

        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var opts = new GdalWorkerOptions
            {
                ScratchRoot = scratch,
                ToolTimeout = TimeSpan.FromMinutes(1),
                MaxRasterWidth = 4096,
                MaxRasterHeight = 4096,
                AllowedRasterInputFormats = ["TIFF", "PNG", "JPEG", "JPEG2000"],
            };
            var executor = new GdalRasterResampleJobExecutor(
                runner,
                GdalJobFactory.OptionsMonitor(opts),
                NullLogger<GdalRasterResampleJobExecutor>.Instance);

            byte[] jp2Codestream = [0xFF, 0x4F, 0xFF, 0x51, 0x00, 0x2F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10];
            var job = GdalJobFactory.Job(
                GdalRasterResampleJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(jp2Codestream)),
                ("cellSize", "1"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            materialized.Should().BeFalse("unparsed non-TIFF formats must never bypass output-grid admission");
            runner.Invocations.Should().ContainSingle(inv => IsVrtProbe(inv.Arguments));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static bool IsVrtProbe(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], "-of", StringComparison.Ordinal)
                && string.Equals(args[i + 1], "VRT", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] BuildClassicTiffWithTransformation(
        long width,
        long height,
        double m0,
        double m1,
        double m4,
        double m5)
    {
        var bytes = new List<byte> { 0x49, 0x49 };
        WriteU16(bytes, 42);
        WriteU32(bytes, 8);

        const int entryCount = 5;
        long matrixOffset = 8 + 2 + (entryCount * 12) + 4;

        WriteU16(bytes, entryCount);
        WriteClassicScalar(bytes, 256, 4, width);
        WriteClassicScalar(bytes, 257, 4, height);
        WriteClassicScalar(bytes, 258, 3, 8);
        WriteClassicScalar(bytes, 277, 3, 1);
        WriteClassicArray(bytes, 34264, 12, 16, matrixOffset);
        WriteU32(bytes, 0);

        double[] matrix =
        [
            m0, m1, 0d, 0d,
            m4, m5, 0d, 0d,
            0d, 0d, 0d, 0d,
            0d, 0d, 0d, 1d,
        ];
        foreach (var value in matrix)
        {
            WriteDouble(bytes, value);
        }

        return bytes.ToArray();
    }

    private static byte[] BuildClassicGcpTiff(long width, long height, bool includePixelScale)
    {
        var bytes = new List<byte> { 0x49, 0x49 };
        WriteU16(bytes, 42);
        WriteU32(bytes, 8);

        var entryCount = includePixelScale ? 6 : 5;
        long payloadOffset = 8 + 2 + (entryCount * 12) + 4;
        long scaleOffset = payloadOffset;
        long tiepointOffset = includePixelScale ? payloadOffset + 24 : payloadOffset;

        WriteU16(bytes, entryCount);
        WriteClassicScalar(bytes, 256, 4, width);
        WriteClassicScalar(bytes, 257, 4, height);
        WriteClassicScalar(bytes, 258, 3, 8);
        WriteClassicScalar(bytes, 277, 3, 1);
        if (includePixelScale)
        {
            WriteClassicArray(bytes, 33550, 12, 3, scaleOffset);
        }

        WriteClassicArray(bytes, 33922, 12, 24, tiepointOffset);
        WriteU32(bytes, 0);

        if (includePixelScale)
        {
            WriteDouble(bytes, 1d);
            WriteDouble(bytes, 1d);
            WriteDouble(bytes, 0d);
        }

        double[] gcps =
        [
            0d, 0d, 0d, 0d, 0d, 0d,
            width, 0d, 0d, 1_000_000d, 0d, 0d,
            0d, height, 0d, 0d, 1_000_000d, 0d,
            width, height, 0d, 1_000_000d, 1_000_000d, 0d,
        ];
        foreach (var value in gcps)
        {
            WriteDouble(bytes, value);
        }

        return bytes.ToArray();
    }

    private static void WriteClassicScalar(List<byte> bytes, int tag, int type, long value)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU32(bytes, 1);
        if (type == 3)
        {
            WriteU16(bytes, (int)value);
            WriteU16(bytes, 0);
        }
        else
        {
            WriteU32(bytes, value);
        }
    }

    private static void WriteClassicArray(List<byte> bytes, int tag, int type, long count, long offset)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU32(bytes, count);
        WriteU32(bytes, offset);
    }

    private static void WriteU16(List<byte> bytes, int value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, (ushort)value);
        bytes.AddRange(buf);
    }

    private static void WriteU32(List<byte> bytes, long value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)value);
        bytes.AddRange(buf);
    }

    private static void WriteDouble(List<byte> bytes, double value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        bytes.AddRange(buf);
    }
}
