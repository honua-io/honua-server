// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class PdalPointCloudConvertExecutorTests
{
    private const string ScratchSuite = "honua-pdal-pcloud-test";

    private static string Base64(string text) => GdalCli.Base64(text);

    private static FakeGdalCommandRunner SucceedingWritingOutput(byte[] outputBytes)
        => new((_, args, _) =>
        {
            var outputPath = args.First(a => a.EndsWith("output.las", StringComparison.Ordinal));
            File.WriteAllBytes(outputPath, outputBytes);
            return new GdalCommandResult { ExitCode = 0 };
        });

    // -------------------------------------------------------------------------
    // Decompression (no reprojection)
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task Translate_LazWithoutSourceCrs_DecompressesToUncompressedLas_NoReprojection()
    {
        var output = Encoding.UTF8.GetBytes("fake-uncompressed-las");
        var runner = SucceedingWritingOutput(output);
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("fake-laz-bytes")));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Should().ContainSingle();
            context.Artifacts[0].Should().StartWith("data:application/vnd.las");

            var invocation = runner.Invocations.Single();
            invocation.Tool.Should().Be("pdal");
            invocation.Arguments[0].Should().Be("translate");
            // No reprojection stage requested for a source without a CRS hint.
            invocation.Arguments.Should().NotContain("reprojection");
            invocation.Arguments.Should().Contain("--writers.las.compression=false");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_GeographicSourceCrs_SkipsReprojectionStage()
    {
        // EPSG:4326 / 4979 are pass-through CRS the managed tiler already accepts;
        // requesting a no-op reproject would be wasteful, so the executor omits it.
        var runner = SucceedingWritingOutput(Encoding.UTF8.GetBytes("las"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("fake-laz-bytes")),
                ("sourceSrs", "EPSG:4979"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single().Arguments.Should().NotContain("reprojection");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    // -------------------------------------------------------------------------
    // Reprojection (projected source CRS)
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task Translate_ProjectedSourceCrs_AppliesReprojectionTo4979()
    {
        var runner = SucceedingWritingOutput(Encoding.UTF8.GetBytes("las"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            // EPSG:32610 (UTM zone 10N) — a projected CRS that must be reprojected
            // to geographic EPSG:4979 before the geographic tiler runs.
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("fake-laz-bytes")),
                ("sourceSrs", "EPSG:32610"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var args = runner.Invocations.Single().Arguments;
            args.Should().Contain("reprojection");
            args.Should().Contain("--filters.reprojection.in_srs=EPSG:32610");
            args.Should().Contain("--filters.reprojection.out_srs=EPSG:4979");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTheory]
    [InlineData(0, 6)]
    [InlineData(1, 6)]
    [InlineData(6, 6)]
    [InlineData(2, 7)]
    [InlineData(3, 7)]
    [InlineData(7, 7)]
    [InlineData(8, 8)]
    public async Task Translate_SourcePointFormat_WritesAFormatWithTheSameColourChannels(byte sourceFormat, byte outputFormat)
    {
        var runner = SucceedingWritingOutput(Encoding.UTF8.GetBytes("fake-uncompressed-las"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(CompressedLasHeader(sourceFormat))),
                ("sourceSrs", "EPSG:32610"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single().Arguments.Should()
                .Contain($"--writers.las.dataformat_id={outputFormat}")
                .And.Contain("--writers.las.minor_version=4");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_BareIntegerSourceCrs_NormalizesToEpsgToken()
    {
        var runner = SucceedingWritingOutput(Encoding.UTF8.GetBytes("las"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("fake-laz-bytes")),
                ("sourceSrs", "26910"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single().Arguments.Should().Contain("--filters.reprojection.in_srs=EPSG:26910");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    // -------------------------------------------------------------------------
    // Guards
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task Translate_RejectsMalformedSourceCrsToken_BeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("fake-laz-bytes")),
                ("sourceSrs", "EPSG:32610; rm -rf /"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("sourceSrs");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_MissingSource_Fails()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(PdalPointCloudConvertJobExecutor.HandledProcessId);

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("source");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_OversizedSource_RejectedAgainstMaxArtifactBytes()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch, maxArtifactBytes: 1024);
        try
        {
            var oversized = new byte[2048];
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(oversized)));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxArtifactBytes");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_ToolFailure_SurfacesSanitizedError()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "PDAL: readers.las: failed to open /scratch/input.laz");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("source", Base64("not-really-laz")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("pdal translate exited with code 1");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Translate_WrongProcessId_Refused()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                "gdal.gdalwarp",
                ("source", Base64("fake-laz-bytes")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("not handled");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    // -------------------------------------------------------------------------
    // Argument builder unit coverage (no runner)
    // -------------------------------------------------------------------------

    [UnitTest]
    public void BuildTranslateArguments_WithoutSourceSrs_OmitsReprojectionStage()
    {
        var args = PdalPointCloudConvertJobExecutor.BuildTranslateArguments("/in.laz", "/out.las", sourceSrs: null);

        args.Should().StartWith(new[] { "translate", "/in.laz", "/out.las" });
        args.Should().NotContain("reprojection");
        args.Should().Contain("--writers.las.compression=false");

        // `pdal translate` otherwise writes its DEFAULT 0.01 scale rather than
        // the source's, quantising a verbatim decompress. For a geographic source that is 0.01
        // degrees — roughly 1.1 km. Forwarding scale and offset preserves the producer's
        // resolution whatever CRS the source is in.
        args.Should().Contain("--writers.las.forward=scale,offset");
    }

    [UnitTest]
    public void BuildTranslateArguments_WithSourceSrs_InsertsReprojectionTo4979()
    {
        var args = PdalPointCloudConvertJobExecutor.BuildTranslateArguments("/in.laz", "/out.las", "EPSG:32610");

        args.Should().Contain("reprojection");
        args.Should().Contain("--filters.reprojection.in_srs=EPSG:32610");
        args.Should().Contain("--filters.reprojection.out_srs=EPSG:4979");

        // The output is EPSG:4979 degrees, so the source's projected (metre) scale must
        // NOT be forwarded; an explicit geographic scale is pinned instead, with an automatic
        // offset so the int32 point records stay in range.
        args.Should().NotContain("--writers.las.forward=scale,offset");
        args.Should().Contain("--writers.las.scale_x=0.0000001");
        args.Should().Contain("--writers.las.scale_y=0.0000001");
        args.Should().Contain("--writers.las.scale_z=0.001");
        args.Should().Contain("--writers.las.offset_x=auto");
        args.Should().Contain("--writers.las.offset_y=auto");
        args.Should().Contain("--writers.las.offset_z=auto");
    }

    [UnitTest]
    public void IsGeographicSrs_RecognizesPassThroughCrs()
    {
        PdalPointCloudConvertJobExecutor.IsGeographicSrs("EPSG:4326").Should().BeTrue();
        PdalPointCloudConvertJobExecutor.IsGeographicSrs("4979").Should().BeTrue();
        PdalPointCloudConvertJobExecutor.IsGeographicSrs("ogc:crs84").Should().BeTrue();
        PdalPointCloudConvertJobExecutor.IsGeographicSrs("EPSG:32610").Should().BeFalse();
    }

    [UnitTest]
    public void IsValidSrsToken_AcceptsEpsgAndRejectsInjection()
    {
        PdalPointCloudConvertJobExecutor.IsValidSrsToken("EPSG:32610").Should().BeTrue();
        PdalPointCloudConvertJobExecutor.IsValidSrsToken("26910").Should().BeTrue();
        PdalPointCloudConvertJobExecutor.IsValidSrsToken("EPSG:4326; rm -rf /").Should().BeFalse();
        PdalPointCloudConvertJobExecutor.IsValidSrsToken("").Should().BeFalse();
    }

    [UnitTest]
    public async Task Translate_StagedSourcePath_RejectsTraversalOutsideLocalCoverageRoot()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var opts = GdalJobFactory.Options(scratch);
            opts.CurrentValue.LocalCoverageRoot = scratch;
            var executor = new PdalPointCloudConvertJobExecutor(
                runner, opts, NullLogger<PdalPointCloudConvertJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                PdalPointCloudConvertJobExecutor.HandledProcessId,
                ("sourcePath", "../escape.laz"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("sourcePath");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static byte[] CompressedLasHeader(byte pointFormat)
    {
        const ushort headerSize = 375;
        const byte compressedFlag = 0x80;
        var header = new byte[headerSize];
        "LASF"u8.CopyTo(header);
        header[24] = 1;
        header[25] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(94), headerSize);
        header[104] = (byte)(pointFormat | compressedFlag);
        return header;
    }

    private static PdalPointCloudConvertJobExecutor NewExecutor(
        IGdalCommandRunner runner,
        out string scratch,
        long maxArtifactBytes = 50L * 1024L * 1024L)
    {
        scratch = GdalCli.NewScratch(ScratchSuite);
        return new PdalPointCloudConvertJobExecutor(
            runner, GdalJobFactory.Options(scratch, maxArtifactBytes: maxArtifactBytes), NullLogger<PdalPointCloudConvertJobExecutor>.Instance);
    }

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
