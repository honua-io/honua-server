// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalErrorSanitizerTests
{
    [UnitTest]
    public void Sanitize_BareCarriageReturn_RemovesStackFrameAndPreservesDiagnostic()
    {
        const string stderr = "ERROR 1: bad input\r   at Worker.Execute()\rFinal diagnostic";

        var sanitized = GdalErrorSanitizer.Sanitize(stderr, "/scratch");

        sanitized.Should().Contain("ERROR 1: bad input").And.Contain("Final diagnostic");
        sanitized.Should().NotContain("Worker.Execute");
    }

    [UnitTest]
    public void Sanitize_ReplacesWorkspacePath_WithStablePlaceholder()
    {
        var workspace = "/tmp/honua-gdal-worker/job-abc-123";
        var stderr = $"ERROR 1: {workspace}/input.tif: No such file or directory";

        var sanitized = GdalErrorSanitizer.Sanitize(stderr, workspace);

        sanitized.Should().NotContain("/tmp/honua-gdal-worker");
        sanitized.Should().NotContain("job-abc-123");
        sanitized.Should().Contain("<scratch>/input.tif");
        sanitized.Should().Contain("No such file or directory");
    }

    [UnitTest]
    public void Sanitize_HandlesEmptyAndBlankStderr_WithoutThrowing()
    {
        GdalErrorSanitizer.Sanitize("", "/scratch").Should().BeEmpty();
        GdalErrorSanitizer.Sanitize("   \n", "/scratch").Should().BeEmpty();
    }

    [UnitTest]
    public void Sanitize_PassesThrough_WhenWorkspaceIsAbsent()
    {
        const string stderr = "ERROR 1: bad input";
        GdalErrorSanitizer.Sanitize(stderr, "").Should().Be("ERROR 1: bad input");
    }

    [UnitTest]
    public void Sanitize_RedactsVsiPathsAndEndpointHosts()
    {
        var workspace = "/tmp/honua-gdal-worker/job-abc-123";
        var stderr =
            $"ERROR 1: {workspace}/input.tif and /vsis3/secret-bucket/tenant/a.tif " +
            "curl: Could not resolve host: minio.internal http://minio.internal:9000/secret-bucket/tenant/a.tif";

        var sanitized = GdalErrorSanitizer.Sanitize(stderr, workspace, ["minio.internal"]);

        sanitized.Should().Contain("<scratch>/input.tif");
        sanitized.Should().NotContain("secret-bucket");
        sanitized.Should().NotContain("tenant/a.tif");
        sanitized.Should().NotContain("/vsis3/");
        sanitized.Should().NotContain("minio.internal");
        sanitized.Should().NotContain("http://");
        GdalErrorSanitizer.TruncateForLog(stderr).Should().Contain("/vsis3/secret-bucket/tenant/a.tif");
        GdalErrorSanitizer.TruncateForLog(stderr).Should().Contain("minio.internal");
    }

    [UnitTest]
    public void Sanitize_TruncatesVeryLongStderr_WithEllipsis()
    {
        var stderr = new string('x', 1000);
        var sanitized = GdalErrorSanitizer.Sanitize(stderr, "/scratch");
        sanitized.Length.Should().BeLessThan(stderr.Length);
        sanitized.Should().EndWith("…");
    }

    [UnitTest]
    public async Task SurfaceExecutor_FailureMessage_DoesNotLeakWorkspacePath()
    {
        var runner = FakeGdalCommandRunner.Failing(
            exitCode: 1,
            stderr: "ERROR 1: /tmp/honua-gdal-worker/leaky-op/input.tif unreadable; aborting.");
        var scratch = Path.Join(Path.GetTempPath(), "honua-gdal-worker");
        var executor = new GdalSurfaceJobExecutor(
            runner,
            GdalJobFactory.Options(scratch),
            NullLogger<GdalSurfaceJobExecutor>.Instance);
        try
        {
            var job = GdalJobFactory.Job(
                GdalSurfaceJobExecutor.SlopeProcessId,
                ("source", GdalCli.RasterBase64("dem")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(Core.Features.ControlPlane.Domain.ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().NotBeNull();
            result.ErrorMessage!.Should().NotContain(job.OperationId,
                because: "the per-job workspace contains the operation id and must be redacted from the client-visible message");
            result.ErrorMessage.Should().Contain("gdaldem exited with code 1");
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratch))
                {
                    Directory.Delete(scratch, recursive: true);
                }
            }
            catch (IOException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
    }
}
