// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class GdalMultidimCoverageExecutorTests
{
    [UnitTest]
    public async Task Execute_SameStemDifferentExtensions_DerivesDistinctZarrRootPaths()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
            TryHandleOwnershipScript(tool, args)
            ?? new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);

        var ncJob = JobWithRegistrationId("101", ("provider", "AwsS3"), ("bucket", "noaa-gfs"), ("objectKey", "data/wind.nc"));
        var gribJob = JobWithRegistrationId("102", ("provider", "AwsS3"), ("bucket", "noaa-gfs"), ("objectKey", "data/wind.grib2"));
        var ncContext = new RecordingJobExecutionContext(ncJob.OperationId);
        var gribContext = new RecordingJobExecutionContext(gribJob.OperationId);

        (await executor.ExecuteAsync(ncJob, ncContext, default)).Status.Should().Be(ExecutionJobStatus.Succeeded);
        (await executor.ExecuteAsync(gribJob, gribContext, default)).Status.Should().Be(ExecutionJobStatus.Succeeded);

        var ncRoot = ReadZarrRootPath(ncContext.Artifacts.Single());
        var gribRoot = ReadZarrRootPath(gribContext.Artifacts.Single());
        ncRoot.Should().Be("data/wind.nc.honua-reg-101.zarr");
        gribRoot.Should().Be("data/wind.grib2.honua-reg-102.zarr");
        ncRoot.Should().NotBe(gribRoot);
    }

    [UnitTest]
    public async Task Execute_UnrelatedSameStemLocalZarrStore_LeavesItUntouchedAndWritesOwnershipMarker()
    {
        var localRoot = GdalCli.NewScratch("honua-multidim-unrelated-zarr");
        try
        {
            var dataDir = Path.Join(localRoot, "data");
            var unrelatedZarr = Path.Join(dataDir, "sst.zarr");
            Directory.CreateDirectory(unrelatedZarr);
            var sentinelPath = Path.Join(unrelatedZarr, "sentinel.txt");
            await File.WriteAllTextAsync(sentinelPath, "unrelated-store");
            await File.WriteAllTextAsync(Path.Join(dataDir, "sst.nc"), "fake-nc");

            var runner = CreateLocalConvertRunner();
            var executor = NewLocalExecutor(runner, localRoot);
            var job = JobWithRegistrationId("7", ("provider", "Local"), ("bucket", localRoot), ("objectKey", "data/sst.nc"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            File.ReadAllText(sentinelPath).Should().Be("unrelated-store");
            var derivedRoot = ReadZarrRootPath(context.Artifacts.Single());
            derivedRoot.Should().Be("data/sst.nc.honua-reg-7.zarr");
            var markerPath = Path.Join(localRoot, derivedRoot + ".honua-owner.json");
            File.Exists(markerPath).Should().BeTrue();
            using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(markerPath));
            marker.RootElement.GetProperty("registrationId").GetString().Should().Be("7");
            marker.RootElement.GetProperty("sourceObjectKey").GetString().Should().Be("data/sst.nc");
        }
        finally
        {
            GdalCli.CleanupScratch(localRoot);
        }
    }

    [UnitTest]
    public async Task Execute_ExistingLocalDestinationWithoutOwnershipMarker_RefusesOverwriteAndPreservesFiles()
    {
        var localRoot = GdalCli.NewScratch("honua-multidim-unowned-dest");
        try
        {
            var dataDir = Path.Join(localRoot, "data");
            var targetZarr = Path.Join(dataDir, "sst.nc.honua-reg-7.zarr");
            Directory.CreateDirectory(targetZarr);
            var sentinelPath = Path.Join(targetZarr, "keep.txt");
            await File.WriteAllTextAsync(sentinelPath, "must-not-delete");
            await File.WriteAllTextAsync(Path.Join(dataDir, "sst.nc"), "fake-nc");

            var runner = CreateLocalConvertRunnerWithoutOverwriteFlag();
            var executor = NewLocalExecutor(runner, localRoot);
            var job = JobWithRegistrationId("7", ("provider", "Local"), ("bucket", localRoot), ("objectKey", "data/sst.nc"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalmdimtranslate");
            File.ReadAllText(sentinelPath).Should().Be("must-not-delete");
            using var artifact = JsonDocument.Parse(DecodeDataUriJson(context.Artifacts.Single()));
            artifact.RootElement.TryGetProperty("zarr", out _).Should().BeFalse();
            artifact.RootElement.GetProperty("zarrError").GetProperty("code").GetString()
                .Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
        }
        finally
        {
            GdalCli.CleanupScratch(localRoot);
        }
    }

    [UnitTest]
    public async Task Execute_ExistingLocalDestinationWithDifferentRegistrationMarker_RefusesOverwrite()
    {
        var localRoot = GdalCli.NewScratch("honua-multidim-foreign-marker");
        try
        {
            var dataDir = Path.Join(localRoot, "data");
            var targetZarr = Path.Join(dataDir, "sst.nc.honua-reg-7.zarr");
            Directory.CreateDirectory(targetZarr);
            await File.WriteAllTextAsync(
                targetZarr + ".honua-owner.json",
                """{"owner":"honua-multidim-derived-zarr","version":1,"registrationId":"999","sourceObjectKey":"data/sst.nc"}""");
            var sentinelPath = Path.Join(targetZarr, "foreign.txt");
            await File.WriteAllTextAsync(sentinelPath, "other-registration");
            await File.WriteAllTextAsync(Path.Join(dataDir, "sst.nc"), "fake-nc");

            var runner = CreateLocalConvertRunner();
            var executor = NewLocalExecutor(runner, localRoot);
            var job = JobWithRegistrationId("7", ("provider", "Local"), ("bucket", localRoot), ("objectKey", "data/sst.nc"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalmdimtranslate");
            File.ReadAllText(sentinelPath).Should().Be("other-registration");
        }
        finally
        {
            GdalCli.CleanupScratch(localRoot);
        }
    }

    [UnitTest]
    public async Task Execute_ExistingRemoteDestinationWithoutOwnershipMarker_RefusesOverwrite()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "python3" && args.Any(a => a.EndsWith("gdal_zarr_ownership.py", StringComparison.Ordinal)))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = """{"status":"unowned"}""" };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
        var executor = NewExecutor(runner, out _);
        var job = JobWithRegistrationId("7", ("provider", "AwsS3"), ("bucket", "honua-cubes"), ("objectKey", "data/sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        runner.Invocations.Should().NotContain(i => i.Tool == "gdalmdimtranslate");
        using var artifact = JsonDocument.Parse(DecodeDataUriJson(context.Artifacts.Single()));
        artifact.RootElement.TryGetProperty("zarr", out _).Should().BeFalse();
        artifact.RootElement.GetProperty("zarrError").GetProperty("code").GetString()
            .Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
    }

    [UnitTest]
    public async Task Execute_ExistingLocalDestinationWithMatchingRegistrationMarker_OverwritesAndRefreshesMarker()
    {
        var localRoot = GdalCli.NewScratch("honua-multidim-owned-refresh");
        try
        {
            var dataDir = Path.Join(localRoot, "data");
            var targetZarr = Path.Join(dataDir, "sst.nc.honua-reg-7.zarr");
            Directory.CreateDirectory(targetZarr);
            await File.WriteAllTextAsync(
                targetZarr + ".honua-owner.json",
                """{"owner":"honua-multidim-derived-zarr","version":1,"registrationId":"7","sourceObjectKey":"data/sst.nc"}""");
            await File.WriteAllTextAsync(Path.Join(dataDir, "sst.nc"), "fake-nc");

            var runner = CreateLocalConvertRunnerWithoutOverwriteFlag();
            var executor = NewLocalExecutor(runner, localRoot);
            var job = JobWithRegistrationId("7", ("provider", "Local"), ("bucket", localRoot), ("objectKey", "data/sst.nc"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().Contain(i => i.Tool == "gdalmdimtranslate");
            ReadZarrRootPath(context.Artifacts.Single()).Should().Be("data/sst.nc.honua-reg-7.zarr");
            var markerPath = targetZarr + ".honua-owner.json";
            File.Exists(markerPath).Should().BeTrue();
            using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(markerPath));
            marker.RootElement.GetProperty("registrationId").GetString().Should().Be("7");
            marker.RootElement.GetProperty("sourceObjectKey").GetString().Should().Be("data/sst.nc");
        }
        finally
        {
            GdalCli.CleanupScratch(localRoot);
        }
    }

    [UnitTest]
    public async Task Execute_RetryAfterConversionFailedPartWay_ReplacesItsOwnPartialStore()
    {
        var localRoot = GdalCli.NewScratch("honua-multidim-partial-retry");
        try
        {
            var dataDir = Path.Join(localRoot, "data");
            Directory.CreateDirectory(dataDir);
            await File.WriteAllTextAsync(Path.Join(dataDir, "sst.nc"), "fake-nc");
            var conversions = 0;
            var runner = new FakeGdalCommandRunner((tool, args, _) =>
            {
                if (tool != "gdalmdimtranslate")
                {
                    return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
                }

                Directory.CreateDirectory(args[^1]);
                File.WriteAllText(Path.Join(args[^1], ".zgroup"), """{"zarr_format":2}""");
                return ++conversions == 1
                    ? new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 3: write interrupted" }
                    : new GdalCommandResult { ExitCode = 0 };
            });
            var executor = NewLocalExecutor(runner, localRoot);
            var job = JobWithRegistrationId("7", ("provider", "Local"), ("bucket", localRoot), ("objectKey", "data/sst.nc"));
            var interrupted = new RecordingJobExecutionContext(job.OperationId);
            var retried = new RecordingJobExecutionContext(job.OperationId);

            await executor.ExecuteAsync(job, interrupted, default);
            await executor.ExecuteAsync(job, retried, default);

            using var firstArtifact = JsonDocument.Parse(DecodeDataUriJson(interrupted.Artifacts.Single()));
            firstArtifact.RootElement.TryGetProperty("zarrError", out _).Should().BeTrue();
            ReadZarrRootPath(retried.Artifacts.Single()).Should().Be("data/sst.nc.honua-reg-7.zarr");
            conversions.Should().Be(2);
        }
        finally
        {
            GdalCli.CleanupScratch(localRoot);
        }
    }

    [UnitTest]
    public async Task Execute_RemoteOwnershipClaimFails_DoesNotStartConversion()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
            tool == "python3" && args.Contains("write")
                ? new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 1: access denied" }
                : TryHandleOwnershipScript(tool, args)
                    ?? new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);
        var job = JobWithRegistrationId("7", ("provider", "AwsS3"), ("bucket", "honua-cubes"), ("objectKey", "data/sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        await executor.ExecuteAsync(job, context, default);

        runner.Invocations.Should().NotContain(i => i.Tool == "gdalmdimtranslate");
        using var artifact = JsonDocument.Parse(DecodeDataUriJson(context.Artifacts.Single()));
        artifact.RootElement.TryGetProperty("zarr", out _).Should().BeFalse();
        artifact.RootElement.TryGetProperty("zarrError", out _).Should().BeTrue();
    }

    [UnitTest]
    public async Task Execute_InvalidRegistrationId_ReturnsInvalidInputWithoutRunningGdal()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "must-not-run");
        var executor = NewExecutor(runner, out _);
        var job = JobWithRegistrationId("../escape", ("provider", "AwsS3"), ("bucket", "honua-cubes"), ("objectKey", "data/sst.nc"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorCode.Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.ScanInvalidInput);
        runner.Invocations.Should().BeEmpty();
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.Infrastructure)]
    [Operation(Operations.TestInfrastructure)]
    [Trait("Category", "RasterExecutionProof")]
    public async Task GdalZarrOwnershipScript_RunByPinnedContainerGdal_ReportsAndClaimsOwnership()
    {
        const string sourceKey = "data/sst.nc";
        var scratch = GdalCli.NewScratch("honua-zarr-ownership-script");
        Directory.CreateDirectory(scratch);
        try
        {
            var script = Path.Join(scratch, "gdal_zarr_ownership.py");
            File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", "gdal_zarr_ownership.py"), script);
            var destination = Path.Join(scratch, "sst.nc.honua-reg-7.zarr");
            var runner = GdalProofRuntime.CreateRunner();
            async Task<string> RunScript(string action, string registrationId)
            {
                var result = await runner.RunAsync(
                    "python3", [script, action, destination, sourceKey, registrationId], scratch, default);
                result.ExitCode.Should().Be(0, result.StandardError);
                return result.StandardOutput.Trim();
            }

            (await RunScript("check", "7")).Should().Be("""{"status":"absent"}""");
            (await RunScript("write", "7")).Should().Be("""{"status":"written"}""");
            (await RunScript("check", "7")).Should().Be("""{"status":"owned"}""");
            Directory.CreateDirectory(destination);
            (await RunScript("check", "7")).Should().Be("""{"status":"owned"}""");
            (await RunScript("check", "999")).Should().Be("""{"status":"unowned"}""");

            File.Delete(destination + ".honua-owner.json");
            (await RunScript("check", "7")).Should().Be("""{"status":"unowned"}""");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static ExecutionJobRecord JobWithRegistrationId(
        string registrationId,
        params (string Name, string Value)[] inputs)
    {
        var job = GdalJobFactory.Job(GdalMultidimCoverageMetadataJobExecutor.HandledProcessId, inputs);
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
        {
            ["honua.coverage.registration_id"] = registrationId,
        };
        return job with { Spec = job.Spec with { Parameters = parameters } };
    }

    private static GdalMultidimCoverageMetadataJobExecutor NewLocalExecutor(IGdalCommandRunner runner, string localRoot)
    {
        var opts = new GdalWorkerOptions { ScratchRoot = localRoot, LocalCoverageRoot = localRoot };
        return new GdalMultidimCoverageMetadataJobExecutor(
            runner, GdalJobFactory.OptionsMonitor(opts), NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
    }

    private static FakeGdalCommandRunner CreateLocalConvertRunner() => new((tool, args, _) =>
    {
        if (tool == "gdalmdimtranslate")
        {
            Directory.CreateDirectory(args[^1]);
            File.WriteAllText(Path.Join(args[^1], ".zgroup"), """{"zarr_format":2}""");
            return new GdalCommandResult { ExitCode = 0 };
        }

        return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
    });

    private static FakeGdalCommandRunner CreateLocalConvertRunnerWithoutOverwriteFlag() => new((tool, args, _) =>
    {
        if (tool == "gdalmdimtranslate" && args.Contains("--overwrite"))
        {
            return new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 6: Unknown option name '--overwrite'" };
        }

        if (tool == "gdalmdimtranslate")
        {
            Directory.CreateDirectory(args[^1]);
            File.WriteAllText(Path.Join(args[^1], ".zgroup"), """{"zarr_format":2}""");
            return new GdalCommandResult { ExitCode = 0 };
        }

        return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
    });

    internal static GdalCommandResult? TryHandleOwnershipScript(string tool, IReadOnlyList<string> args)
    {
        if (tool != "python3" || !args.Any(a => a.EndsWith("gdal_zarr_ownership.py", StringComparison.Ordinal)))
        {
            return null;
        }

        var output = args.Contains("write") ? """{"status":"written"}""" : """{"status":"absent"}""";
        return new GdalCommandResult { ExitCode = 0, StandardOutput = output };
    }

    private static string ReadZarrRootPath(string dataUri)
    {
        using var doc = JsonDocument.Parse(DecodeDataUriJson(dataUri));
        return doc.RootElement.GetProperty("zarr").GetProperty("rootPath").GetString()!;
    }
}
