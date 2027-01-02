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

public sealed class GdalRasterMapAlgebraExecutorTests
{
    private const string ScratchSuite = "honua-gdal-mapalgebra-test";

    private static string Base64(string text) => GdalCli.Base64(text);

    private static string RasterSources(params string[] entries)
        => string.Join(GdalRasterMapAlgebraJobExecutor.SourceSeparator, entries.Select(GdalCli.RasterBase64));

    private static string Sources(params string[] entries)
        => string.Join(GdalRasterMapAlgebraJobExecutor.SourceSeparator, entries.Select(Base64));

    [UnitTest]
    public void GdalRasterMapAlgebraExecutor_DeclaresNativeRuntimeProfile()
    {
        var executor = NewExecutor(FakeGdalCommandRunner.Failing(1, "n/a"), out _);

        executor.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        executor.AcceptedRuntimeProfiles.Should().ContainSingle().Which.Should().Be(RuntimeProfiles.Native);
        executor.ProcessIds.Should().ContainSingle().Which.Should().Be("raster.map-algebra");
    }

    [UnitTest]
    public async Task MapAlgebra_TwoSources_ProjectsBandVariables_AndPublishesGeoTiff()
    {
        var runner = SucceedingCalc(Encoding.UTF8.GetBytes("calc-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a", "raster-b")),
                ("expression", "(A-B)/(A+B)"));
            var context = new RecordingJobExecutionContext(job.OperationId);

            var result = await executor.ExecuteAsync(job, context, default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            context.Artifacts.Should().ContainSingle();
            context.Artifacts[0].Should().StartWith("data:image/tiff");

            // GdalNoData.TryReadSourceNoDataAsync adds a gdalinfo invocation before gdal_calc.py;
            // filter to the actual gdal_calc.py call.
            var invocation = runner.Invocations.Single(i => i.Tool == "gdal_calc.py");
            invocation.Tool.Should().Be("gdal_calc.py");
            invocation.Arguments.Should().Contain(a => a.StartsWith("-A"));
            invocation.Arguments.Should().Contain(a => a.StartsWith("-B"));
            invocation.Arguments.Should().Contain("--calc=(lambda value: nan_to_num(value.astype(float64),nan=-9999,posinf=-9999,neginf=-9999) if issubdtype(value.dtype,inexact) else value)(asarray((A-B)/(A+B)))");
            invocation.Arguments.Should().Contain("--overwrite");
            invocation.Arguments[^1].Should().EndWith("output.tif");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_LeadingUnaryMinus_PassesCalcAsSingleToken()
    {
        var runner = SucceedingCalc(Encoding.UTF8.GetBytes("calc-tif"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "-A"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);

            // GdalNoData.TryReadSourceNoDataAsync adds a gdalinfo invocation before gdal_calc.py.
            var args = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            // The wrapped expression is a single --calc= token so argparse cannot mistake
            // the leading minus for a separate option. (The band-variable flag "-A" is
            // a separate, expected argument.)
            args.Should().Contain("--calc=(lambda value: nan_to_num(value.astype(float64),nan=-9999,posinf=-9999,neginf=-9999) if issubdtype(value.dtype,inexact) else value)(asarray(-A))");
            args.Should().NotContain("--calc");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_DataType_PassesTypeFlag()
    {
        var runner = SucceedingCalc(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "A*2"),
                ("dataType", "float32"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            // GdalNoData.TryReadSourceNoDataAsync adds a gdalinfo invocation before gdal_calc.py.
            runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments.Should().ContainInOrder("--type", "Float32");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_DisallowedExpression_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "__import__('os').system('id')"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("expression");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_ExpressionReferencesUndefinedBand_Fails()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "A+B"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("B");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_MissingExpression_Fails()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("expression");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_AggregateDecodedBytesExceedCeiling_FailsBeforeReachingTheCli()
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var scratch = GdalCli.NewScratch(ScratchSuite);
        // Each source decodes to 4 bytes (under the 6-byte ceiling), but the aggregate
        // exceeds it, so GdalCalcInputs must reject before the CLI is reached.
        var executor = new GdalRasterMapAlgebraJobExecutor(
            runner, GdalJobFactory.Options(scratch, maxArtifactBytes: 6), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", Sources("ABCD", "EFGH")),
                ("expression", "A+B"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("total");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [Theory]
    [InlineData("A + 1e")]       // trailing bare exponent
    [InlineData("1E + A")]       // leading bare exponent (not a valid numeric start)
    [InlineData("A * 2e")]       // bare exponent at end of expression
    public async Task MapAlgebra_ExpressionWithOrphanedExponent_FailsBeforeReachingTheCli(string expression)
    {
        var runner = FakeGdalCommandRunner.Failing(1, "n/a");
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", expression));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().NotBeNullOrEmpty();
            runner.Invocations.Should().BeEmpty("the CLI must never be reached for an invalid expression");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [Theory]
    [InlineData("A * 1e3")]      // valid: 1000
    [InlineData("A + 2E6")]      // valid: 2,000,000
    [InlineData("A * 1e10")]     // valid: multi-digit exponent
    public async Task MapAlgebra_ExpressionWithValidSciNotation_Succeeds(string expression)
    {
        var runner = SucceedingCalc(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", expression));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_MissingNativeDefaultDetection_FailsWithoutPublishing()
    {
        var runner = new FakeGdalCommandRunner((tool, _, _) => tool == "gdalinfo"
            ? new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson }
            : new GdalCommandResult { ExitCode = 1, StandardError = "missing native script" });
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job("raster.map-algebra", ("sources", RasterSources("raster-a")), ("expression", "A/2"));
            var context = new RecordingJobExecutionContext(job.OperationId);
            var result = await executor.ExecuteAsync(job, context, default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            context.Artifacts.Should().BeEmpty();
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [Theory]
    [InlineData("18446744073709551615")]
    [InlineData("-9223372036854775808")]
    public async Task MapAlgebra_NativeDefaultLiteral_IsNotRoundedThroughDouble(string literal)
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }
            if (tool == "python3")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = literal };
            }
            File.WriteAllBytes(args[^1], [1]);
            return new GdalCommandResult { ExitCode = 0 };
        });
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job("raster.map-algebra", ("sources", RasterSources("raster-a")), ("expression", "A+1"));
            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            var arguments = runner.Invocations.Single(i => i.Tool == "gdal_calc.py").Arguments;
            arguments.Should().Contain($"--NoDataValue={literal}");
            var expression = arguments.Single(a => a.StartsWith("--calc=", StringComparison.Ordinal));
            expression.Should().Contain($"nan={literal},posinf={literal},neginf={literal}");
            expression.Split("A+1", StringSplitOptions.None).Should().HaveCount(2,
                "the caller expression must be evaluated exactly once per block");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_UnsupportedNativeDefault_FailsWithoutInvokingCalculator()
    {
        // Pinned GDAL returns null defaults for Int64/UInt64; do not invent one.
        var runner = new FakeGdalCommandRunner((tool, _, _) => new GdalCommandResult
        {
            ExitCode = 0,
            StandardOutput = tool == "gdalinfo" ? FakeGdalCommandRunner.DefaultGdalInfoJson : "null",
        });
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job("raster.map-algebra", ("sources", RasterSources("raster-a")), ("expression", "A+1"));
            var context = new RecordingJobExecutionContext(job.OperationId);
            var result = await executor.ExecuteAsync(job, context, default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            context.Artifacts.Should().BeEmpty();
            runner.Invocations.Select(i => i.Tool).Should().NotContain("gdal_calc.py");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_ExplicitDataTypeCannotHoldNoData_ReturnsInvalidInputWithoutLaunchingCalc()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "A+1"),
                ("dataType", "Byte"),
                ("noData", "-9999"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("noData");
            runner.Invocations.Should().NotContain(i => i.Tool == "gdal_calc.py");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task MapAlgebra_ByteSourceWithoutExplicitDataTypeAndUnrepresentableNoData_ReturnsInvalidInputWithoutLaunchingCalc()
    {
        var runner = FakeGdalCommandRunner.Succeeding(Encoding.UTF8.GetBytes("ok"));
        var executor = NewExecutor(runner, out var scratch);
        try
        {
            var job = GdalJobFactory.Job(
                GdalRasterMapAlgebraJobExecutor.HandledProcessId,
                ("sources", RasterSources("raster-a")),
                ("expression", "A+1"),
                ("noData", "-9999"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.IsRetryable.Should().BeFalse();
            result.ErrorMessage.Should().Contain("noData");
            runner.Invocations.Should().NotContain(i => i.Tool == "gdal_calc.py");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static FakeGdalCommandRunner SucceedingCalc(byte[] output) => new((tool, args, _) =>
    {
        if (tool == "gdalinfo")
        {
            return new GdalCommandResult
            {
                ExitCode = 0,
                StandardOutput = """{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"Float32","block":[16,16],"noDataValue":-9999}]}""",
            };
        }
        File.WriteAllBytes(args[^1], output);
        return new GdalCommandResult { ExitCode = 0 };
    });

    private static GdalRasterMapAlgebraJobExecutor NewExecutor(IGdalCommandRunner runner, out string scratch)
    {
        scratch = GdalCli.NewScratch(ScratchSuite);
        return new GdalRasterMapAlgebraJobExecutor(
            runner, GdalJobFactory.Options(scratch), NullLogger<GdalRasterMapAlgebraJobExecutor>.Instance);
    }

    private static void CleanupScratch(string scratch) => GdalCli.CleanupScratch(scratch);
}
