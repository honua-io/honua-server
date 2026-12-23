// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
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
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GpGeometryAndLayerHardeningTests : ManagedExecutorTestBase
{
    [UnitTheory]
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

    [UnitTheory]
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

    [UnitTheory]
    [InlineData(GeometryLengthJobExecutor.HandledProcessId, "input-crs-units")]
    [InlineData(GeometryAreaJobExecutor.HandledProcessId, "input-crs-units-squared")]
    public async Task GeometryMeasure_GeographicSridWithOnlyCatalogDefaults_ReportsCrsUnits(string processId, string expectedUnit)
    {
        var result = await MeasureUnitSquareWithCatalogDefaultsAsync(processId);

        result.Job.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Job.ErrorMessage);
        Encoding.UTF8.GetString(Convert.FromBase64String(result.Uri![(result.Uri!.IndexOf(',', StringComparison.Ordinal) + 1)..]))
            .Should().Contain($"\"{expectedUnit}\"");
    }

    [UnitTheory]
    [InlineData(GeometryLengthJobExecutor.HandledProcessId, "meters")]
    [InlineData(GeometryAreaJobExecutor.HandledProcessId, "square-meters")]
    public async Task GeometryMeasure_GeographicSridWithRequestedLinearUnit_IsRefused(string processId, string unit)
    {
        var result = await MeasureUnitSquareWithCatalogDefaultsAsync(processId, ("unit", unit));

        result.Job.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Job.ErrorMessage.Should().Contain("geodesic=true");
    }

    [UnitTheory]
    [InlineData("surface.slope")]
    [InlineData("surface.hillshade")]
    public void SurfaceProcess_ZFactor_DeclaresNoDefaultSoTheCrsScaleApplies(string processId)
        => new BuiltInProcessCatalog().GetProcess(processId)!.Parameters
            .Single(parameter => parameter.Name == "zFactor").DefaultValue.Should().BeNull();

    // Clients such as a WPS Execute submit every default the catalog declares alongside the caller's own inputs.
    private static async Task<(JobExecutionResult Job, string? Uri)> MeasureUnitSquareWithCatalogDefaultsAsync(
        string processId, params (string Name, string Value)[] callerInputs)
    {
        var polygon = new GeometryFactory(new PrecisionModel(), 4326).ToGeometry(new Envelope(0, 1, 0, 1));
        var inputs = new BuiltInProcessCatalog().GetProcess(processId)!.Parameters
            .Where(parameter => parameter.DefaultValue is not null)
            .ToDictionary(parameter => parameter.Name, parameter => parameter.DefaultValue!, StringComparer.Ordinal);
        inputs["wkb"] = Convert.ToBase64String(new WKBWriter().Write(polygon));
        inputs["srid"] = "4326";
        foreach (var (name, value) in callerInputs)
        {
            inputs[name] = value;
        }

        IProcessExecutor executor = processId == GeometryLengthJobExecutor.HandledProcessId
            ? new GeometryLengthJobExecutor(Options(), NullLogger<GeometryLengthJobExecutor>.Instance)
            : new GeometryAreaJobExecutor(Options(), NullLogger<GeometryAreaJobExecutor>.Instance);
        string? uri = null;
        var context = CreateContext();
        context.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => uri = call.ArgAt<string>(0));
        var result = await executor.ExecuteAsync(
            CreateJob(processId, inputs.Select(input => (input.Key, input.Value)).ToArray()), context, CancellationToken.None);
        return (result, uri);
    }

    [UnitTheory]
    [InlineData(4167)]
    [InlineData(4171)]
    [InlineData(4490)]
    [InlineData(4612)]
    [InlineData(4619)]
    [InlineData(4674)]
    [InlineData(4979)]
    [InlineData(6668)]
    [InlineData(7844)]
    public async Task CrsMeasurementFrame_GeographicSridAlignedWithWgs84_MeasuresWithoutATransformService(int srid)
    {
        var expected = await MeasureGeodesicLengthAsync(4326);

        var outcome = await MeasureGeodesicLengthAsync(srid);

        outcome.Error.Should().BeNull();
        outcome.Value.Should().BeApproximately(expected.Value, 1e-6);
    }

    [UnitTheory]
    [InlineData(4674, ExecutionJobStatus.Succeeded)]
    [InlineData(7844, ExecutionJobStatus.Succeeded)]
    [InlineData(4267, ExecutionJobStatus.Failed)]
    [InlineData(4618, ExecutionJobStatus.Failed)]
    public async Task GeometryBuffer_GeographicSridWithoutATransformService_NeedsADatumAlignedWithWgs84(
        int srid, ExecutionJobStatus expected)
    {
        var (status, _) = await RunAsync(
            new GeometryBufferJobExecutor(Options(), NullLogger<GeometryBufferJobExecutor>.Instance),
            GeometryBufferJobExecutor.HandledProcessId,
            ("wkb", Convert.ToBase64String(new WKBWriter().Write(new Point(-47.9, -15.8)))),
            ("srid", srid.ToString(CultureInfo.InvariantCulture)),
            ("distance", "100"),
            ("geodesic", "true"));

        status.Should().Be(expected);
    }

    private static ValueTask<MeasureOutcome> MeasureGeodesicLengthAsync(int srid)
    {
        var line = new GeometryFactory(new PrecisionModel(), srid).CreateLineString([new Coordinate(-48, -16), new Coordinate(-47, -15)]);
        return new CrsMeasurementFrame().MeasureAsync(
            new MeasureRequest
            {
                Geometry = line,
                Inputs = new MeasuredGeometryInputs
                {
                    WkbBytes = [],
                    Srid = srid,
                    Mode = MeasurementMode.Geodesic,
                    Unit = "meters",
                    MetersPerUnit = 1.0,
                },
                Measure = GeometryMeasure.Length,
            },
            CancellationToken.None);
    }

    [UnitTheory]
    [InlineData("4326")]
    [InlineData("EPSG:4326")]
    [InlineData("urn:ogc:def:crs:EPSG::4326")]
    [InlineData("urn:ogc:def:crs:EPSG:6.9:4326")]
    [InlineData("urn:x-ogc:def:crs:EPSG::4326")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/4326")]
    [InlineData("https://www.opengis.net/def/crs/EPSG/9.9.1/4326")]
    [InlineData("CRS84")]
    public async Task ManagedBufferAggregate_StandardSourceCrsIdentifier_IsAccepted(string sourceCrs)
    {
        var result = await new ManagedBufferAggregateExecutor(Options()).ExecuteAsync(
            CreateJob(
                ManagedBufferAggregateExecutor.HandledProcessId,
                ("input", BuildUri(Feature(Point(0, 0)))),
                ("distance", "10"),
                ("sourceCrs", sourceCrs)),
            CreateContext(),
            CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("-4326")]
    [InlineData("junk/4326")]
    [InlineData("foo:3857")]
    [InlineData("EPSG:43260x")]
    [InlineData("urn:ogc:def:crs:OTHER::4326")]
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

    [UnitTheory]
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

    internal static ExecutionJobRecord CreateJob(string processId, params (string Name, string Value)[] inputs)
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

    internal static IJobExecutionContext CreateContext()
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
