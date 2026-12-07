// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ProjectedCrsMeasurementTests
{
    private const string MeasureUriPrefix = "data:application/json;base64,";
    private const string FeatureUriPrefix = "data:application/geo+json;base64,";
    private const double UsSurveyFootMeters = StatePlaneFeetTestTransform.UsSurveyFootMeters;
    private const double WebMercatorRadius = 6_378_137d;
    private const double OneAcreSideFeet = 208.71032557111304;

    private static readonly GeometryFactory Factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();

    [UnitTest]
    public async Task Area_GeodesicOnWebMercator_ReturnsGroundSquareMeters()
    {
        var square = Square(0, MercatorY(45), 1000 / Math.Cos(Math.PI / 4));

        var measure = await RunMeasureAsync(CreateArea(), MeasureJob(GeometryAreaJobExecutor.HandledProcessId, square, ("srid", "3857"), ("geodesic", "true")));

        measure.Unit.Should().Be("square-meters");
        measure.Value.Should().BeApproximately(1_000_000, 5_000);
    }

    [UnitTest]
    public async Task Area_GeodesicOnStatePlaneFeet_ReturnsOneAcre()
    {
        var square = Square(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY, OneAcreSideFeet);

        var measure = await RunMeasureAsync(
            CreateArea(LocalStatePlaneFrame()),
            MeasureJob(GeometryAreaJobExecutor.HandledProcessId, square, ("srid", "2227"), ("geodesic", "true"), ("unit", "acres")));

        measure.Unit.Should().Be("acres");
        measure.Value.Should().BeApproximately(1.0, 0.005);
    }

    [UnitTest]
    public async Task Area_PlanarOnStatePlaneFeet_ConvertsFromSurveyFeet()
    {
        var square = Square(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY, OneAcreSideFeet);

        var measure = await RunMeasureAsync(
            CreateArea(),
            MeasureJob(GeometryAreaJobExecutor.HandledProcessId, square, ("srid", "2227"), ("unit", "acres")));

        measure.Unit.Should().Be("acres");
        measure.Value.Should().BeApproximately(1.0, 1e-4);
    }

    [UnitTest]
    public async Task Length_GeodesicOnWebMercator_ReturnsGroundMeters()
    {
        var y = MercatorY(45);
        var side = Factory.CreateLineString([new Coordinate(0, y), new Coordinate(1000 / Math.Cos(Math.PI / 4), y)]);

        var measure = await RunMeasureAsync(CreateLength(), MeasureJob(GeometryLengthJobExecutor.HandledProcessId, side, ("srid", "3857"), ("geodesic", "true")));

        measure.Unit.Should().Be("meters");
        measure.Value.Should().BeApproximately(1000, 5);
    }

    [UnitTest]
    public async Task Length_PlanarOnStatePlaneFeet_ReportsRequestedUnit()
    {
        var x = StatePlaneFeetTestTransform.OriginX;
        var y = StatePlaneFeetTestTransform.OriginY;
        var line = Factory.CreateLineString([new Coordinate(x, y), new Coordinate(x + (100 / UsSurveyFootMeters), y)]);

        var measure = await RunMeasureAsync(CreateLength(), MeasureJob(GeometryLengthJobExecutor.HandledProcessId, line, ("srid", "2227")));

        measure.Unit.Should().Be("meters");
        measure.Value.Should().BeApproximately(100, 1e-6);
    }

    [UnitTest]
    public async Task Buffer_GeodesicOnStatePlaneFeet_BuffersHundredMeters()
    {
        var point = Factory.CreatePoint(new Coordinate(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY));

        var buffered = await RunBufferAsync(
            CreateBuffer(LocalStatePlaneFrame()),
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "2227"), ("distance", "100"), ("geodesic", "true"), ("unit", "meters")));

        buffered.EnvelopeInternal.Width.Should().BeApproximately(2 * 100 / UsSurveyFootMeters, 2);
    }

    [UnitTest]
    public async Task Buffer_PlanarOnStatePlaneFeet_ConvertsMetersToSurveyFeet()
    {
        var point = Factory.CreatePoint(new Coordinate(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY));

        var buffered = await RunBufferAsync(
            CreateBuffer(),
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "2227"), ("distance", "100"), ("unit", "meters")));

        buffered.EnvelopeInternal.Width.Should().BeApproximately(2 * 100 / UsSurveyFootMeters, 1e-6);
    }

    [UnitTest]
    public async Task Buffer_GeodesicWithoutTransformForCrs_IsRejectedAsInvalidInput()
    {
        var point = Factory.CreatePoint(new Coordinate(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY));
        var context = Substitute.For<IJobExecutionContext>();

        var result = await CreateBuffer().ExecuteAsync(
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "2227"), ("distance", "100"), ("geodesic", "true")),
            context,
            CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("2227");
        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task Area_DefaultModeOnWebMercator_ReturnsGroundSquareMeters()
    {
        var square = Square(0, MercatorY(45), 1000 / Math.Cos(Math.PI / 4));

        var measure = await RunMeasureAsync(CreateArea(), MeasureJob(GeometryAreaJobExecutor.HandledProcessId, square, ("srid", "3857")));

        measure.Unit.Should().Be("square-meters");
        measure.Value.Should().BeApproximately(1_000_000, 10_000, "a 1 km ground square at 45N is about 1,000,000 m², not the 2,000,000 Mercator m² it spans");
    }

    [UnitTest]
    public async Task Length_DefaultModeOnWebMercator_ReturnsGroundMeters()
    {
        var y = MercatorY(45);
        var side = Factory.CreateLineString([new Coordinate(0, y), new Coordinate(1000 / Math.Cos(Math.PI / 4), y)]);

        var measure = await RunMeasureAsync(CreateLength(), MeasureJob(GeometryLengthJobExecutor.HandledProcessId, side, ("srid", "3857")));

        measure.Unit.Should().Be("meters");
        measure.Value.Should().BeApproximately(1000, 10);
    }

    [UnitTest]
    public async Task Buffer_FeetOnWebMercator_HasGeodesicRadius()
    {
        var center = GeodesicTestOracle.LonLatToWebMercator(-122, 45);
        var point = Factory.CreatePoint(new Coordinate(center.X, center.Y));

        var buffered = await RunBufferAsync(
            CreateBuffer(),
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "3857"), ("distance", "500"), ("unit", "feet")));

        GroundRadii(buffered, GeodesicTestOracle.WebMercatorToLonLat, (-122, 45))
            .Should().OnlyContain(radius => Math.Abs(radius - 152.4) <= 1.524, "500 ft is 152.4 m on the ground, not 152.4 Mercator units");
    }

    [UnitTest]
    public async Task Buffer_FeetOnGeographic_HasGeodesicRadius()
    {
        var point = Factory.CreatePoint(new Coordinate(-122, 45));

        var buffered = await RunBufferAsync(
            CreateBuffer(),
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "4326"), ("distance", "500"), ("unit", "feet")));

        GroundRadii(buffered, static (lon, lat) => (lon, lat), (-122, 45))
            .Should().OnlyContain(radius => Math.Abs(radius - 152.4) <= 1.524, "500 ft is 152.4 m, not 500 degrees");
    }

    [UnitTest]
    public async Task Buffer_DegreesOnGeographic_BuffersInDegrees()
    {
        var point = Factory.CreatePoint(new Coordinate(-122, 45));

        var buffered = await RunBufferAsync(
            CreateBuffer(),
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "4326"), ("distance", "0.5"), ("unit", "degrees")));

        buffered.EnvelopeInternal.Width.Should().BeApproximately(1.0, 1e-9);
    }

    [UnitTest]
    public async Task Buffer_DegreesOnProjected_IsRejectedAsInvalidInput()
    {
        var point = Factory.CreatePoint(new Coordinate(StatePlaneFeetTestTransform.OriginX, StatePlaneFeetTestTransform.OriginY));
        var context = Substitute.For<IJobExecutionContext>();

        var result = await CreateBuffer().ExecuteAsync(
            MeasureJob(GeometryBufferJobExecutor.HandledProcessId, point, ("srid", "2227"), ("distance", "1"), ("unit", "degrees")),
            context,
            CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("degrees");
        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    private static List<double> GroundRadii(
        Geometry buffered,
        Func<double, double, (double Lon, double Lat)> toGeodetic,
        (double Lon, double Lat) center)
        => buffered.Coordinates
            .Select(coordinate => GeodesicTestOracle.VincentyMeters(center, toGeodetic(coordinate.X, coordinate.Y)))
            .ToList();

    private static double MercatorY(double latitudeDegrees)
        => WebMercatorRadius * Math.Log(Math.Tan((Math.PI / 4) + (latitudeDegrees * Math.PI / 360)));

    private static Polygon Square(double minX, double minY, double side)
        => Factory.CreatePolygon(
        [
            new Coordinate(minX, minY),
            new Coordinate(minX + side, minY),
            new Coordinate(minX + side, minY + side),
            new Coordinate(minX, minY + side),
            new Coordinate(minX, minY),
        ]);

    private static CrsMeasurementFrame LocalStatePlaneFrame()
    {
        var services = new ServiceCollection()
            .AddSingleton<ICoordinateTransformService, StatePlaneFeetTestTransform>()
            .BuildServiceProvider();
        return new CrsMeasurementFrame(services.GetRequiredService<IServiceScopeFactory>());
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7),
        });
        return monitor;
    }

    private static GeometryAreaJobExecutor CreateArea(CrsMeasurementFrame? frame = null)
        => new(Options(), NullLogger<GeometryAreaJobExecutor>.Instance, frame);

    private static GeometryLengthJobExecutor CreateLength()
        => new(Options(), NullLogger<GeometryLengthJobExecutor>.Instance);

    private static GeometryBufferJobExecutor CreateBuffer(CrsMeasurementFrame? frame = null)
        => new(Options(), NullLogger<GeometryBufferJobExecutor>.Instance, frame);

    private static async Task<(double Value, string Unit)> RunMeasureAsync(IProcessExecutor executor, ExecutionJobRecord job)
    {
        var payload = await RunAsync(executor, job, MeasureUriPrefix);
        using var document = JsonDocument.Parse(payload);
        return (document.RootElement.GetProperty("value").GetDouble(), document.RootElement.GetProperty("unit").GetString()!);
    }

    private static async Task<Geometry> RunBufferAsync(IProcessExecutor executor, ExecutionJobRecord job)
    {
        var payload = await RunAsync(executor, job, FeatureUriPrefix);
        using var document = JsonDocument.Parse(payload);
        return new GeoJsonReader().Read<Geometry>(document.RootElement.GetProperty("geometry").GetRawText());
    }

    private static async Task<byte[]> RunAsync(IProcessExecutor executor, ExecutionJobRecord job, string uriPrefix)
    {
        var context = Substitute.For<IJobExecutionContext>();
        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        publishedUri.Should().StartWith(uriPrefix);
        return Convert.FromBase64String(publishedUri![uriPrefix.Length..]);
    }

    private static ExecutionJobRecord MeasureJob(string processId, Geometry geometry, params (string Name, string Value)[] inputs)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
            [prefix + "wkb"] = Convert.ToBase64String(new WKBWriter().Write(geometry)),
        };
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-projected-measure",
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
}
