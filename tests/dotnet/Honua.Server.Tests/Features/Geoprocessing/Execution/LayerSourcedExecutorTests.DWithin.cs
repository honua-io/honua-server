// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class LayerSourcedExecutorTests
{
    private const double FeetPerMeter = 1 / StatePlaneFeetTestTransform.UsSurveyFootMeters;

    [UnitTest]
    public async Task SpatialJoin_DWithinOnStatePlaneFeetLayers_MeasuresMeters()
    {
        var originX = StatePlaneFeetTestTransform.OriginX;
        var originY = StatePlaneFeetTestTransform.OriginY;
        var source = new StatePlaneLayerSource(new Dictionary<int, (double X, double Y)[]>
        {
            [1] = [(originX, originY)],
            [2] = [(originX + (50 * FeetPerMeter), originY), (originX + (150 * FeetPerMeter), originY)],
        });

        var (status, uri, _) = await RunAsync(
            new LayerSpatialJoinExecutor(StatePlaneScopeFactory(source), Options(), NullLogger<LayerSpatialJoinExecutor>.Instance),
            LayerSpatialJoinExecutor.HandledProcessId,
            ("layerId", "1"), ("joinLayerId", "2"), ("predicate", "dwithin"), ("distance", "100"));

        status.Should().Be(ExecutionJobStatus.Succeeded, _lastErrorForAssertions);
        var joined = ReadFeatures(uri!).Should().ContainSingle().Subject;
        Convert.ToInt64(joined.Attributes[LayerSpatialJoinExecutor.JoinCountAttribute], CultureInfo.InvariantCulture)
            .Should().Be(1);
        joined.Geometry.Coordinate.X.Should().BeApproximately(originX, 1e-6);
    }

    [UnitTest]
    public async Task SpatialJoin_DWithinAtHighLatitude_MeasuresTheTrulyNearestMember()
    {
        const double latitude = 80;
        var hundredMetersEast = 100 / (111_320 * Math.Cos(latitude * Math.PI / 180));
        var twoHundredMetersNorth = 200 / 111_694.0;
        var joinMembers = string.Create(
            CultureInfo.InvariantCulture,
            $"[[{hundredMetersEast},{latitude}],[0,{latitude + twoHundredMetersNorth}]]");
        var source = new FakeTwoLayerDagFeatureSource(HonuaLayerSourceId, new Dictionary<int, IReadOnlyList<DagSourceFeature>>
        {
            [1] = [PointFeature(0, latitude)],
            [2] = [new DagSourceFeature
            {
                GeometryGeoJson = $$"""{"type":"MultiPoint","coordinates":{{joinMembers}}}""",
                Attributes = new Dictionary<string, object?>(),
            }],
        });

        var (status, uri, _) = await RunAsync(
            new LayerSpatialJoinExecutor(GeographicScopeFactory(source), Options(), NullLogger<LayerSpatialJoinExecutor>.Instance),
            LayerSpatialJoinExecutor.HandledProcessId,
            ("layerId", "1"), ("joinLayerId", "2"), ("predicate", "dwithin"), ("distance", "150"));

        status.Should().Be(ExecutionJobStatus.Succeeded, _lastErrorForAssertions);
        Convert.ToInt64(ReadFeatures(uri!).Should().ContainSingle().Subject.Attributes[LayerSpatialJoinExecutor.JoinCountAttribute], CultureInfo.InvariantCulture)
            .Should().Be(1, "the east member is about 100 m away even though the north member is nearer in degrees");
    }

    private static IServiceScopeFactory GeographicScopeFactory(IDagFeatureSource source)
    {
        var services = new ServiceCollection();
        services.AddSingleton(source);
        services.AddSingleton<IMetadataV2GraphProvider>(new FakeMetadataV2GraphProvider(layerId: 1, storageSrid: 4326));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static IServiceScopeFactory StatePlaneScopeFactory(IDagFeatureSource source)
    {
        var services = new ServiceCollection();
        services.AddSingleton(source);
        services.AddSingleton<ICoordinateTransformService, StatePlaneFeetTestTransform>();
        services.AddSingleton<IMetadataV2GraphProvider>(
            new FakeMetadataV2GraphProvider(layerId: 1, storageSrid: StatePlaneFeetTestTransform.Srid));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    // Serves each layer's points in State Plane feet, or in longitude/latitude when the read asks for EPSG:4326.
    private sealed class StatePlaneLayerSource(IReadOnlyDictionary<int, (double X, double Y)[]> pointsByLayer)
        : IDagFeatureSource
    {
        public string SourceId => HonuaLayerSourceId;

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var (x, y) in pointsByLayer[request.LayerId!.Value])
            {
                var (outX, outY) = request.OutputSrid == 4326 ? StatePlaneFeetTestTransform.ToGeodetic(x, y) : (x, y);
                yield return PointFeature(outX, outY);
            }

            await Task.CompletedTask;
        }
    }
}
