// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.Execution.Expressions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests;

public sealed class AuditFixPlatform_GeoprocessingTests
{
    private static readonly GeometryFactory GeometryFactory4326 = new(new PrecisionModel(), 4326);

    [UnitTest]
    public async Task JOB04_ManagedHotSpotExecutor_ComputesStableVarianceForLargeOffsetsAndRejectsNonFinite()
    {
        var nonFiniteFeature = new Feature(
            GeometryFactory4326.CreatePoint(new Coordinate(0, 0)),
            new AttributesTable { { "v", double.NaN } });
        StatisticsSupport.TryReadNumeric(nonFiniteFeature, "v", out _).Should().BeFalse();

        var infFeature = new Feature(
            GeometryFactory4326.CreatePoint(new Coordinate(0, 0)),
            new AttributesTable { { "v", double.PositiveInfinity } });
        StatisticsSupport.TryReadNumeric(infFeature, "v", out _).Should().BeFalse();

        var strNanFeature = new Feature(
            GeometryFactory4326.CreatePoint(new Coordinate(0, 0)),
            new AttributesTable { { "v", "NaN" } });
        StatisticsSupport.TryReadNumeric(strNanFeature, "v", out _).Should().BeFalse();

        var features = new List<IFeature>
        {
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(0, 0)), new AttributesTable { { "v", 1e9 + 1.0 } }),
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(10, 0)), new AttributesTable { { "v", 1e9 + 2.0 } }),
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(20, 0)), new AttributesTable { { "v", 1e9 + 3.0 } }),
        };

        var (result, output) = await ExecuteTransformAsync(
            new ManagedHotSpotExecutor(CreateOptions()),
            ManagedHotSpotExecutor.HandledProcessId,
            features,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["field"] = "v",
                ["distanceBand"] = "5",
            });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        output.Should().HaveCount(3);
        var z0 = Convert.ToDouble(output[0].Attributes[ManagedHotSpotExecutor.ZScoreAttribute], CultureInfo.InvariantCulture);
        var z2 = Convert.ToDouble(output[2].Attributes[ManagedHotSpotExecutor.ZScoreAttribute], CultureInfo.InvariantCulture);
        z0.Should().BeLessThan(-0.5);
        z2.Should().BeGreaterThan(0.5);
    }

    [UnitTest]
    public void JOB05_ExpressionFunctions_CapsStringGrowthInReplaceConcatAndPlus()
    {
        var context = new DictionaryExpressionContext(new Dictionary<string, object?>
        {
            ["s"] = "a",
            ["big"] = new string('x', 40_000),
        });

        // Exponential replace blowup: 1 -> 16 -> 256 -> 4096 -> 65536 -> 1048576
        var blowup = "replace(replace(replace(replace(replace(s, 'a', 'aaaaaaaaaaaaaaaa'), 'a', 'aaaaaaaaaaaaaaaa'), 'a', 'aaaaaaaaaaaaaaaa'), 'a', 'aaaaaaaaaaaaaaaa'), 'a', 'aaaaaaaaaaaaaaaa')";
        var replaceAct = () => ExpressionEngine.Evaluate(blowup, context);
        replaceAct.Should().Throw<ExpressionEvaluationException>()
            .WithMessage("*maximum output length*");

        var concatAct = () => ExpressionEngine.Evaluate("concat(big, big)", context);
        concatAct.Should().Throw<ExpressionEvaluationException>()
            .WithMessage("*maximum output length*");

        var plusAct = () => ExpressionEngine.Evaluate("big + big", context);
        plusAct.Should().Throw<ExpressionEvaluationException>()
            .WithMessage("*maximum output length*");
    }

    [UnitTest]
    public void JOB08_SinkFeatureEncoderAndExternalPostgisSink_DoNotAllowUserBatchIdOverwrite()
    {
        var feature = new Feature(
            GeometryFactory4326.CreatePoint(new Coordinate(1, 2)),
            new AttributesTable
            {
                { SinkFeatureEncoder.BatchIdPropertyKey, "attacker-batch" },
                { "name", "parcel-1" },
            });

        var encoded1 = SinkFeatureEncoder.BuildAttributesJson(feature, "real-batch-123");
        using (var doc = JsonDocument.Parse(encoded1))
        {
            doc.RootElement.GetProperty(SinkFeatureEncoder.BatchIdPropertyKey).GetString()
                .Should().Be("real-batch-123");
            doc.RootElement.GetProperty("name").GetString().Should().Be("parcel-1");
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        var encoded2 = ExternalPostgisSinkExecutor.BuildAttributesJson(writer, buffer, feature, "real-batch-456");
        using (var doc = JsonDocument.Parse(encoded2))
        {
            doc.RootElement.GetProperty(ExternalPostgisSinkExecutor.BatchIdPropertyKey).GetString()
                .Should().Be("real-batch-456");
            doc.RootElement.GetProperty("name").GetString().Should().Be("parcel-1");
        }
    }

    [UnitTest]
    public async Task JOB09_DedupAggregatePivot_DistinguishExplicitNullFromEmptyString()
    {
        var features = new List<IFeature>
        {
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(0, 0)), new AttributesTable { { "k", null }, { "p", "col" }, { "v", 1 } }),
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(1, 1)), new AttributesTable { { "k", string.Empty }, { "p", "col" }, { "v", 2 } }),
        };

        var (dedupResult, dedupOutput) = await ExecuteTransformAsync(
            new DedupTransformExecutor(CreateOptions()),
            DedupTransformExecutor.HandledProcessId,
            features,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["keys"] = "k" });
        dedupResult.Status.Should().Be(ExecutionJobStatus.Succeeded);
        dedupOutput.Should().HaveCount(2);

        var (aggResult, aggOutput) = await ExecuteTransformAsync(
            new AggregateTransformExecutor(CreateOptions()),
            AggregateTransformExecutor.HandledProcessId,
            features,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["groupBy"] = "k", ["stats"] = "count:c" });
        aggResult.Status.Should().Be(ExecutionJobStatus.Succeeded);
        aggOutput.Should().HaveCount(2);

        var (pivotResult, pivotOutput) = await ExecuteTransformAsync(
            new PivotTransformExecutor(CreateOptions()),
            PivotTransformExecutor.HandledProcessId,
            features,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["groupBy"] = "k",
                ["pivotField"] = "p",
                ["valueField"] = "v",
            });
        pivotResult.Status.Should().Be(ExecutionJobStatus.Succeeded);
        pivotOutput.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task JOB11_AttributeFilterTransformExecutor_RejectsNaNInOrderedNumericComparisons()
    {
        var features = new List<IFeature>
        {
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(0, 0)), new AttributesTable { { "score", "NaN" } }),
            new Feature(GeometryFactory4326.CreatePoint(new Coordinate(1, 1)), new AttributesTable { { "score", 5.0 } }),
        };

        foreach (var op in new[] { "lt", "lte", "gt", "gte" })
        {
            var (res, matched) = await ExecuteTransformAsync(
                new AttributeFilterTransformExecutor(CreateOptions()),
                AttributeFilterTransformExecutor.HandledProcessId,
                features,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["field"] = "score",
                    ["op"] = op,
                    ["value"] = "10",
                });

            res.Status.Should().Be(ExecutionJobStatus.Succeeded);
            matched.Any(f => string.Equals(Convert.ToString(f.Attributes["score"], CultureInfo.InvariantCulture), "NaN", StringComparison.Ordinal))
                .Should().BeFalse($"operator '{op}' must not match NaN");
        }

        // Also ensure NaN on the filter value side never matches any feature.
        var (rhsNan, rhsMatched) = await ExecuteTransformAsync(
            new AttributeFilterTransformExecutor(CreateOptions()),
            AttributeFilterTransformExecutor.HandledProcessId,
            features,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["field"] = "score",
                ["op"] = "gt",
                ["value"] = "NaN",
            });
        rhsNan.Status.Should().Be(ExecutionJobStatus.Succeeded);
        rhsMatched.Should().BeEmpty();
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> CreateOptions()
    {
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return options;
    }

    private static async Task<(JobExecutionResult Result, List<IFeature> Output)> ExecuteTransformAsync(
        FeatureCollectionTransformExecutor executor,
        string processId,
        List<IFeature> features,
        Dictionary<string, string> extraParams)
    {
        var geoJsonBytes = BoundedArtifactWriter.WriteFeatureCollection(features, processId, 1024 * 1024, CancellationToken.None);
        var dataUri = "data:application/geo+json;base64," + Convert.ToBase64String(geoJsonBytes);

        var stepPrefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            [stepPrefix + "input"] = dataUri,
        };
        foreach (var (key, value) in extraParams)
        {
            parameters[stepPrefix + key] = value;
        }

        var job = new ExecutionJobRecord
        {
            OperationId = $"test-{Guid.NewGuid():N}",
            Status = ExecutionJobStatus.Running,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = processId,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                Parameters = parameters,
            },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        string? publishedArtifact = null;
        var context = Substitute.For<IJobExecutionContext>();
        context.PublishArtifactAsync(Arg.Do<string>(r => publishedArtifact = r), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);
        var output = new List<IFeature>();
        if (result.Status == ExecutionJobStatus.Succeeded && !string.IsNullOrWhiteSpace(publishedArtifact))
        {
            FeatureStreamArtifact.TryOpenRead(publishedArtifact, out var err, out var stream, 1024 * 1024).Should().BeTrue(err);
            await foreach (var feature in stream!)
            {
                output.Add(feature);
            }
        }

        return (result, output);
    }

    private sealed class DictionaryExpressionContext(Dictionary<string, object?> values) : IExpressionContext
    {
        public bool TryGetField(string name, out object? value) => values.TryGetValue(name, out value);
    }
}
