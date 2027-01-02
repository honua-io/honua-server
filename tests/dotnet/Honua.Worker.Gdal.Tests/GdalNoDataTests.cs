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

public sealed class GdalNoDataTests
{
    private const string ScratchSuite = "honua-gdal-nodata-test";

    [UnitTest]
    public void ParseBandNoData_FiniteNumber_ReturnsValue()
    {
        const string json = """{"bands":[{"band":1,"noDataValue":-9999.5}]}""";

        GdalNoData.ParseBandNoData(json).Should().Be(-9999.5d);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("NaN")]
    [InlineData("nan")]
    [InlineData(" NaN ")]
    public void ParseBandNoData_NaNString_ReturnsDoubleNaN(string token)
    {
        var json = "{\"bands\":[{\"band\":1,\"noDataValue\":\"" + token + "\"}]}";

        var parsed = GdalNoData.ParseBandNoData(json);

        parsed.Should().NotBeNull();
        double.IsNaN(parsed!.Value).Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("Infinity")]
    [InlineData("+Infinity")]
    [InlineData("inf")]
    [InlineData("+inf")]
    public void ParseBandNoData_PositiveInfinityStrings_ReturnsPositiveInfinity(string token)
    {
        var json = "{\"bands\":[{\"band\":1,\"noDataValue\":\"" + token + "\"}]}";

        var parsed = GdalNoData.ParseBandNoData(json);

        parsed.Should().NotBeNull();
        double.IsPositiveInfinity(parsed!.Value).Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("-Infinity")]
    [InlineData("-inf")]
    public void ParseBandNoData_NegativeInfinityStrings_ReturnsNegativeInfinity(string token)
    {
        var json = "{\"bands\":[{\"band\":1,\"noDataValue\":\"" + token + "\"}]}";

        var parsed = GdalNoData.ParseBandNoData(json);

        parsed.Should().NotBeNull();
        double.IsNegativeInfinity(parsed!.Value).Should().BeTrue();
    }

    [UnitTest]
    public void ParseBandNoData_NumericString_ReturnsParsedDouble()
    {
        const string json = """{"bands":[{"band":1,"noDataValue":"-32768"}]}""";

        GdalNoData.ParseBandNoData(json).Should().Be(-32768d);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"bands":[{"band":1,"noDataValue":null}]}""")]
    [InlineData("""{"bands":[{"band":1,"noDataValue":"not-a-number"}]}""")]
    public void ParseBandNoData_MissingOrInvalid_ReturnsNull(string json)
    {
        GdalNoData.ParseBandNoData(json).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("Byte", "0")]
    [InlineData("Byte", "255")]
    [InlineData("Int8", "-128")]
    [InlineData("Int16", "-32768")]
    [InlineData("UInt32", "4294967295")]
    [InlineData("Int32", "-2147483648")]
    [InlineData("Int64", "-9223372036854775808")]
    [InlineData("Float32", "-9999")]
    [InlineData("Float32", "\"NaN\"")]
    [InlineData("Float32", "-3.40282347e+38")]
    [InlineData("Float64", "-1.7976931348623157e+308")]
    [InlineData("CFloat32", "-9999")]
    public void AppendWarpMaskArgs_NoDataTagTheBandTypeCanHold_IsUsed(string bandType, string noData)
    {
        var args = new List<string>();

        GdalNoData.AppendWarpMaskArgs(args, BandInfo(bandType, noData)).Should().BeFalse();

        args.Should().HaveCount(2).And.HaveElementAt(0, "-dstnodata");
    }

    [UnitTheory]
    [InlineData("Byte", "-9999")]
    [InlineData("Byte", "256")]
    [InlineData("Byte", "0.5")]
    [InlineData("Byte", "\"NaN\"")]
    [InlineData("Int8", "255")]
    [InlineData("UInt16", "-1")]
    [InlineData("Int16", "-99999")]
    [InlineData("Int32", "-3.4028234663852886e+38")]
    [InlineData("UInt64", "-1")]
    [InlineData("Float32", "-1.7976931348623157e+308")]
    public void AppendWarpMaskArgs_NoDataTagTheBandTypeCannotHold_IsReplacedByAnAlphaBand(string bandType, string noData)
    {
        var args = new List<string>();

        GdalNoData.AppendWarpMaskArgs(args, BandInfo(bandType, noData)).Should().BeTrue();

        args.Should().Equal("-dstalpha");
    }

    private const string OpaqueBandInfo = """{"bands":[{"band":1,"type":"Byte"}]}""";

    private const string AlphaBandInfo =
        """{"bands":[{"band":1,"type":"Byte"},{"band":2,"type":"Byte","colorInterpretation":"Alpha"}]}""";

    [UnitTest]
    public void AppendMosaicWarpMaskArgs_FirstSourceHasAlpha_DoesNotAddAnAlphaBand()
        => GdalNoData.AppendMosaicWarpMaskArgs([], [AlphaBandInfo, OpaqueBandInfo]).Should().BeFalse();

    [UnitTest]
    public void AppendMosaicWarpMaskArgs_OnlyALaterSourceHasAlpha_AddsAnAlphaBand()
        => GdalNoData.AppendMosaicWarpMaskArgs([], [OpaqueBandInfo, AlphaBandInfo]).Should().BeTrue();

    [UnitTheory]
    [InlineData("UInt32", "Int32", "Int64")]
    [InlineData("Int8", "UInt32", "Int64")]
    [InlineData("UInt64", "Int32", "Float64")]
    public void UnionBandType_MixedSignIntegers_MatchesTheGdalUnion(string first, string second, string expected)
        => GdalNoData.UnionBandType(first, second).Should().Be(expected);

    private static string BandInfo(string bandType, string noData)
        => $$"""{"bands":[{"band":1,"type":"{{bandType}}","noDataValue":{{noData}}}]}""";

    [UnitTest]
    public void FormatCalcLiterals_NonFiniteValues_ProducesValidPythonTokens()
    {
        GdalNoData.FormatBareCalcLiteral(double.NaN).Should().Be("nan");
        GdalNoData.FormatBareCalcLiteral(double.PositiveInfinity).Should().Be("inf");
        GdalNoData.FormatBareCalcLiteral(double.NegativeInfinity).Should().Be("-inf");

        GdalNoData.FormatNumpyCalcLiteral(double.NaN).Should().Be("numpy.nan");
        GdalNoData.FormatNumpyCalcLiteral(double.PositiveInfinity).Should().Be("numpy.inf");
        GdalNoData.FormatNumpyCalcLiteral(double.NegativeInfinity).Should().Be("-numpy.inf");
        GdalNoData.FormatBareCalcLiteral(-9999d).Should().Be("-9999");
    }

    [UnitTest]
    public async Task MapAlgebra_SourceWithStringNaNNoData_UsesFiniteFallbackProbe()
    {
        var runner = BuildNaNCalcRunner();
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterMapAlgebraJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", GdalCli.RasterBase64("float-dem")),
                ("expression", "A*2"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().Contain(i => i.Tool == "python3");
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().Contain("--NoDataValue=-3.4028234663852886e+38");
            calcArgs.Should().NotContain("--NoDataValue=NaN");
            calcArgs.Should().Contain(a => a.Contains("nan=-3.4028234663852886e+38", StringComparison.Ordinal));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Reclassify_SourceWithStringNaNNoData_UsesFiniteFallbackAndPreservesNaNMask()
    {
        var runner = BuildNaNCalcRunner();
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterReclassifyJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterReclassifyJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterReclassifyJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("float-dem")),
                ("remap", "0..10:1"),
                ("defaultValue", "0"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            runner.Invocations.Should().Contain(i => i.Tool == "python3");
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().Contain("--NoDataValue=-3.4028234663852886e+38");
            calcArgs.Should().NotContain("--NoDataValue=NaN");
            calcArgs.Should().Contain(a => a.StartsWith("where(isnan(A),full(A.shape,-3.4028234663852886e+38),", StringComparison.Ordinal));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Reclassify_SourceWithStringNaNNoDataAndExplicitNoData_PreservesNaNMask()
    {
        var runner = BuildNaNCalcRunner();
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterReclassifyJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterReclassifyJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterReclassifyJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("float-dem")),
                ("remap", "0..10:1"),
                ("defaultValue", "0"),
                ("noData", "-9999"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().Contain("--NoDataValue=-9999");
            calcArgs.Should().Contain(a => a.StartsWith("where(isnan(A),full(A.shape,-9999),", StringComparison.Ordinal));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task SpectralIndex_SourceWithNaNOrSecondaryBandNoData_UsesFiniteNoDataValue()
    {
        var runner = BuildSecondaryBandNoDataRunner();
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterSpectralIndexJobExecutor(
                runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterSpectralIndexJobExecutor.HandledProcessId,
                ("index", "NDVI"),
                ("nir", GdalCli.RasterBase64("nir")),
                ("red", GdalCli.RasterBase64("red")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var calcArgs = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            calcArgs.Should().NotContain("--NoDataValue=NaN");
            calcArgs.Should().Contain(a => a.StartsWith("--NoDataValue=", StringComparison.Ordinal));
            calcArgs.Should().NotContain(a => a.Contains("nan=numpy.nan", StringComparison.Ordinal));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static FakeGdalCommandRunner BuildSecondaryBandNoDataRunner() => new((tool, args, _) =>
    {
        if (tool == "gdalinfo")
        {
            var noData = args[^1].EndsWith("nir.tif", StringComparison.Ordinal) ? "null" : "-9999";
            return new GdalCommandResult
            {
                ExitCode = 0,
                StandardOutput = $$"""{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"Float32","block":[16,16],"noDataValue":{{noData}}}]}""",
            };
        }

        File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("ndvi-tif"));
        return new GdalCommandResult { ExitCode = 0 };
    });

    private static FakeGdalCommandRunner BuildNaNCalcRunner() => new((tool, args, _) =>
    {
        if (tool == "gdalinfo")
        {
            return new GdalCommandResult
            {
                ExitCode = 0,
                StandardOutput = """{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"Float32","block":[16,16],"noDataValue":"NaN"}]}""",
            };
        }

        if (tool == "python3")
        {
            return new GdalCommandResult
            {
                ExitCode = 0,
                StandardOutput = "-3.4028234663852886e+38\n",
            };
        }

        File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("calc-tif"));
        return new GdalCommandResult { ExitCode = 0 };
    });
}
