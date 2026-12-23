// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.Execution.Expressions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GpTransformAndExpressionHardeningTests : ManagedExecutorTestBase
{
    [UnitTheory]
    [InlineData("FREQUENCY", "pop:sum")]
    [InlineData("zone", "pop:mean;pop:avg")]
    [InlineData("SUM_pop", "pop:sum")]
    public async Task StatisticsSummarize_DuplicateOrCollidingColumns_Fails(string caseFields, string statistics)
    {
        var input = BuildUri(Feature(Point(0, 0), ("zone", "a"), ("pop", 10), ("FREQUENCY", "x"), ("SUM_pop", 1)));

        var (status, _) = await RunAsync(
            new StatisticsSummarizeExecutor(Options()),
            StatisticsSummarizeExecutor.HandledProcessId,
            ("input", input),
            ("caseFields", caseFields),
            ("statistics", statistics));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task StatisticsSummarize_DuplicateCaseFields_ProducesSingleGroupColumn()
    {
        var input = BuildUri(
            Feature(Point(0, 0), ("zone", "a"), ("pop", 10)),
            Feature(Point(1, 0), ("zone", "a"), ("pop", 20)));

        var (status, uri) = await RunAsync(
            new StatisticsSummarizeExecutor(Options()),
            StatisticsSummarizeExecutor.HandledProcessId,
            ("input", input),
            ("caseFields", "zone,zone"),
            ("statistics", "pop:sum"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var row = ReadFeatures(uri!).Should().ContainSingle().Subject;
        row.Attributes.GetNames().Should().Equal("zone", "FREQUENCY", "SUM_pop");
        Convert.ToDouble(row.Attributes.GetOptionalValue("SUM_pop"), CultureInfo.InvariantCulture).Should().Be(30);
    }

    [UnitTest]
    public async Task Aggregate_DuplicateGroupBy_DeduplicatesWithoutThrowing()
    {
        var input = BuildUri(
            Feature(Point(0, 0), ("cat", "a"), ("val", 3)),
            Feature(Point(1, 0), ("cat", "a"), ("val", 7)));

        var (status, uri) = await RunAsync(
            new AggregateTransformExecutor(Options()),
            AggregateTransformExecutor.HandledProcessId,
            ("input", input),
            ("groupBy", "cat,cat"),
            ("aggregates", "val:sum:total"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var row = ReadFeatures(uri!).Should().ContainSingle().Subject;
        row.Attributes.GetNames().Should().Equal("cat", "total");
        Convert.ToDouble(row.Attributes.GetOptionalValue("total"), CultureInfo.InvariantCulture).Should().Be(10);
    }

    [UnitTheory]
    [InlineData("cat", "x:count;y:count")]
    [InlineData("cat", "val:sum:dup;val:max:dup")]
    [InlineData("cat", "val:sum:cat")]
    public async Task Aggregate_DuplicateOrCollidingAliases_Fails(string groupBy, string aggregates)
    {
        var input = BuildUri(Feature(Point(0, 0), ("cat", "a"), ("val", 3)));

        var (status, _) = await RunAsync(
            new AggregateTransformExecutor(Options()),
            AggregateTransformExecutor.HandledProcessId,
            ("input", input),
            ("groupBy", groupBy),
            ("aggregates", aggregates));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task AttributeRename_TargetAlreadyExists_FailsWithTransformInputError()
    {
        var input = BuildUri(Feature(Point(0, 0), ("a", 1), ("b", 2)));
        var record = GpGeometryAndLayerHardeningTests.CreateJob(
            AttributeRenameTransformExecutor.HandledProcessId,
            ("input", input),
            ("from", "a"),
            ("to", "b"));

        var result = await new AttributeRenameTransformExecutor(Options())
            .ExecuteAsync(record, GpGeometryAndLayerHardeningTests.CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("already exists");
    }

    [UnitTheory]
    [InlineData("substr(\"abcdef\", 1e20)", "")]
    [InlineData("substr(\"abcdef\", 0, 1e20)", "abcdef")]
    [InlineData("substr(\"abcdef\", -5, 2)", "ab")]
    [InlineData("round(3.14159, 1e20)", 3.14159)]
    public void ExpressionFunctions_LargeNumericArguments_ClampWithoutOverflow(string expr, object expected)
    {
        var result = ExpressionEngine.Evaluate(expr, new DictContext());

        if (expected is double expectedDouble)
        {
            Convert.ToDouble(result, CultureInfo.InvariantCulture).Should().BeApproximately(expectedDouble, 1e-12);
        }
        else
        {
            result.Should().Be(expected);
        }
    }

    [UnitTest]
    public void ExpressionFunctions_ToDate_HandlesLocalDateTimeAndIntegerEpochs()
    {
        var local = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local);
        var expectedUtc = new DateTimeOffset(local).ToUniversalTime();
        var epochMs = new DateTimeOffset(2024, 3, 20, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var context = new DictContext
        {
            ["localDt"] = local,
            ["epochLong"] = epochMs,
            ["epochInt"] = 86_400_000,
        };

        ExpressionEngine.Evaluate("parsedate(localDt)", context).Should().Be(expectedUtc);
        ExpressionEngine.Evaluate("year(epochLong)", context).Should().Be(2024.0);
        ExpressionEngine.Evaluate("month(epochLong)", context).Should().Be(3.0);
        ExpressionEngine.Evaluate("day(epochLong)", context).Should().Be(20.0);
        ExpressionEngine.Evaluate("year(epochInt)", context).Should().Be(1970.0);
    }

    [UnitTheory]
    [InlineData("invalid", "drop")]
    [InlineData("int", "explode")]
    public async Task AttributeCast_InvalidParametersOnEmptyStream_Fails(string to, string onError)
    {
        var empty = BuildUri();
        var record = GpGeometryAndLayerHardeningTests.CreateJob(
            AttributeCastTransformExecutor.HandledProcessId,
            ("input", empty),
            ("field", "v"),
            ("to", to),
            ("onError", onError));

        var result = await new AttributeCastTransformExecutor(Options())
            .ExecuteAsync(record, GpGeometryAndLayerHardeningTests.CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTheory]
    [InlineData("string")]
    [InlineData("int")]
    [InlineData("bool")]
    public async Task AttributeCast_ExplicitNullValue_PreservesNull(string to)
    {
        var input = BuildUri(Feature(Point(0, 0), ("v", null!)));

        var (status, uri) = await RunAsync(
            new AttributeCastTransformExecutor(Options()),
            AttributeCastTransformExecutor.HandledProcessId,
            ("input", input),
            ("field", "v"),
            ("to", to),
            ("onError", "drop"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var row = ReadFeatures(uri!).Should().ContainSingle().Subject;
        row.Attributes.Exists("v").Should().BeTrue();
        row.Attributes.GetOptionalValue("v").Should().BeNull();
    }

    private sealed class DictContext : Dictionary<string, object?>, IExpressionContext
    {
        public bool TryGetField(string name, out object? value) => TryGetValue(name, out value);
    }
}
