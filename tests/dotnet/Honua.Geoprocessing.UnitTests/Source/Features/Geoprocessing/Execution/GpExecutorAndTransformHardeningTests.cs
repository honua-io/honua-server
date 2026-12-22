// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.Execution.Expressions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GpExecutorAndTransformHardeningTests : ManagedExecutorTestBase
{
    [Theory]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(0, double.NegativeInfinity)]
    public void ReadBoundedWkb_NonFinitePointOrdinates_ReturnsInvalidWkb(double x, double y)
    {
        var wkb = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(x, y)));

        var decoded = GeometryExecutorSupport.DecodeWkbAndValidateSrid(wkb, 4326);

        decoded.IsValid.Should().BeFalse();
        decoded.FailureKind.Should().Be(WkbDecodeFailureKind.InvalidWkb);
        decoded.Error.Should().Contain("non-finite");
    }

    [UnitTest]
    public void ReadBoundedWkb_NonFiniteLineStringOrdinate_ReturnsInvalidWkb()
    {
        var line = new GeometryFactory().CreateLineString([new Coordinate(0, 0), new Coordinate(double.NaN, 1)]);
        var wkb = new WKBWriter().Write(line);

        var decoded = GeometryExecutorSupport.DecodeWkbAndValidateSrid(wkb, 4326);

        decoded.IsValid.Should().BeFalse();
        decoded.FailureKind.Should().Be(WkbDecodeFailureKind.InvalidWkb);
        decoded.Error.Should().Contain("non-finite");
    }

    [UnitTest]
    public async Task CrsMeasurementFrame_NonWgs84GeographicSrid_ReprojectsInsteadOfUsingRawCoordinates()
    {
        var frame = new CrsMeasurementFrame();
        var polygon = new GeometryFactory().ToGeometry(new Envelope(0, 1, 0, 1));
        polygon.SRID = 4267;
        var request = new MeasureRequest
        {
            Geometry = polygon,
            Inputs = new MeasuredGeometryInputs
            {
                WkbBytes = [],
                Srid = 4267,
                Mode = MeasurementMode.Geodesic,
                Unit = "square-meters",
                MetersPerUnit = 1.0,
            },
            Measure = GeometryMeasure.Area,
        };

        var outcome = await frame.MeasureAsync(request, CancellationToken.None);

        outcome.Error.Should().Contain("cannot be transformed to geographic coordinates");
    }

    [UnitTest]
    public async Task GeometryBuffer_NonWgs84GeographicSrid_ReprojectsInsteadOfUsingRawCoordinates()
    {
        var wkb = Convert.ToBase64String(new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(-100, 40))));
        var executor = new GeometryBufferJobExecutor(Options(), NullLogger<GeometryBufferJobExecutor>.Instance);
        var record = CreateJob(
            GeometryBufferJobExecutor.HandledProcessId,
            ("wkb", wkb),
            ("srid", "4267"),
            ("distance", "100"),
            ("geodesic", "true"));

        var result = await executor.ExecuteAsync(record, CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("cannot be transformed");
    }

    [Theory]
    [InlineData("kilometers", 1000.0)]
    [InlineData("meters", 1.0)]
    public async Task CrsMeasurementFrame_PlanarGeographicLengthWithExplicitUnit_ReturnsError(string unit, double metersPerUnit)
    {
        var frame = new CrsMeasurementFrame();
        var line = new GeometryFactory().CreateLineString([new Coordinate(0, 0), new Coordinate(1, 0)]);
        line.SRID = 4326;
        var request = new MeasureRequest
        {
            Geometry = line,
            Inputs = new MeasuredGeometryInputs
            {
                WkbBytes = [],
                Srid = 4326,
                Mode = MeasurementMode.Planar,
                Unit = unit,
                MetersPerUnit = metersPerUnit,
                HasExplicitUnit = true,
            },
            Measure = GeometryMeasure.Length,
        };

        var outcome = await frame.MeasureAsync(request, CancellationToken.None);

        outcome.Error.Should().Contain(unit).And.Contain("geodesic=true");
    }

    [UnitTest]
    public async Task CrsMeasurementFrame_PlanarGeographicAreaWithExplicitDefaultUnit_ReturnsError()
    {
        var frame = new CrsMeasurementFrame();
        var polygon = new GeometryFactory().ToGeometry(new Envelope(0, 1, 0, 1));
        polygon.SRID = 4326;
        var request = new MeasureRequest
        {
            Geometry = polygon,
            Inputs = new MeasuredGeometryInputs
            {
                WkbBytes = [],
                Srid = 4326,
                Mode = MeasurementMode.Planar,
                Unit = "square-meters",
                MetersPerUnit = 1.0,
                HasExplicitUnit = true,
            },
            Measure = GeometryMeasure.Area,
        };

        var outcome = await frame.MeasureAsync(request, CancellationToken.None);

        outcome.Error.Should().Contain("square-meters").And.Contain("geodesic=true");
    }

    [UnitTest]
    public async Task CrsMeasurementFrame_PlanarGeographicWithOmittedUnit_ReturnsCrsUnits()
    {
        var frame = new CrsMeasurementFrame();
        var line = new GeometryFactory().CreateLineString([new Coordinate(0, 0), new Coordinate(3, 0)]);
        line.SRID = 4326;
        var request = new MeasureRequest
        {
            Geometry = line,
            Inputs = new MeasuredGeometryInputs
            {
                WkbBytes = [],
                Srid = 4326,
                Mode = MeasurementMode.Planar,
                Unit = "meters",
                MetersPerUnit = 1.0,
                HasExplicitUnit = false,
            },
            Measure = GeometryMeasure.Length,
        };

        var outcome = await frame.MeasureAsync(request, CancellationToken.None);

        outcome.Error.Should().BeNull();
        outcome.Unit.Should().Be("input-crs-units");
        outcome.Value.Should().BeApproximately(3.0, 1e-9);
    }

    [Theory]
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

    [Theory]
    [InlineData("0")]
    [InlineData("-4326")]
    [InlineData("junk/4326")]
    [InlineData("foo:3857")]
    public async Task ManagedBufferAggregate_InvalidSourceCrs_Fails(string sourceCrs)
    {
        var input = BuildUri(Feature(Point(0, 0)));

        var (status, _) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", input),
            ("distance", "10"),
            ("sourceCrs", sourceCrs));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task ManagedBufferAggregate_MixedInputSridsWithSourceCrs_StillFails()
    {
        var f1 = Feature(new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(0, 0)));
        var f2 = Feature(new GeometryFactory(new PrecisionModel(), 3857).CreatePoint(new Coordinate(0, 0)));
        var uri = FeatureCollectionArtifact.BuildDataUri(
            FeatureCollectionArtifact.WriteFeatureCollection([f1, f2], "test"));
        var executor = new ManagedBufferAggregateExecutor(Options());
        var record = CreateJob(
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", uri),
            ("distance", "10"),
            ("sourceCrs", "EPSG:4326"));

        var result = await executor.ExecuteAsync(record, CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("mixes coordinate systems");
    }

    [UnitTest]
    public void LayerSourced_ToNtsFeature_CorruptGeoJson_ThrowsTransformInputException()
    {
        var bad = new DagSourceFeature
        {
            GeometryGeoJson = "{not-valid-json",
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal),
            Srid = 4326,
        };

        var act = () => LayerSourcedFeatureExecutor.ToNtsFeature(bad, GeoJsonArtifactCodec.CreateReader(4326));

        act.Should().Throw<TransformInputException>().WithMessage("*invalid GeoJSON geometry*");
    }

    [UnitTest]
    public async Task LayerSpatialJoin_DWithinWithUnresolvableSrid_FailsClosed()
    {
        var source = new StubLayerSource("source.honua-layer",
        [
            new DagSourceFeature
            {
                GeometryGeoJson = "{\"type\":\"Point\",\"coordinates\":[0,0]}",
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal),
                Srid = null,
            },
        ]);
        var services = new ServiceCollection()
            .AddSingleton<IDagFeatureSource>(source)
            .BuildServiceProvider();
        var executor = new LayerSpatialJoinExecutor(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options(),
            NullLogger<LayerSpatialJoinExecutor>.Instance);
        var record = CreateJob(
            LayerSpatialJoinExecutor.HandledProcessId,
            ("layerId", "1"),
            ("joinLayerId", "2"),
            ("predicate", "dwithin"),
            ("distance", "100"));

        var result = await executor.ExecuteAsync(record, CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("resolvable layer CRS");
    }

    [Theory]
    [InlineData("dissolve")]
    [InlineData("buffer-aggregate")]
    public async Task LayerExecutors_UnknownGroupByField_FailsSchemaValidation(string kind)
    {
        var source = new StubLayerSource("source.honua-layer", []);
        var snapshot = BuildLayerSnapshot(layerId: 10, fieldName: "STATEFP");
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var services = new ServiceCollection()
            .AddSingleton<IDagFeatureSource>(source)
            .AddSingleton(provider)
            .BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();

        JobExecutionResult result;
        if (kind == "dissolve")
        {
            var executor = new LayerDissolveExecutor(scopeFactory, Options(), NullLogger<LayerDissolveExecutor>.Instance);
            result = await executor.ExecuteAsync(
                CreateJob(LayerDissolveExecutor.HandledProcessId, ("layerId", "10"), ("groupByFields", "statefp")),
                CreateContext(),
                CancellationToken.None);
        }
        else
        {
            var executor = new LayerBufferAggregateExecutor(scopeFactory, Options(), NullLogger<LayerBufferAggregateExecutor>.Instance);
            result = await executor.ExecuteAsync(
                CreateJob(
                    LayerBufferAggregateExecutor.HandledProcessId,
                    ("layerId", "10"),
                    ("distance", "10"),
                    ("groupByFields", "statefp")),
                CreateContext(),
                CancellationToken.None);
        }

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("groupByFields").And.Contain("statefp").And.Contain("STATEFP");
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

    [Theory]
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
        var record = CreateJob(
            AttributeRenameTransformExecutor.HandledProcessId,
            ("input", input),
            ("from", "a"),
            ("to", "b"));

        var result = await new AttributeRenameTransformExecutor(Options())
            .ExecuteAsync(record, CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("already exists");
    }

    [Theory]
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

    [Theory]
    [InlineData("invalid", "drop")]
    [InlineData("int", "explode")]
    public async Task AttributeCast_InvalidParametersOnEmptyStream_Fails(string to, string onError)
    {
        var empty = BuildUri();
        var record = CreateJob(
            AttributeCastTransformExecutor.HandledProcessId,
            ("input", empty),
            ("field", "v"),
            ("to", to),
            ("onError", onError));

        var result = await new AttributeCastTransformExecutor(Options())
            .ExecuteAsync(record, CreateContext(), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [Theory]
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

    private static ExecutionJobRecord CreateJob(string processId, params (string Name, string Value)[] inputs)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
        };
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-hardening",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters,
            },
        };
    }

    private static IJobExecutionContext CreateContext()
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-hardening");
        return context;
    }

    private static MetadataV2GraphSnapshot BuildLayerSnapshot(int layerId, string fieldName)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "test" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "layer" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            SchemaFields = [new MetadataV2Field { Name = fieldName }],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "pub" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = 0,
            IsPrimary = true,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = layerId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Services = [service],
            Resources = [resource],
            Publications = [publication],
            StorageBindings = [storageBinding],
        };
        return new MetadataV2GraphSnapshot(graph, "\"test\"", DateTimeOffset.UnixEpoch);
    }

    private sealed class DictContext : Dictionary<string, object?>, IExpressionContext
    {
        public bool TryGetField(string name, out object? value) => TryGetValue(name, out value);
    }

    private sealed class StubLayerSource(string sourceId, IReadOnlyList<DagSourceFeature> features) : IDagFeatureSource
    {
        public string SourceId => sourceId;

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var feature in features)
            {
                yield return feature;
            }

            await Task.CompletedTask;
        }
    }
}
