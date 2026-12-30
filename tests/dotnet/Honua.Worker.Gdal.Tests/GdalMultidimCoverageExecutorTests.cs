// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalMultidimCoverageExecutorTests
{
    private const string GdalMdimInfoJson =
        """{"type":"group","driver":"netCDF","name":"/","arrays":{"sst":{"datatype":"Float32"}}}""";

    private static GdalMultidimCoverageMetadataJobExecutor NewExecutor(
        IGdalCommandRunner runner,
        out string scratch)
    {
        scratch = Path.Join(Path.GetTempPath(), "honua-gdal-multidim-test");
        var options = GdalJobFactory.Options(scratch);
        options.CurrentValue.AllowedCoverageBuckets = ["honua-cubes", "cubes", "honua-multidim-fixtures", "noaa-gfs", "b"];
        return new GdalMultidimCoverageMetadataJobExecutor(
            runner,
            options,
            NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
    }

    [UnitTest]
    public async Task Execute_AwsS3Source_RunsGdalMdimInfoOnVsiPath_PublishesJson()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "honua-cubes"),
            ("objectKey", "maui/sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

        // gdalmdiminfo (structure) runs first, then best-effort gdalinfo (extent)
        // and gdalmdimtranslate -of Zarr (convert, so pixel slices resolve).
        var mdim = runner.Invocations[0];
        mdim.Tool.Should().Be("gdalmdiminfo");
        mdim.Arguments.Should().ContainSingle().Which.Should().Be("/vsis3/honua-cubes/maui/sst.nc");
        runner.Invocations.Should().Contain(i => i.Tool == "gdalinfo");
        var convert = runner.Invocations.Should().ContainSingle(i => i.Tool == "gdalmdimtranslate").Subject;
        convert.Arguments.Should().ContainInOrder(
            "--overwrite", "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", "/vsis3/honua-cubes/maui/sst.nc", "/vsis3/honua-cubes/maui/sst.zarr");

        context.Artifacts.Should().ContainSingle()
            .Which.Should().StartWith("data:application/json");
    }

    [UnitTest]
    public async Task Execute_CoordinateEndpoints_PreserveAscendingAndDescendingStorageOrder()
    {
        foreach (var ascending in new[] { true, false })
        {
            // netCDF reports HORIZONTAL_Y; HDF5 over S3 only preserves CF
            // attributes on the indexing variable. Neither axis names nor
            // classic raster geotransforms establish storage direction.
            foreach (var dimension in new[]
            {
                "\"type\":\"HORIZONTAL_Y\",\"indexing_variable\":\"/latitude\"",
                "\"type\":\"HORIZONTAL_Y\",\"indexing_variable\":{\"latitude\":{\"full_name\":\"/latitude\"}}",
                "\"indexing_variable\":{\"latitude\":{\"full_name\":\"/latitude\",\"attributes\":{\"axis\":\"Y\"}}}",
                "\"indexing_variable\":{\"latitude\":{\"full_name\":\"/latitude\",\"attributes\":{\"standard_name\":\"latitude\"}}}",
            })
            {
                var structure = "{\"type\":\"group\",\"dimensions\":[{" + dimension +
                    "},{\"indexing_variable\":{\"longitude\":{\"full_name\":\"/longitude\",\"attributes\":{\"axis\":\"X\"}}}}],\"arrays\":{\"sst\":{\"datatype\":\"Float32\"}}}";
                var coordinates = ascending
                    ? "{\"values\":[37.70,\"[...]\",37.85]}"
                    : "{\"values\":[37.85,\"[...]\",37.70]}";
                var runner = new FakeGdalCommandRunner((tool, args, _) => new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = tool == "gdalmdiminfo"
                        ? args.Contains("-array") ? coordinates : structure
                        : "{}",
                });
                var executor = NewExecutor(runner, out _);
                var job = GdalJobFactory.Job(GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
                    ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "sst.nc"));
                var context = new RecordingJobExecutionContext(job.OperationId);

                var result = await executor.ExecuteAsync(job, context, default);

                result.Status.Should().Be(ExecutionJobStatus.Succeeded);
                var read = runner.Invocations.Should().ContainSingle(invocation =>
                    invocation.Tool == "gdalmdiminfo" && invocation.Arguments.Contains("-array")).Subject;
                read.Arguments.Should().Equal("-array", "/latitude", "-detailed", "-limit", "2", "/vsis3/cubes/sst.nc");
                using var artifact = JsonDocument.Parse(DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject));
                artifact.RootElement.GetProperty("yAxisAscending").GetBoolean().Should().Be(ascending);
            }
        }
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfWithoutUserfaultfd_EnrichesFromDerivedZarr()
    {
        const string zarrInfo =
            """{"size":[4,4],"geoTransform":[-122.525,0.05,0,37.675,0,0.05],"bands":[{"metadata":{"":{"DIM_time_VALUE":"0","DIM_time_UNIT":"hours since 2024-01-01 00:00:00"}}}]}""";
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo" && args.Any(argument => argument.EndsWith(".nc", StringComparison.Ordinal)))
            {
                return new GdalCommandResult
                {
                    ExitCode = 1,
                    StandardError = "ERROR 1: Opening a /vsi file with the netCDF driver requires Linux userfaultfd to be available.",
                };
            }

            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = zarrInfo };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "honua-multidim-fixtures"),
            ("objectKey", "imageserver/sea-surface-temperature.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        runner.Invocations.Should().NotContain(invocation =>
            invocation.Tool == "gdalinfo" &&
            invocation.Arguments.Any(argument => argument.EndsWith(".nc", StringComparison.Ordinal)));
        runner.Invocations.Should().Contain(invocation =>
            invocation.Tool == "gdalinfo" &&
            invocation.Arguments.Contains("/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr"));
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject).Should().Contain("DIM_time_VALUE");
        var coordinateInfo = runner.Invocations.Find(invocation => invocation.Tool == "gdalinfo");
        coordinateInfo.Tool.Should().Be("gdalinfo");
        coordinateInfo.Arguments.Should().NotContain("-stats");
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfZarrRootListsSubdatasets_ReadsTheDataArray()
    {
        const string zarrRoot = "/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr";
        const string dataArray = "ZARR:\"" + zarrRoot + "\":/sea_surface_temperature";
        const string latitude = "ZARR:\"" + zarrRoot + "\":/latitude";
        const string rootInfo = """
            {"metadata":{"SUBDATASETS":{"SUBDATASET_1_NAME":"ZARR:\"/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr\":/latitude","SUBDATASET_1_DESC":"[4] latitude (Float64)","SUBDATASET_2_NAME":"ZARR:\"/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr\":/sea_surface_temperature","SUBDATASET_2_DESC":"[2x4x4] sea_surface_temperature (Float32)"}}}
            """;
        const string arrayInfo =
            """{"geoTransform":[-122.525,0.05,0,37.675,0,0.05],"bands":[{"metadata":{"":{"DIM_time_VALUE":"0","DIM_time_UNIT":"hours since 2024-01-01 00:00:00"}}}]}""";
        const string structure =
            """{"arrays":{"sea_surface_temperature":{"datatype":"Float32"},"latitude":{"full_name":"/latitude"}},"dimensions":[{"indexing_variable":"/latitude"}]}""";
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo" && args.Contains(dataArray))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = arrayInfo };
            }

            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = rootInfo };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = structure };
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "honua-multidim-fixtures"),
            ("objectKey", "imageserver/sea-surface-temperature.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        runner.Invocations.Should().Contain(invocation => invocation.Tool == "gdalinfo" && invocation.Arguments.Contains(dataArray));
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalinfo" && invocation.Arguments.Contains(latitude));
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject).Should().Contain("DIM_time_VALUE");
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfDerivedZarr_IsOpenedWithRemoteAccess()
    {
        const string zarrRoot = "/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr";
        const string dataArray = "ZARR:\"" + zarrRoot + "\":/sea_surface_temperature";
        var runner = TrustEnforcingZarrRunner(dataArray);
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "honua-multidim-fixtures"),
            ("objectKey", "imageserver/sea-surface-temperature.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        runner.Invocations.Should().Contain(invocation => invocation.Tool == "gdalinfo" && invocation.Arguments.Contains(zarrRoot));
        runner.Invocations.Should().Contain(invocation => invocation.Tool == "gdalinfo" && invocation.Arguments.Contains(dataArray));
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject).Should().Contain("DIM_time_VALUE");
    }

    // Like the real runners, refuses an object-store path the executor has not trusted.
    private static FakeGdalCommandRunner TrustEnforcingZarrRunner(string dataArray)
    {
        const string rootInfo = """
            {"metadata":{"SUBDATASETS":{"SUBDATASET_1_NAME":"ZARR:\"/vsis3/honua-multidim-fixtures/imageserver/sea-surface-temperature.zarr\":/sea_surface_temperature","SUBDATASET_1_DESC":"[2x4x4] sea_surface_temperature (Float32)"}}}
            """;
        const string arrayInfo =
            """{"geoTransform":[-122.525,0.05,0,37.675,0,0.05],"bands":[{"metadata":{"":{"DIM_time_VALUE":"0","DIM_time_UNIT":"hours since 2024-01-01 00:00:00"}}}]}""";
        const string structure =
            """{"arrays":{"sea_surface_temperature":{"datatype":"Float32"}}}""";
        return new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (args.Any(argument => argument.Contains("/vsis3/", StringComparison.Ordinal)) &&
                !GdalRemoteInputScope.Classify(args).S3)
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 4: No such file or directory" };
            }

            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = args.Contains(dataArray) ? arrayInfo : rootInfo };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = structure };
        });
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfStatsTimeout_KeepsCoordinates()
    {
        const string coordinates =
            """{"geoTransform":[-122.525,0.05,0,37.675,0,0.05],"bands":[{"metadata":{"":{"DIM_time_VALUE":"0"}}}]}""";
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo" && args.Contains("-stats"))
            {
                throw new OperationCanceledException("statistics budget");
            }

            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = coordinates };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "cubes"),
            ("objectKey", "sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        var infoCalls = runner.Invocations.Where(invocation => invocation.Tool == "gdalinfo").ToList();
        infoCalls.Should().NotBeEmpty();
        infoCalls[0].Arguments.Should().NotContain("-stats");
        infoCalls.Should().Contain(invocation => invocation.Arguments.Contains("-stats"));
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
        var artifact = DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject);
        artifact.Should().Contain("geoTransform");
        artifact.Should().Contain("DIM_time_VALUE");
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfZarrInfoUnavailable_EnrichesFromLocalScratchCopy()
    {
        const string localInfo =
            """{"geoTransform":[-122.525,0.05,0,37.675,0,0.05],"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"hours since 2024-01-01 00:00:00","NETCDF_DIM_time_VALUES":"{0,24}"}}}""";
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalmdimtranslate")
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "convert failed" };
            }

            if (tool == "python3")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = "1024\n" };
            }

            if (tool == "gdalinfo" && args.Any(argument => argument.EndsWith("coverage-source.bin", StringComparison.Ordinal)))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = localInfo };
            }

            if (tool == "gdalinfo")
            {
                return new GdalCommandResult
                {
                    ExitCode = 1,
                    StandardError = "ERROR 1: Opening a /vsi file with the netCDF driver requires Linux userfaultfd to be available.",
                };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "cubes"),
            ("objectKey", "sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        runner.Invocations.Should().Contain(invocation =>
            invocation.Tool == "python3" && invocation.Arguments[0].EndsWith("gdal_vsi_stat.py", StringComparison.Ordinal));
        runner.Invocations.Should().Contain(invocation => invocation.Tool == "gdalmanage" && invocation.Arguments[0] == "copy");
        runner.Invocations.Should().NotContain(invocation =>
            invocation.Tool == "gdalinfo" &&
            invocation.Arguments.Any(argument => argument.EndsWith(".nc", StringComparison.Ordinal)));
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject).Should().Contain("NETCDF_DIM_time_VALUES");
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfRemoteCopyExceedsSizeCap_FailsClosedWithoutRunningGdalmanage()
    {
        var runner = BuildSizeProbeRunner(
            new GdalCommandResult { ExitCode = 0, StandardOutput = (500L * 1024L * 1024L).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var scratch = GdalCli.NewScratch("honua-gdal-multidim-size-cap");
        try
        {
            var opts = new GdalWorkerOptions
            {
                ScratchRoot = scratch,
                AllowedCoverageBuckets = ["cubes"],
                MaxRemoteScratchCopyBytes = 10L * 1024L * 1024L,
            };
            var executor = new GdalMultidimCoverageMetadataJobExecutor(
                runner, GdalJobFactory.OptionsMonitor(opts), NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
                ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "huge.nc"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            result.Warnings.Should().ContainSingle().Which.Should().Contain("MaxRemoteScratchCopyBytes");
            runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Execute_VsiNetCdfRemoteSizeProbeFails_FailsClosedWithoutRunningGdalmanage()
    {
        var runner = BuildSizeProbeRunner(new GdalCommandResult { ExitCode = 1, StandardError = "VSIStatL failed" });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"), ("bucket", "cubes"), ("objectKey", "unbounded.nc"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().ContainSingle().Which.Should().Contain("remote object size could not be determined");
        runner.Invocations.Should().NotContain(invocation => invocation.Tool == "gdalmanage");
    }

    private static FakeGdalCommandRunner BuildSizeProbeRunner(GdalCommandResult probeResult) => new((tool, _, _) =>
    {
        if (tool == "gdalmdimtranslate")
        {
            return new GdalCommandResult { ExitCode = 1, StandardError = "convert failed" };
        }

        if (tool == "python3")
        {
            return probeResult;
        }

        if (tool == "gdalmanage")
        {
            throw new InvalidOperationException("gdalmanage copy must not run when remote size gate rejects");
        }

        return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
    });

    [UnitTest]
    public async Task Execute_VsiNetCdfEnrichmentFailure_IsVisibleOnTheJob()
    {
        var runner = new FakeGdalCommandRunner((tool, _, _) =>
            tool is "gdalmdimtranslate" or "gdalmanage" or "gdalinfo"
                ? new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 1: userfaultfd is unavailable" }
                : new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "cubes"),
            ("objectKey", "sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().ContainSingle().Which.Should().Contain("Coordinate enrichment failed");
        context.Logs.Should().Contain(entry =>
            entry.Level == ExecutionLogLevel.Warning && entry.Message.Contains("Coordinate enrichment failed", StringComparison.Ordinal));
        runner.Invocations.Should().NotContain(invocation =>
            invocation.Tool == "gdalinfo" &&
            invocation.Arguments.Any(argument => argument.EndsWith(".nc", StringComparison.Ordinal)));
    }

    [UnitTest]
    public async Task Execute_GribSource_ConvertsToZarr_FormatAgnostic()
    {
        // The executor passes the source straight to gdalmdiminfo + gdalmdimtranslate
        // -of Zarr, so a .grib2 object is converted exactly like NetCDF — proving
        // GRIB needs no executor change.
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "noaa-gfs"),
            ("objectKey", "gfs/wind.grib2"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

        var convert = runner.Invocations.Should().ContainSingle(i => i.Tool == "gdalmdimtranslate").Subject;
        convert.Arguments.Should().ContainInOrder(
            "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", "/vsis3/noaa-gfs/gfs/wind.grib2", "/vsis3/noaa-gfs/gfs/wind.zarr");

        // The artifact carries the derived Zarr root so the server can register it.
        var artifact = context.Artifacts.Should().ContainSingle().Subject;
        artifact.Should().StartWith("data:application/json");
        DecodeDataUriJson(artifact).Should().Contain("\"rootPath\":\"gfs/wind.zarr\"");
    }

    [UnitTest]
    public void DeriveZarrRootPath_ReplacesExtensionWithZarr()
    {
        GdalMultidimCoverageMetadataJobExecutor.DeriveZarrRootPath("maui/sst.nc").Should().Be("maui/sst.zarr");
        GdalMultidimCoverageMetadataJobExecutor.DeriveZarrRootPath("granule.nc4").Should().Be("granule.zarr");
        GdalMultidimCoverageMetadataJobExecutor.DeriveZarrRootPath("/leading/slash.h5").Should().Be("leading/slash.zarr");
        GdalMultidimCoverageMetadataJobExecutor.DeriveZarrRootPath("gfs/wind.grib2").Should().Be("gfs/wind.zarr");
        GdalMultidimCoverageMetadataJobExecutor.DeriveZarrRootPath("noext").Should().Be("noext.zarr");
    }

    private static string DecodeDataUriJson(string dataUri)
    {
        const string marker = ";base64,";
        var index = dataUri.IndexOf(marker, StringComparison.Ordinal);
        return Encoding.UTF8.GetString(Convert.FromBase64String(dataUri[(index + marker.Length)..]));
    }

    [UnitTest]
    public async Task Execute_UnknownProcessId_IsRejected()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) => new GdalCommandResult { ExitCode = 0 });
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job("gdal.ogr2ogr", ("provider", "AwsS3"), ("bucket", "b"), ("objectKey", "k.nc"));
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_MissingBucket_Fails()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) => new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson });
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("objectKey", "k.nc"));
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("bucket");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_InvalidProvider_Fails()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) => new GdalCommandResult { ExitCode = 0 });
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "Dropbox"),
            ("bucket", "b"),
            ("objectKey", "k.nc"));
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("provider");
    }

    [UnitTest]
    public async Task Execute_ToolFailure_FailsWithSanitizedMessage()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "ERROR 4: not recognized as a supported file format");
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "b"),
            ("objectKey", "k.nc"));
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("gdalmdiminfo exited with code 1");
        result.ErrorCode.Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.ScanUnrecognizedFormat);
        result.IsRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Execute_InvalidInput_StampsStableProblemCode()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) => new GdalCommandResult { ExitCode = 0 });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"), ("bucket", "not-allowlisted"), ("objectKey", "k.nc"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorCode.Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.ScanInvalidInput);
    }

    [UnitTest]
    public void VsiPath_MapsProvidersToHandlers()
    {
        GdalVsiPath.Build(CloudStorageProvider.AwsS3, "bucket", "a/b.nc").Should().Be("/vsis3/bucket/a/b.nc");
        GdalVsiPath.Build(CloudStorageProvider.AzureBlob, "container", "/a/b.nc").Should().Be("/vsiaz/container/a/b.nc");
    }

    [Theory]
    [InlineData("folder/a file.tif")]
    [InlineData("folder/hash#colon:source.tif")]
    [InlineData("folder//preserved-empty-segment.tif")]
    [InlineData("http-data/source.tif")]
    public void VsiPath_PreservesLegalCloudObjectKeys(string objectKey)
    {
        GdalVsiPath.Build(CloudStorageProvider.AwsS3, "bucket", objectKey)
            .Should().Be($"/vsis3/bucket/{objectKey}");
    }

    [UnitTest]
    public void VsiPath_UnsupportedProvider_Throws()
    {
        var act = () => GdalVsiPath.Build((CloudStorageProvider)999, "bucket", "k.nc");
        act.Should().Throw<NotSupportedException>();
    }

    [UnitTest]
    public void VsiPath_LocalProvider_KeyUnderRoot_StaysUnderBucket()
    {
        var root = Path.Join(Path.GetTempPath(), "honua-vsi-root");
        GdalVsiPath.Build(CloudStorageProvider.Local, root, "sub/dir/file.nc", root)
            .Should().Be(Path.GetFullPath(Path.Join(root, "sub", "dir", "file.nc")));
    }

    [UnitTest]
    public void VsiPath_LocalProvider_ParentTraversal_IsRejected()
    {
        var root = Path.Join(Path.GetTempPath(), "honua-vsi-root");
        var act = () => GdalVsiPath.Build(CloudStorageProvider.Local, root, "../../etc/passwd", root);
        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    public void VsiPath_LocalProvider_EmbeddedTraversal_IsRejected()
    {
        var root = Path.Join(Path.GetTempPath(), "honua-vsi-root");
        var act = () => GdalVsiPath.Build(CloudStorageProvider.Local, root, "sub/../../escape.nc", root);
        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    public void VsiPath_LocalProvider_WithoutAConfiguredRoot_IsRejected()
    {
        var act = () => GdalVsiPath.Build(CloudStorageProvider.Local, "gp-inputs", "dem.tif");
        act.Should().Throw<InvalidOperationException>().WithMessage("*configured local storage root*");
    }

    [UnitTest]
    public async Task Execute_LocalCoverageOutsideConfiguredRoot_ReturnsNonRetryableSanitizedInvalidInput()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("GDAL must not run for an invalid coverage path"));
        var executor = NewExecutor(runner, out _);
        var outsideBucket = Path.Join(Path.GetTempPath(), "honua-outside-root-secret-dir");

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "Local"),
            ("bucket", outsideBucket),
            ("objectKey", "sst.nc"));

        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("invalid or unsupported");
        result.ErrorMessage.Should().NotContain(outsideBucket);
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public void TryGetRasterInput_LocalCogWithoutConfiguredRoot_ReturnsSanitizedErrorWithoutRawException()
    {
        var descriptorJson = Honua.Core.Features.Geoprocessing.Raster.RasterSourceJson.Serialize(
            new Honua.Core.Features.Geoprocessing.Raster.ObjectStoreCogRasterSourceDescriptor
            {
                Version = "v1",
                Provider = CloudStorageProvider.Local,
                StoreReference = "secret-local-bucket",
                ObjectKey = "dem.tif",
                Content = new Honua.Core.Features.Geoprocessing.Raster.RasterContentIdentity
                {
                    SizeBytes = 1024,
                    MediaType = "image/tiff",
                    ETag = "\"etag-1\"",
                },
                DeclaredDimensions = new Honua.Core.Features.Geoprocessing.Raster.RasterSourceDimensions(16, 16, 1, 32),
                SecurityContext = new Honua.Core.Features.Geoprocessing.Raster.RasterSecurityContextReference
                {
                    TenantId = "tenant-a",
                    AuthorizationSnapshotReference = "catalog-registration:1",
                },
            });

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = descriptorJson,
        };
        var options = new GdalWorkerOptions { LocalCoverageRoot = null };

        var ok = GdalJobInputReader.TryGetRasterInput(parameters, "source", options, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("invalid or unsupported storage location");
        error.Should().NotContain("secret-local-bucket");
    }

    private const string Gdal38MdimJson = """
        {
          "type": "group",
          "name": "/",
          "dimensions": [
            {
              "name": "latitude",
              "full_name": "/latitude",
              "size": 4,
              "type": "HORIZONTAL_Y",
              "indexing_variable": {
                "latitude": {
                  "datatype": "Float64",
                  "attributes": { "standard_name": "latitude", "axis": "Y" }
                }
              }
            }
          ],
          "arrays": {
            "sst": { "datatype": "Float32", "dimensions": ["/latitude"], "dimension_size": [4] }
          }
        }
        """;

    [UnitTest]
    public async Task Execute_Gdal38MdimInfoWithoutIndexingVariableFullName_DetectsAscendingYAxis()
    {
        const string latitudeDetailJson = """{"type":"array","name":"latitude","values":[37.7,"[...]",37.85]}""";
        var runner = new FakeGdalCommandRunner((tool, args, _) => tool switch
        {
            "gdalmdiminfo" when args.Contains("-array") => new GdalCommandResult { ExitCode = 0, StandardOutput = latitudeDetailJson },
            "gdalmdiminfo" => new GdalCommandResult { ExitCode = 0, StandardOutput = Gdal38MdimJson },
            _ => new GdalCommandResult { ExitCode = 0, StandardOutput = "{}" },
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"), ("bucket", "honua-cubes"), ("objectKey", "maui/sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        runner.Invocations.Should().Contain(i =>
            i.Tool == "gdalmdiminfo" && i.Arguments.Contains("-array") && i.Arguments.Contains("/latitude"));
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject)
            .Should().Contain("\"yAxisAscending\":true");
    }

    [UnitTest]
    public async Task Execute_Gdal38MdimTranslateWithoutOverwriteFlag_RetriesWithoutOverwrite()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalmdimtranslate" && args.Contains("--overwrite"))
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 6: Unknown option name '--overwrite'" };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
        var executor = NewExecutor(runner, out _);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"), ("bucket", "honua-cubes"), ("objectKey", "maui/sst.nc"));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        var translates = runner.Invocations.Where(i => i.Tool == "gdalmdimtranslate").ToArray();
        translates.Should().HaveCount(2);
        translates[0].Arguments.Should().Contain("--overwrite");
        translates[1].Arguments.Should().NotContain("--overwrite");
        translates[1].Arguments.Should().ContainInOrder(
            "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", "/vsis3/honua-cubes/maui/sst.nc", "/vsis3/honua-cubes/maui/sst.zarr");
        DecodeDataUriJson(context.Artifacts.Should().ContainSingle().Subject)
            .Should().Contain("\"rootPath\":\"maui/sst.zarr\"");
    }

    [UnitTest]
    public async Task Execute_SameStemDifferentExtensions_DerivesDistinctZarrRootPaths()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "python3" && args.Any(a => a.EndsWith("gdal_zarr_ownership.py", StringComparison.Ordinal)))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = """{"status":"absent"}""" };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = GdalMdimInfoJson };
        });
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

    private static string ReadZarrRootPath(string dataUri)
    {
        using var doc = JsonDocument.Parse(DecodeDataUriJson(dataUri));
        return doc.RootElement.GetProperty("zarr").GetProperty("rootPath").GetString()!;
    }
}
