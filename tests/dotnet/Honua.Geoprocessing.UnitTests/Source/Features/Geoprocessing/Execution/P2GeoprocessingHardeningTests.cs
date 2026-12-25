// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.EnrichmentCatalog.Abstractions;
using Honua.Core.Features.EnrichmentCatalog.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class P2GeoprocessingHardeningTests : ManagedExecutorTestBase
{
    private const string HonuaLayerSourceId = "source.honua-layer";
    private const string DatasetId = "test-boundaries";
    private const int DatasetLayerId = 8;

    [UnitTest]
    public async Task AlignToInputSridAsync_MixedInputSrids_ThrowsTransformInputException()
    {
        var input = new FeatureCollection
        {
            Feature(PointIn(4326, 0, 0)),
            Feature(PointIn(3857, 100, 100)),
        };
        var overlay = new FeatureCollection { Feature(PointIn(4326, 0, 0)) };

        var act = () => OverlayExecutorSupport.AlignToInputSridAsync(overlay, input);

        (await act.Should().ThrowAsync<TransformInputException>())
            .Which.PublicMessage.Should().Contain("3857").And.Contain("4326");
    }

    [UnitTest]
    public async Task AlignToInputSridAsync_NonFastPathPair_UsesCoordinateTransformService()
    {
        ICoordinateTransformService transforms = new FixedCoordinateTransformService();
        await using var services = new ServiceCollection()
            .AddSingleton(transforms)
            .BuildServiceProvider();
        var frame = new CrsMeasurementFrame(services.GetRequiredService<IServiceScopeFactory>());
        var input = new FeatureCollection { Feature(PointIn(26904, 617_000, 2_355_000)) };
        var overlay = new FeatureCollection { Feature(PointIn(4326, -157.85, 21.30)) };

        await OverlayExecutorSupport.AlignToInputSridAsync(overlay, input, frame);

        var aligned = overlay[0].Geometry;
        aligned.SRID.Should().Be(26904);
        aligned.Coordinate.X.Should().Be(617_000);
        aligned.Coordinate.Y.Should().Be(2_355_000);
    }

    [UnitTest]
    public async Task Enrichment_AggregateCollidingWithOutputField_FailsWithCollisionError()
    {
        var error = await RunEnrichmentAndCaptureErrorAsync(
            ("outputFields", "SUM_pop"),
            ("aggregates", "pop:sum"));

        error.Should().Contain("collides");
    }

    [UnitTest]
    public async Task Enrichment_AggregateCollidingWithJoinCount_FailsWithCollisionError()
    {
        var error = await RunEnrichmentAndCaptureErrorAsync(
            ("outputFields", "name"),
            ("aggregates", "a:count;b:count"));

        error.Should().Contain("FREQUENCY");
    }

    [UnitTest]
    public async Task Enrichment_DefaultDatasetAttributeCollidingWithAggregate_FailsWithCollisionError()
    {
        var error = await RunEnrichmentAndCaptureErrorAsync(
            ("aggregates", "pop:sum"));

        error.Should().Contain("collides");
    }

    [UnitTest]
    public async Task ManagedBufferAggregate_GeodesicDistanceOverLimit_ReturnsInputLimitFailure()
    {
        var executor = new ManagedBufferAggregateExecutor(Options());
        var input = BuildUri(Feature(PointIn(4326, 0, 0)));
        var overLimit = (GeodesicGeometryOperations.MaxGeodesicBufferMeters + 1000).ToString(CultureInfo.InvariantCulture);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-limit");
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";

        var job = new ExecutionJobRecord
        {
            OperationId = "op-limit",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ManagedBufferAggregateExecutor.HandledProcessId,
                    [prefix + "input"] = input,
                    [prefix + "distance"] = overLimit,
                    [prefix + "unit"] = "meters",
                },
            },
        };

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("maximum supported physical limit");
    }

    private static Point PointIn(int srid, double x, double y)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid).CreatePoint(new Coordinate(x, y));

    private static async Task<string?> RunEnrichmentAndCaptureErrorAsync(params (string Name, string Value)[] inputs)
    {
        await using var services = CreateEnrichmentServices();
        var executor = new EnrichmentJobExecutor(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options(),
            NullLogger<EnrichmentJobExecutor>.Instance);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-enrich");

        var result = await executor.ExecuteAsync(BuildEnrichmentJob(inputs), context, CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Failed);
        return result.ErrorMessage;
    }

    private static ServiceProvider CreateEnrichmentServices()
    {
        var dataset = new EnrichmentDatasetDefinition(
            DatasetId,
            "Test Boundaries",
            "boundary",
            DatasetLayerId,
            "intersects",
            DistanceMeters: null,
            Attributes: ["name", "SUM_pop"],
            Attribution: "Test data (c) Honua",
            MinimumEdition: HonuaEdition.Pro,
            Source: "config");
        var resolver = Substitute.For<IEnrichmentDatasetResolver>();
        resolver.ResolveAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(dataset);

        var source = Substitute.For<IDagFeatureSource>();
        source.SourceId.Returns(HonuaLayerSourceId);

        var statusProvider = Substitute.For<ILicenseStatusProvider>();
        statusProvider.GetCurrentStatus().Returns(new LicenseStatus(HonuaEdition.Pro, true, null, "test"));

        return new ServiceCollection()
            .AddSingleton(resolver)
            .AddSingleton(source)
            .AddSingleton(statusProvider)
            .BuildServiceProvider();
    }

    private static ExecutionJobRecord BuildEnrichmentJob((string Name, string Value)[] inputs)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = EnrichmentJobExecutor.HandledProcessId,
            [prefix + "datasetId"] = DatasetId,
            [prefix + "layerId"] = "7",
            [prefix + "method"] = "intersects",
            [prefix + EnrichmentJobExecutor.AuthorizedDatasetLayerInput] =
                DatasetLayerId.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-enrich",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                Parameters = parameters,
            },
        };
    }

    private sealed class FixedCoordinateTransformService : ICoordinateTransformService
    {
        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX, double minY, double maxX, double maxY,
            int fromSrid, int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double MinX, double MinY, double MaxX, double MaxY)?>(null);

        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x, double y,
            int fromSrid, int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double X, double Y)?>(
                fromSrid == 4326 && toSrid == 26904 ? (617_000, 2_355_000) : null);
    }
}
