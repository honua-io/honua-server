// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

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
            var markerPath = Path.Join(localRoot, derivedRoot, ".honua-derived-zarr.json");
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
                Path.Join(targetZarr, ".honua-derived-zarr.json"),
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
                Path.Join(targetZarr, ".honua-derived-zarr.json"),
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
            var markerPath = Path.Join(targetZarr, ".honua-derived-zarr.json");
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

    [UnitTest]
    public async Task GdalZarrOwnershipScript_CheckAndWrite_EnforcesOwnershipAndRejectsOptionPaths()
    {
        var scratch = GdalCli.NewScratch("honua-zarr-ownership-script");
        Directory.CreateDirectory(scratch);
        try
        {
            var storeRoot = Path.Join(scratch, "store");
            var target = Path.Join(storeRoot, "data", "sst.nc.honua-reg-7.zarr");
            await WriteGdalVsiStubAsync(scratch);

            var badPath = await RunOwnershipScriptAsync(scratch, "check", "--optfile", "data/sst.nc", "7");
            badPath.ExitCode.Should().NotBe(0);

            var absent = await RunOwnershipScriptAsync(scratch, "check", target, "data/sst.nc", "7");
            absent.ExitCode.Should().Be(0, absent.Stderr);
            absent.Stdout.Trim().Should().Be("""{"status":"absent"}""");

            Directory.CreateDirectory(target);
            var unowned = await RunOwnershipScriptAsync(scratch, "check", target, "data/sst.nc", "7");
            unowned.ExitCode.Should().Be(0, unowned.Stderr);
            unowned.Stdout.Trim().Should().Be("""{"status":"unowned"}""");

            var written = await RunOwnershipScriptAsync(scratch, "write", target, "data/sst.nc", "7");
            written.ExitCode.Should().Be(0, written.Stderr);
            written.Stdout.Trim().Should().Be("""{"status":"written"}""");

            var owned = await RunOwnershipScriptAsync(scratch, "check", target, "data/sst.nc", "7");
            owned.ExitCode.Should().Be(0, owned.Stderr);
            owned.Stdout.Trim().Should().Be("""{"status":"owned"}""");

            var foreign = await RunOwnershipScriptAsync(scratch, "check", target, "data/sst.nc", "999");
            foreign.ExitCode.Should().Be(0, foreign.Stderr);
            foreign.Stdout.Trim().Should().Be("""{"status":"unowned"}""");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static async Task WriteGdalVsiStubAsync(string scratch)
    {
        var stubDir = Path.Join(scratch, "osgeo");
        Directory.CreateDirectory(stubDir);
        await File.WriteAllTextAsync(Path.Join(stubDir, "__init__.py"), string.Empty);
        await File.WriteAllTextAsync(Path.Join(stubDir, "gdal.py"), """
            import os
            VSI_STAT_EXISTS_FLAG = 1
            VSI_STAT_SIZE_FLAG = 2
            CE_Failure = 3
            class _Stat:
                def __init__(self, size):
                    self.size = size
            def UseExceptions(): pass
            def ErrorReset(): pass
            def GetLastErrorType(): return 0
            def VSIStatL(path, flags):
                if not os.path.exists(path):
                    return None
                return _Stat(0 if os.path.isdir(path) else os.path.getsize(path))
            def ReadDirEx(path, max_files):
                return os.listdir(path)[:max_files] if os.path.isdir(path) else None
            def VSIFOpenL(path, mode):
                if "w" in mode:
                    os.makedirs(os.path.dirname(path), exist_ok=True)
                return open(path, mode)
            def VSIFReadL(size, count, handle): return handle.read(size * count)
            def VSIFWriteL(data, size, count, handle):
                handle.write(data)
                return len(data)
            def VSIFCloseL(handle):
                handle.close()
                return 0
            """);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunOwnershipScriptAsync(
        string pythonPath,
        params string[] scriptArgs)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "python3",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "Scripts", "gdal_zarr_ownership.py"));
        foreach (var arg in scriptArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment["PYTHONPATH"] = pythonPath;
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout, stderr);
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

    private static GdalCommandResult? TryHandleOwnershipScript(string tool, IReadOnlyList<string> args)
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
