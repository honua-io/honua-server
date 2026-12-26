// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

// The units, spatial references and calculation types that reach the geometry engine and the answer.
[Protocol(TestProtocols.GeometryService)]
public sealed class GeometryServiceAnswerTests
{
    private const int FeetSrid = 2225;
    private const double FootMeters = 1200d / 3937d;
    private const string Square = """{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}""";
    private const string Line = """{"paths":[[[20,0],[20,10]]]}""";

    private readonly IGeometryOperationService _engine = Substitute.For<IGeometryOperationService>();

    [UnitTheory]
    [InlineData("2225", null, 100 * FootMeters)]
    [InlineData("2225", "9001", 100)]
    [InlineData("4326", null, 100)]
    [Operation(Operations.Densify)]
    public async Task Densify_Geodesic_ReadsLengthInTheUnitOfAProjectedCrs(string sr, string? lengthUnit, double expectedMeters)
    {
        _engine.SegmentizeGeodesicAsync(default!, default, default, default).ReturnsForAnyArgs(call => (byte[])call.Args()[0]);

        await AnswerAsync(handler => handler.HandleDensifyAsync, new()
        {
            ["geometries"] = $"[{Square}]",
            ["sr"] = sr,
            ["geodesic"] = "true",
            ["maxSegmentLength"] = "100",
            ["lengthUnit"] = lengthUnit
        });

        var maxSegmentLength = (double)_engine.ReceivedCalls().Single().GetArguments()[2]!;
        maxSegmentLength.Should().BeApproximately(expectedMeters, 1e-9);
    }

    [UnitTheory]
    [InlineData("2225", null, 1000 / FootMeters)]
    [InlineData("2225", "9001", 1000)]
    [InlineData("4326", null, 1000)]
    [Operation(Operations.Distance)]
    public async Task Distance_Geodesic_AnswersInTheUnitOfAProjectedCrs(string sr, string? distanceUnit, double expected)
    {
        _engine.DistanceAsync(default!, default!, default, default).ReturnsForAnyArgs(1000d);

        var answer = await DistanceAsync(new() { ["sr"] = sr, ["geodesic"] = "true", ["distanceUnit"] = distanceUnit });

        answer.GetProperty("distance").GetDouble().Should().BeApproximately(expected, 1e-6);
    }

    [UnitTheory]
    [InlineData("geodesic", null, 1000 / FootMeters)]
    [InlineData("geodesic", "9001", 1000)]
    [InlineData("preserveShape", null, 1000 / FootMeters)]
    [InlineData("ground", null, 1000)]
    [Operation(Operations.Area)]
    public async Task AreasAndLengths_OnTheSpheroid_AnswersInTheCrsUnitExceptForGround(
        string calculationType, string? lengthUnit, double expectedLength)
    {
        _engine.ProjectManyAsync(default!, default, default).ReturnsForAnyArgs(call => call.Arg<IReadOnlyList<byte[]>>());
        _engine.AreaManyAsync(default!, default, default).ReturnsForAnyArgs([1000d]);
        _engine.LengthManyAsync(default!, default, default).ReturnsForAnyArgs([1000d]);

        var answer = await AnswerAsync(handler => handler.HandleAreaAsync, new()
        {
            ["polygons"] = $"[{Square}]",
            ["sr"] = "2225",
            ["calculationType"] = calculationType,
            ["lengthUnit"] = lengthUnit
        });

        var expectedArea = calculationType == "ground" ? 1000 : 1000 / (FootMeters * FootMeters);
        answer.GetProperty("areas")[0].GetDouble().Should().BeApproximately(expectedArea, 1e-6);
        answer.GetProperty("lengths")[0].GetDouble().Should().BeApproximately(expectedLength, 1e-6);
    }

    [UnitTheory]
    [InlineData("planar", 10)]
    [InlineData("geodesic", 1000)]
    [InlineData("preserveShape", 1000)]
    [InlineData("ground", 1000)]
    [Operation(Operations.Distance)]
    public async Task Distance_CalculationType_SelectsTheMeasurement(string calculationType, double expected)
    {
        _engine.DistanceAsync(default!, default!, default, default).ReturnsForAnyArgs(1000d);

        var answer = await DistanceAsync(new() { ["sr"] = "3857", ["calculationType"] = calculationType });

        answer.GetProperty("distance").GetDouble().Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.Distance)]
    public async Task Distance_PreserveShape_SamplesBothGeometriesInTheirCrs()
    {
        _engine.DistanceAsync(default!, default!, default, default).ReturnsForAnyArgs(1000d);

        await DistanceAsync(new() { ["sr"] = "4326", ["calculationType"] = "preserveShape" });

        var measured = _engine.ReceivedCalls().Single().GetArguments().OfType<byte[]>()
            .Select(wkb => new NetTopologySuite.IO.WKBReader().Read(wkb).NumPoints);
        measured.Should().OnlyContain(points => points > 100);
    }

    [UnitTest]
    [Operation(Operations.Distance)]
    public async Task Distance_PreserveShapeWithTooManySamplePairs_IsRefusedBeforeMeasuring()
    {
        const string WorldLines = """{"paths":[[[-180,0],[180,0]],[[-180,1],[180,1]]]}""";

        var answer = await DistanceAsync(new()
        {
            ["sr"] = "4326",
            ["geometry1"] = WorldLines,
            ["geometry2"] = WorldLines,
            ["calculationType"] = "preserveShape"
        });

        answer.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        _engine.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Distance)]
    public async Task Distance_UnknownCalculationType_IsRefused()
    {
        var answer = await DistanceAsync(new() { ["sr"] = "3857", ["calculationType"] = "nearest" });

        answer.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
    }

    [UnitTheory]
    [InlineData(null, 3857)]
    [InlineData("4326", 4326)]
    [Operation(Operations.Buffer)]
    public async Task Buffer_WithBufferSr_AnswersInBufferSrUnlessOutSrIsGiven(string? outSr, int expectedSrid)
    {
        static byte[] SameGeometry(NSubstitute.Core.CallInfo call) => (byte[])call.Args()[0];
        _engine.ProjectToBufferPlaneAsync(default!, default, default).ReturnsForAnyArgs(call => new BufferPlane(SameGeometry(call), 1d));
        _engine.BufferAsync(default!, default, default, default, default).ReturnsForAnyArgs(SameGeometry);
        _engine.ProjectAsync(default!, default, default, default(CancellationToken)).ReturnsForAnyArgs(SameGeometry);

        var answer = await AnswerAsync(handler => handler.HandleBufferAsync, new()
        {
            ["geometries"] = $"[{Square}]",
            ["inSR"] = "4326",
            ["bufferSR"] = "3857",
            ["outSR"] = outSr,
            ["distances"] = "5"
        });

        answer.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(expectedSrid);
    }

    [UnitTest]
    [Operation(Operations.FindTransformations)]
    public async Task FindTransformations_ReversedPair_ListsACompositeAppliedBackwards()
    {
        var answer = await FindTransformationsAsync("4269", "4267");

        var transformation = answer.GetProperty("transformations").EnumerateArray().Should().ContainSingle().Subject;
        transformation.TryGetProperty("wkid", out _).Should().BeFalse();
        var step = transformation.GetProperty("geoTransforms").EnumerateArray().Should().ContainSingle().Subject;
        step.GetProperty("wkid").GetInt32().Should().Be(1241);
        step.GetProperty("transformForward").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.FindTransformations)]
    public async Task FindTransformations_ForwardPair_ListsTheTransformationItself()
    {
        var answer = await FindTransformationsAsync("4267", "4269");

        var transformation = answer.GetProperty("transformations").EnumerateArray().Should().ContainSingle().Subject;
        transformation.GetProperty("wkid").GetInt32().Should().Be(1241);
        transformation.TryGetProperty("geoTransforms", out _).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(null, "[[-5,0],[0,0],[2,0],[6,0]]")]
    [InlineData("8", "[[0,0],[2,0],[6,0]]")]
    [InlineData("16", "[[-5,0],[0,0],[2,0]]")]
    [Operation(Operations.TrimExtend)]
    public async Task TrimExtend_ExtendHow_KeepsTheNamedEndFromBeingExtended(string? extendHow, string expectedPath)
    {
        var answer = await AnswerAsync(handler => handler.HandleTrimExtendAsync, new()
        {
            ["polylines"] = """[{"paths":[[[0,0],[2,0]]]}]""",
            ["trimExtendTo"] = """{"paths":[[[-5,-5],[-5,5],[6,5],[6,-5]]]}""",
            ["sr"] = "3857",
            ["extendHow"] = extendHow
        });

        answer.GetProperty("geometries")[0].GetProperty("paths")[0].GetRawText().Should().Be(expectedPath);
    }

    [UnitTest]
    [Operation(Operations.Distance)]
    public async Task Distance_MoreComparisonsThanARequestMayMake_IsRefusedNamingTheLimit()
    {
        const int vertices = 20_000;

        var answer = await DistanceAsync(new()
        {
            ["geometry1"] = $$"""{"rings":[[{{Positions(vertices, static angle => (Math.Cos(-angle), Math.Sin(-angle)))}},[1,0]]]}""",
            ["geometry2"] = $$"""{"points":[{{Positions(vertices, static angle => (0.9, 0.9 + (angle * 1e-3)))}}]}""",
            ["sr"] = "3857"
        });

        var error = answer.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
        error.GetRawText().Should().Contain("200000000 comparisons");
    }

    private static string Positions(int count, Func<double, (double X, double Y)> at)
        => string.Join(',', Enumerable.Range(0, count)
            .Select(i => at(2 * Math.PI * i / count))
            .Select(static point => string.Create(CultureInfo.InvariantCulture, $"[{point.X:R},{point.Y:R}]")));

    private Task<JsonElement> FindTransformationsAsync(string inSr, string outSr)
        => AnswerAsync(handler => handler.HandleFindTransformationsAsync, new() { ["inSR"] = inSr, ["outSR"] = outSr });

    private Task<JsonElement> DistanceAsync(Dictionary<string, string?> parameters)
    {
        parameters.TryAdd("geometry1", Square);
        parameters.TryAdd("geometry2", Line);
        return AnswerAsync(handler => handler.HandleDistanceAsync, parameters);
    }

    private async Task<JsonElement> AnswerAsync(
        Func<GeometryServiceHandler, Func<HttpContext, CancellationToken, Task<IResult>>> operation,
        Dictionary<string, string?> parameters)
    {
        var registry = Registry();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(registry)
            .AddSingleton<IDatumTransformationCatalog>(new GeoServicesDatumTransformationCatalog())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "GET";
        context.Request.Path = GeometryServiceTestContexts.GeometryServer + "/operation";
        context.Request.Query = new QueryCollection(parameters
            .Where(parameter => parameter.Value is not null)
            .ToDictionary(parameter => parameter.Key, parameter => new StringValues(parameter.Value)));
        using var body = new MemoryStream();
        context.Response.Body = body;
        var resolver = new SpatialReferenceResolver(Substitute.For<ICrsDetectionService>(), registry);
        var handler = new GeometryServiceHandler(_engine, new GeometryConverter(), resolver, NullLogger<GeometryServiceHandler>.Instance);

        var result = await operation(handler)(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        using var document = JsonDocument.Parse(body.ToArray());
        return document.RootElement.Clone();
    }

    private static ICrsRegistry Registry()
    {
        var registry = Substitute.For<ICrsRegistry>();
        registry.IsSridSupportedAsync(default, default).ReturnsForAnyArgs(true);
        registry.ResolveBySridAsync(default, default).ReturnsForAnyArgs(call => Definition(call.Arg<int>()));
        return registry;
    }

    private static CrsDefinition? Definition(int srid)
        => new CrsDefinition($"EPSG:{srid}", srid, AxisOrder.EastNorth, srid is not (FeetSrid or 3857))
        {
            Wkt = srid == FeetSrid
                ? string.Create(CultureInfo.InvariantCulture, $"PROJCS[\"feet\",GEOGCS[\"g\",UNIT[\"degree\",0.0174532925199433]],UNIT[\"US survey foot\",{FootMeters:R}]]")
                : null
        };
}
