// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalWave4FixesTests
{
    private const string PointGeoJson = """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"a"},"geometry":{"type":"Point","coordinates":[1,2]}}]}""";
    private const string ShapefileDriver = "ES" + "RI Shapefile";

    [UnitTest]
    public async Task VectorConvert_Csv_PassesGeometryAsWktOption()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("WKT,name\nPOINT (1 2),a\n"), outputArgIndexFromEnd: 1);
        var scratch = GdalCli.NewScratch("honua-w4-csv");
        try
        {
            var executor = new GdalVectorConvertJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalVectorConvertJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalVectorConvertJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(Encoding.UTF8.GetBytes(PointGeoJson))),
                ("sourceFormat", "GeoJSON"),
                ("targetFormat", "CSV"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Single().Arguments.Should().ContainInOrder("-lco", "GEOMETRY=AS_WKT");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task VectorConvert_Shapefile_ZipsAllSidecarFiles()
    {
        var runner = new FakeGdalCommandRunner((tool, args, workingDir) =>
        {
            var outputShp = args[^2];
            var stem = Path.Join(Path.GetDirectoryName(outputShp)!, Path.GetFileNameWithoutExtension(outputShp));
            File.WriteAllText(stem + ".shp", "shp");
            File.WriteAllText(stem + ".shx", "shx");
            File.WriteAllText(stem + ".dbf", "dbf");
            File.WriteAllText(stem + ".prj", "prj");
            return new GdalCommandResult { ExitCode = 0 };
        });
        var scratch = GdalCli.NewScratch("honua-w4-shp");
        try
        {
            var executor = new GdalVectorConvertJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalVectorConvertJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalVectorConvertJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(Encoding.UTF8.GetBytes(PointGeoJson))),
                ("sourceFormat", "GeoJSON"),
                ("targetFormat", ShapefileDriver));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Single().Should().StartWith("data:application/zip;base64,");
            using var zip = new ZipArchive(new MemoryStream(GdalCli.DecodeDataUri(context.Artifacts[0])), ZipArchiveMode.Read);
            zip.Entries.Select(e => e.Name).Should().BeEquivalentTo(["output.shp", "output.shx", "output.dbf", "output.prj"]);
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_SourceNoDataZero_UsesFallbackInsteadOfZero()
    {
        var runner = CreateZeroNoDataRunner();
        var scratch = GdalCli.NewScratch("honua-w4-mapalg");
        try
        {
            var executor = new GdalRasterMapAlgebraJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", GdalCli.RasterBase64("a") + "|" + GdalCli.RasterBase64("b")),
                ("expression", "A - B"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().NotContain("--NoDataValue=0");
            calcArgs.Should().Contain(a => a.StartsWith("--NoDataValue=", StringComparison.Ordinal));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task SpectralIndex_SourceNoDataZero_UsesDefaultFloat32NoData()
    {
        var runner = CreateZeroNoDataRunner();
        var scratch = GdalCli.NewScratch("honua-w4-ndvi");
        try
        {
            var executor = new GdalRasterSpectralIndexJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterSpectralIndexJobExecutor.HandledProcessId,
                ("index", "ndvi"),
                ("nir", GdalCli.RasterBase64("nir")),
                ("red", GdalCli.RasterBase64("red")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().NotContain("--NoDataValue=0");
            calcArgs.Should().Contain("--NoDataValue=-3.4028234663852886E+38");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTheory]
    [InlineData("1:1000", "UInt16")]
    [InlineData("1:-5", "Int16")]
    [InlineData("1:1.5", "Float32")]
    [InlineData("1:200", null)]
    public void ReclassifyDataType_ByteSource_WidensOnlyWhenNeeded(string remap, string? expected)
    {
        const string byteProbeJson = """{"driverShortName":"GTiff","size":[4,4],"bands":[{"band":1,"type":"Byte","block":[4,4]}]}""";
        var actual = GdalReclassifyDataType.Resolve(byteProbeJson, (remap, new Dictionary<string, string>()));
        actual.Should().Be(expected);
    }

    [UnitTest]
    public void ReclassifyDataType_Float32SourceWithoutDefaultValue_WidensToFloat64InsteadOfInteger()
    {
        const string float32ProbeJson = """{"driverShortName":"GTiff","size":[4,4],"bands":[{"band":1,"type":"Float32","block":[4,4]}]}""";

        var withoutDefault = GdalReclassifyDataType.Resolve(
            float32ProbeJson,
            ("1:16777217", new Dictionary<string, string>()));
        var withDefault = GdalReclassifyDataType.Resolve(
            float32ProbeJson,
            ("1:16777217", new Dictionary<string, string> { [GdalWorkerParameterKeys.StepInputPrefix + "defaultValue"] = "0" }));

        withoutDefault.Should().Be("Float64");
        withDefault.Should().Be("UInt32");
    }

    [UnitTest]
    public async Task RasterInputProbe_TransientRemoteError_ReturnsRetryableFailure()
    {
        const string remotePath = "/vsis3/test-bucket/layer.tif";
        var options = GdalJobFactory.Options(GdalCli.NewScratch("honua-w4-probe")).CurrentValue;
        var transientRunner = FakeGdalCommandRunner.Failing(1, "ERROR 11: HTTP response code: 503 - Service Unavailable");
        var permanentRunner = FakeGdalCommandRunner.Failing(1, "ERROR 4: HTTP response code: 404 - Not Found");

        using var scope = GdalRemoteInputScope.Trust(remotePath);
        var transient = await GdalRasterInputProbe.VerifyAsync(
            new RasterInputProbeRequest { Runner = transientRunner, InputPath = remotePath, Workspace = options.ScratchRoot, Options = options },
            CancellationToken.None);
        var permanent = await GdalRasterInputProbe.VerifyAsync(
            new RasterInputProbeRequest { Runner = permanentRunner, InputPath = remotePath, Workspace = options.ScratchRoot, Options = options },
            CancellationToken.None);

        transient.Failure!.Status.Should().Be(ExecutionJobStatus.Failed);
        transient.Failure.IsRetryable.Should().BeTrue();
        permanent.Failure!.IsRetryable.Should().BeFalse();
        GdalCli.CleanupScratch(options.ScratchRoot);
    }

    private static FakeGdalCommandRunner CreateZeroNoDataRunner()
    {
        const string infoJson = """{"driverShortName":"GTiff","size":[4,4],"bands":[{"band":1,"type":"Byte","block":[4,4],"noDataValue":0}]}""";
        return new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = infoJson };
            }

            if (tool == "python3")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = "-3.4028234663852886e+38\n" };
            }

            var outIndex = args.ToList().IndexOf("--outfile");
            if (outIndex >= 0 && outIndex + 1 < args.Count)
            {
                File.WriteAllText(args[outIndex + 1], "tif");
            }

            return new GdalCommandResult { ExitCode = 0 };
        });
    }
}
