// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class WorkerGdalHardeningWave4Tests
{
    [UnitTest]
    public void GdalErrorSanitizer_RedactsStreamingVsiStorageUrisAndSecrets()
    {
        const string input = "Failed /vsis3_streaming/my-bucket/secret.tif s3://my-bucket/key gs://gcs/obj AccountKey=abc123; SharedAccessSignature=sig123";
        var sanitized = GdalErrorSanitizer.Sanitize(input, "/tmp/ws");

        sanitized.Should().NotContain("my-bucket").And.NotContain("gcs/obj").And.NotContain("abc123").And.NotContain("sig123");
    }

    [UnitTheory]
    [InlineData("+4326")]
    [InlineData("EPSG:\u0664\u0663\u0662\u0666")]
    public void GdalSrsToken_RejectsSignedAndNonAsciiTokens(string token)
    {
        GdalSrsToken.IsValid(token).Should().BeFalse();
        GdalSrsToken.Normalize(token).Should().NotStartWith("EPSG:+");
    }

    [UnitTest]
    public void KrigingGridInputs_InvalidGeoJsonStructure_ReturnsFailure()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"type\":\"FeatureCollection\",\"features\":\"bad\"}");
        var ok = KrigingGridInputs.TryReadSamples(bytes, zField: null, maxSamples: 100, out _, out var failure);

        ok.Should().BeFalse();
        failure.Should().Contain("GeoJSON");
    }

    [UnitTest]
    public async Task GdalRasterClipJobExecutor_TruncatedWkb_ReturnsInvalidInput()
    {
        var scratch = GdalCli.NewScratch("honua-gdal-clip-w4");
        try
        {
            var executor = new GdalRasterClipJobExecutor(
                FakeGdalCommandRunner.Failing(1, "unused"),
                GdalJobFactory.Options(scratch),
                NullLogger<GdalRasterClipJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterClipJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("boundary", Convert.ToBase64String([0x01, 0x03])));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task GdalRasterFormatConvertJobExecutor_RejectsDisallowedCompression()
    {
        var scratch = GdalCli.NewScratch("honua-gdal-convert-w4");
        try
        {
            var executor = new GdalRasterFormatConvertJobExecutor(
                FakeGdalCommandRunner.Failing(1, "unused"),
                GdalJobFactory.Options(scratch),
                NullLogger<GdalRasterFormatConvertJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterFormatConvertJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("targetFormat", "GTiff"),
                ("compression", "LZMA"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("compression");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task GdalContourJobExecutor_RejectsTinyInterval()
    {
        var scratch = GdalCli.NewScratch("honua-gdal-contour-w4");
        try
        {
            var executor = new GdalContourJobExecutor(
                FakeGdalCommandRunner.Failing(1, "unused"),
                GdalJobFactory.Options(scratch),
                NullLogger<GdalContourJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalContourJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("dem")),
                ("interval", "1e-6"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("interval");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }
}
