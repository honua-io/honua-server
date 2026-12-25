// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerMensurationLimitTests
{
    // Each edge between longitudes 0 and 179 on the equator takes 1,993 steps of 10 km.
    private const int LongEdgesWithinTheLimit = 250;
    private const int LongEdgesOverTheLimit = 252;

    private const int DetailedRingVertices = 40_000;

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeodesicArea_RandomPolygons_MatchTheSumOverDensifiedEdges()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 60; round++)
        {
            var centre = ((random.NextDouble() * 360) - 180, (random.NextDouble() * 120) - 60);
            var rings = new[] { Ring(random, centre, 12), Ring(random, centre, 2), Ring(random, (centre.Item1 + 40, centre.Item2), 3) };

            var area = ImageServerMensurationMath.GeodesicPolygonAreaSquareMeters(rings, Budget());

            area.Should().Be(DensifiedRingArea(rings[0]) - DensifiedRingArea(rings[1]) + DensifiedRingArea(rings[2]));
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeodesicArea_BoundaryAtTheLimit_IsMeasured()
        => ImageServerMensurationMath.GeodesicRingAreaSquareMeters(LongEdges(LongEdgesWithinTheLimit), Budget())
            .Should().BeGreaterThanOrEqualTo(0);

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeodesicArea_BoundaryOverTheLimit_IsRefused()
    {
        var measure = () => ImageServerMensurationMath.GeodesicRingAreaSquareMeters(LongEdges(LongEdgesOverTheLimit), Budget());

        measure.Should().Throw<MensurationLimitException>().WithMessage("*at most 500000 steps of up to 10 km*");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeodesicArea_DetailedCoastline_FitsTheLimit()
    {
        // 50,000 vertices around a country about 2,000 km across.
        var coast = Circle(50_000, 10);

        ImageServerMensurationMath.GeodesicRingAreaSquareMeters(coast, Budget()).Should().BeGreaterThan(3e12);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GeodesicPolygonArea_RingsTimesFirstRingVertices_AreLimited()
        => AssertRingsAreLimited(static rings => ImageServerMensurationMath.GeodesicPolygonAreaSquareMeters(rings, Budget()));

    [UnitTest]
    [Operation(Operations.Query)]
    public void PlanarPolygonArea_RingsTimesFirstRingVertices_AreLimited()
        => AssertRingsAreLimited(static rings => ImageServerMensurationMath.PlanarPolygonAreaSquareMeters(rings, Budget()));

    [UnitTest]
    [Operation(Operations.Query)]
    public Task Measure_AreaOfABoundaryOverTheLimit_AnswersBadRequestNamingTheLimit()
        => AssertRefusedAsync(ImageServerMeasureHandler.OperationAreaAndPerimeter, [LongEdges(LongEdgesOverTheLimit)], "500000 steps");

    [UnitTest]
    [Operation(Operations.Query)]
    public Task Measure_CentroidOfTooManyRings_AnswersBadRequestNamingTheLimit()
        => AssertRefusedAsync(
            ImageServerMeasureHandler.OperationCentroid,
            PolygonWithIslands((MensurationBudget.MaxRingVertexChecks / DetailedRingVertices) + 1),
            "at most 100000000");

    private static async Task AssertRefusedAsync(string operation, (double X, double Y)[][] rings, string limit)
    {
        var (context, result) = await MeasureAsync(CreateHandler(4326), operation, rings);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var body = new StreamReader(context.Response.Body, leaveOpen: true);
        (await body.ReadToEndAsync()).Should().Contain(limit);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task Measure_ManyRings_AreTransformedTogether()
    {
        var transforms = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012 // NSubstitute setup for a ValueTask-returning member.
        transforms.TransformPointsAsync(Arg.Any<double[]>(), Arg.Any<double[]>(), 32618, 4326, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));
#pragma warning restore CA2012
        var rings = Enumerable.Range(0, 50).Select(i => Circle(8, 1 + i)).ToArray();

        var (context, result) = await MeasureAsync(
            CreateHandler(32618, transforms), ImageServerMeasureHandler.OperationAreaAndPerimeter, rings);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        await transforms.Received(1).TransformPointsAsync(
            Arg.Is<double[]>(xs => xs.Length == rings.Sum(ring => ring.Length + 1)),
            Arg.Any<double[]>(), 32618, 4326, Arg.Any<CancellationToken>());
    }

    private static MensurationBudget Budget() => new(CancellationToken.None);

    private static ImageServerMeasureHandler CreateHandler(int srid, ICoordinateTransformService? transforms = null)
        => new(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid),
            NullLogger<ImageServerMeasureHandler>.Instance,
            transformService: transforms);

    private static async Task<(HttpContext Context, IResult Result)> MeasureAsync(
        ImageServerMeasureHandler handler,
        string operation,
        IReadOnlyList<(double X, double Y)[]> rings)
    {
        var context = ImageServerMeasureHandlerRegressionTests.CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = operation,
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = $$"""{"rings":[{{string.Join(',', rings.Select(ToJson))}}]}"""
        };
        return (context, await handler.MeasureAsync(context, 1, values, CancellationToken.None));
    }

    private static string ToJson((double X, double Y)[] ring)
        => $"[{string.Join(',', ring.Append(ring[0]).Select(static point =>
            string.Create(CultureInfo.InvariantCulture, $"[{point.X:R},{point.Y:R}]")))}]";

    private static (double X, double Y)[] LongEdges(int count)
        => [.. Enumerable.Range(0, count).Select(i => (i % 2 == 0 ? 0d : 179d, 0d))];

    private static (double X, double Y)[] Circle(int vertices, double radius)
        => [.. Enumerable.Range(0, vertices).Select(i =>
            (radius * Math.Cos(2 * Math.PI * i / vertices), radius * Math.Sin(2 * Math.PI * i / vertices)))];

    private static (double X, double Y)[][] PolygonWithIslands(int islands)
        => [Circle(DetailedRingVertices, 10), .. Enumerable.Range(0, islands).Select(_ => Circle(3, 0.01))];

    private static (double X, double Y)[] Ring(Random random, (double X, double Y) centre, double radius)
    {
        var vertices = 4 + random.Next(20);
        return [.. Enumerable.Range(0, vertices).Select(i =>
        {
            var reach = radius * (0.6 + (0.4 * random.NextDouble()));
            var angle = 2 * Math.PI * i / vertices;
            return (centre.X + (reach * Math.Cos(angle)), centre.Y + (reach * Math.Sin(angle)));
        })];
    }

    // Every point is placed on an equal-area plane first and the area of the resulting ring taken after.
    private static double DensifiedRingArea((double X, double Y)[] ring)
    {
        var origin = (Lon: ring.Average(static point => point.X), Lat: ring.Average(static point => point.Y));
        var plane = new List<(double X, double Y)>();
        for (var i = 0; i < ring.Length; i++)
        {
            var (start, end) = (ring[i], ring[(i + 1) % ring.Length]);
            var length = Wgs84Vincenty.DistanceMeters(start.X, start.Y, end.X, end.Y);
            var bearing = Wgs84Vincenty.InitialBearingDegrees(start.X, start.Y, end.X, end.Y);
            var steps = Math.Max(1, (int)Math.Ceiling(length / 10_000d));
            for (var step = 0; step < steps; step++)
            {
                var point = step == 0 ? start : Wgs84Vincenty.Direct(start.X, start.Y, bearing, length * step / steps);
                var azimuth = Wgs84Vincenty.InitialBearingDegrees(origin.Lon, origin.Lat, point.Item1, point.Item2) * Math.PI / 180d;
                var distance = Wgs84Vincenty.DistanceMeters(origin.Lon, origin.Lat, point.Item1, point.Item2);
                var rho = 2d * ImageServerMensurationMath.AuthalicEarthRadiusMeters
                    * Math.Sin(Math.Min(distance / (2d * ImageServerMensurationMath.AuthalicEarthRadiusMeters), Math.PI / 2d));
                plane.Add((rho * Math.Sin(azimuth), rho * Math.Cos(azimuth)));
            }
        }

        return ImageServerMensurationMath.PlanarRingAreaSquareMeters(plane);
    }

    private static void AssertRingsAreLimited(Func<IReadOnlyList<IReadOnlyList<(double, double)>>, double> measure)
    {
        var atLimit = PolygonWithIslands(MensurationBudget.MaxRingVertexChecks / DetailedRingVertices);
        var overLimit = PolygonWithIslands((MensurationBudget.MaxRingVertexChecks / DetailedRingVertices) + 1);

        measure(atLimit).Should().BeGreaterThan(0);
        FluentActions.Invoking(() => measure(overLimit))
            .Should().Throw<MensurationLimitException>().WithMessage("*may be at most 100000000*");
    }
}
