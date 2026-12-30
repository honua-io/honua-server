// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalCancellationAndSafetyTests
{
    private const string YAxisStructureJson =
        """{"type":"group","dimensions":[{"type":"HORIZONTAL_Y","indexing_variable":"/latitude"}],"arrays":{"sst":{"datatype":"Float32"}}}""";

    private const string GdalMdimInfoJson =
        """{"type":"group","driver":"netCDF","name":"/","arrays":{"sst":{"datatype":"Float32"}}}""";

    private static GdalMultidimCoverageMetadataJobExecutor NewExecutor(
        IGdalCommandRunner runner,
        string scratch)
    {
        var options = GdalJobFactory.Options(scratch);
        options.CurrentValue.AllowedCoverageBuckets = ["cubes", "honua-cubes"];
        return new(
            runner,
            options,
            NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
    }

    [UnitTest]
    public async Task Execute_JobCancelledDuringYAxisRead_PropagatesAndSkipsConvert()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalmdiminfo" && args.Contains("-array"))
            {
                jobCts.Cancel();
                throw new OperationCanceledException(jobCts.Token);
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = YAxisStructureJson };
        });

        var scratch = GdalCli.NewScratch("honua-gdal-cancel-yaxis");
        try
        {
            var executor = NewExecutor(runner, scratch);
            var job = GdalJobFactory.Job(
                GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
                ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "sst.nc"));

            var act = () => executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), jobCts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalmdimtranslate");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Execute_JobCancelledDuringConvert_PropagatesAndSkipsCoordinateInfo()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "python3" && args.Any(a => a.EndsWith("gdal_zarr_ownership.py", StringComparison.Ordinal)))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = """{"status":"absent"}""" };
            }

            if (tool == "gdalmdimtranslate")
            {
                jobCts.Cancel();
                throw new OperationCanceledException(jobCts.Token);
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });

        var scratch = GdalCli.NewScratch("honua-gdal-cancel-convert");
        try
        {
            var executor = NewExecutor(runner, scratch);
            var job = GdalJobFactory.Job(
                GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
                ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "sst.nc"));

            var act = () => executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), jobCts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalinfo");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Execute_JobCancelledDuringRemoteSizeProbe_Propagates()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = NewFallbackCancelRunner("python3", jobCts);

        var run = PrepareCoverageRun(runner, "honua-gdal-cancel-probe", jobCts.Token);
        try
        {
            await run.Act.Should().ThrowAsync<OperationCanceledException>();
            runner.Invocations.Should().NotContain(i => i.Tool == "gdalmanage");
            run.Context.Logs.Should().NotContain(e => e.Level == Honua.Core.Features.ControlPlane.Domain.ExecutionLogLevel.Warning);
        }
        finally
        {
            GdalCli.CleanupScratch(run.Scratch);
        }
    }

    [UnitTest]
    public async Task Execute_JobCancelledDuringRemoteScratchCopy_Propagates()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = NewFallbackCancelRunner("gdalmanage", jobCts);

        var run = PrepareCoverageRun(runner, "honua-gdal-cancel-copy", jobCts.Token);
        try
        {
            await run.Act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            GdalCli.CleanupScratch(run.Scratch);
        }
    }

    private static FakeGdalCommandRunner NewFallbackCancelRunner(string cancelOnTool, CancellationTokenSource jobCts)
        => new((tool, args, _) =>
        {
            if (tool == "python3" && args.Any(a => a.EndsWith("gdal_zarr_ownership.py", StringComparison.Ordinal)))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = """{"status":"absent"}""" };
            }

            if (tool == cancelOnTool)
            {
                jobCts.Cancel();
                throw new OperationCanceledException(jobCts.Token);
            }

            return tool switch
            {
                "gdalmdimtranslate" => new GdalCommandResult { ExitCode = 1, StandardError = "convert failed" },
                "python3" => new GdalCommandResult { ExitCode = 0, StandardOutput = "1024\n" },
                "gdalinfo" => new GdalCommandResult { ExitCode = 1, StandardError = "no zarr" },
                _ => new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson },
            };
        });

    private static (string Scratch, RecordingJobExecutionContext Context, Func<Task<Honua.Core.Features.ControlPlane.Abstractions.JobExecutionResult>> Act)
        PrepareCoverageRun(IGdalCommandRunner runner, string scratchPrefix, CancellationToken token)
    {
        var scratch = GdalCli.NewScratch(scratchPrefix);
        var executor = NewExecutor(runner, scratch);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);
        return (scratch, context, () => executor.ExecuteAsync(job, context, token));
    }

    [UnitTest]
    public async Task CopyIfWithinCapAsync_ToolTimeoutDuringCopy_ReturnsTimeoutFailure()
    {
        using var timeoutCts = new CancellationTokenSource();
        var runner = new FakeGdalCommandRunner((tool, _, _) =>
        {
            if (tool == "python3")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = "1024\n" };
            }

            timeoutCts.Cancel();
            throw new OperationCanceledException(timeoutCts.Token);
        });

        var scratch = GdalCli.NewScratch("honua-gdal-timeout-copy");
        Directory.CreateDirectory(scratch);
        try
        {
            var request = new RemoteScratchCopyRequest
            {
                Runner = runner,
                Context = new RecordingJobExecutionContext("op-timeout"),
                SourcePath = "/vsis3/cubes/sst.nc",
                Workspace = scratch,
                MaxBytes = 4096,
            };

            var (path, result) = await GdalRemoteScratchCopy.CopyIfWithinCapAsync(request, timeoutCts.Token);

            path.Should().BeNull();
            result.Should().NotBeNull();
            result!.Succeeded.Should().BeFalse();
            result.StandardError.Should().Contain("timed out");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task CopyIfWithinCapAsync_DashPrefixedSourcePath_FailsClosed()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("No subprocess should run for an option-like source path."));

        var scratch = GdalCli.NewScratch("honua-gdal-dash-source");
        Directory.CreateDirectory(scratch);
        try
        {
            var request = new RemoteScratchCopyRequest
            {
                Runner = runner,
                Context = new RecordingJobExecutionContext("op-dash"),
                SourcePath = "--optfile",
                Workspace = scratch,
                MaxBytes = 4096,
            };

            var (path, result) = await GdalRemoteScratchCopy.CopyIfWithinCapAsync(request, CancellationToken.None);

            path.Should().BeNull();
            result.Should().NotBeNull();
            result!.Succeeded.Should().BeFalse();
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task CopyIfWithinCapAsync_JobCancelledDuringProbe_Propagates()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = new FakeGdalCommandRunner((_, _, _) =>
        {
            jobCts.Cancel();
            throw new OperationCanceledException(jobCts.Token);
        });

        var scratch = GdalCli.NewScratch("honua-gdal-direct-cancel-probe");
        Directory.CreateDirectory(scratch);
        try
        {
            var request = new RemoteScratchCopyRequest
            {
                Runner = runner,
                Context = new RecordingJobExecutionContext("op-cancel-probe"),
                SourcePath = "/vsis3/cubes/sst.nc",
                Workspace = scratch,
                MaxBytes = 4096,
                JobCancellation = jobCts.Token,
            };

            var act = () => GdalRemoteScratchCopy.CopyIfWithinCapAsync(request, jobCts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task CopyIfWithinCapAsync_JobCancelledDuringCopy_Propagates()
    {
        using var jobCts = new CancellationTokenSource();
        var runner = new FakeGdalCommandRunner((tool, _, _) =>
        {
            if (tool == "python3")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = "1024\n" };
            }

            jobCts.Cancel();
            throw new OperationCanceledException(jobCts.Token);
        });

        var scratch = GdalCli.NewScratch("honua-gdal-direct-cancel-copy");
        Directory.CreateDirectory(scratch);
        try
        {
            var request = new RemoteScratchCopyRequest
            {
                Runner = runner,
                Context = new RecordingJobExecutionContext("op-cancel-copy"),
                SourcePath = "/vsis3/cubes/sst.nc",
                Workspace = scratch,
                MaxBytes = 4096,
                JobCancellation = jobCts.Token,
            };

            var act = () => GdalRemoteScratchCopy.CopyIfWithinCapAsync(request, jobCts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task CopyIfWithinCapAsync_PreCancelledToolToken_ReturnsTimeoutFailure()
    {
        using var timeoutCts = new CancellationTokenSource();
        timeoutCts.Cancel();
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("No subprocess should run when tool timeout already expired."));

        var scratch = GdalCli.NewScratch("honua-gdal-pretimeout-probe");
        Directory.CreateDirectory(scratch);
        try
        {
            var request = new RemoteScratchCopyRequest
            {
                Runner = runner,
                Context = new RecordingJobExecutionContext("op-pretimeout"),
                SourcePath = "/vsis3/cubes/sst.nc",
                Workspace = scratch,
                MaxBytes = 4096,
            };

            var (path, result) = await GdalRemoteScratchCopy.CopyIfWithinCapAsync(request, timeoutCts.Token);

            path.Should().BeNull();
            result.Should().NotBeNull();
            result!.StandardError.Should().Contain("timed out");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task GdalVsiStatScript_DashPrefixedSourcePath_ExitsNonZeroWithoutCallingGeneralCmdLineProcessor()
    {
        var scratch = GdalCli.NewScratch("honua-gdal-stat-script");
        Directory.CreateDirectory(scratch);
        try
        {
            await WriteGdalStubPackageAsync(scratch);
            var startInfo = CreateVsiStatProcessStartInfo(scratch, "--optfile");

            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            process.ExitCode.Should().NotBe(0);
            stderr.Should().NotContain("GeneralCmdLineProcessor");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static async Task WriteGdalStubPackageAsync(string scratch)
    {
        var stubDir = Path.Join(scratch, "osgeo");
        Directory.CreateDirectory(stubDir);
        await File.WriteAllTextAsync(Path.Join(stubDir, "__init__.py"), string.Empty);
        await File.WriteAllTextAsync(
            Path.Join(stubDir, "gdal.py"),
            "import sys\n"
            + "VSI_STAT_EXISTS_FLAG = 1\n"
            + "VSI_STAT_SIZE_FLAG = 2\n"
            + "def UseExceptions(): pass\n"
            + "def GeneralCmdLineProcessor(argv): raise AssertionError('GeneralCmdLineProcessor must not be called')\n"
            + "def VSIStatL(path, flags): raise AssertionError('VSIStatL must not be called for option-like path')\n");
    }

    private static System.Diagnostics.ProcessStartInfo CreateVsiStatProcessStartInfo(string pythonPath, string sourcePath)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "python3",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "Scripts", "gdal_vsi_stat.py"));
        startInfo.ArgumentList.Add(sourcePath);
        startInfo.Environment["PYTHONPATH"] = pythonPath;
        return startInfo;
    }
}
