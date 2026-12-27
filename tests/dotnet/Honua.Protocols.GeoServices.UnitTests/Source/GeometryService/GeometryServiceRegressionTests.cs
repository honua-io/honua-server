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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
public sealed class GeometryServiceRegressionTests
{
    private const int FeetSrid = 2263;
    private const double FootMeters = 1200d / 3937d;
    private const string Line = """{"paths":[[[0,0],[10,0]]]}""";

    private readonly IGeometryOperationService _engine = Substitute.For<IGeometryOperationService>();

    [UnitTheory]
    [InlineData("geodesic", null, 1000 / FootMeters)]
    [InlineData("preserveShape", null, 1000 / FootMeters)]
    [InlineData("ground", null, 1000)]
    [InlineData("geodesic", "9001", 1000)]
    [Operation(Operations.Length)]
    public async Task Lengths_OnSpheroid_UsesProjectedCrsUnitsExceptForGround(
        string calculationType,
        string? lengthUnit,
        double expected)
    {
        _engine.ProjectManyAsync(default!, default, default)
            .ReturnsForAnyArgs(call => call.Arg<IReadOnlyList<byte[]>>());
        _engine.LengthManyAsync(default!, default, default)
            .ReturnsForAnyArgs([1000d]);

        var answer = await AnswerAsync(handler => handler.HandleLengthAsync, new()
        {
            ["polylines"] = $"[{Line}]",
            ["sr"] = FeetSrid.ToString(CultureInfo.InvariantCulture),
            ["calculationType"] = calculationType,
            ["lengthUnit"] = lengthUnit
        });

        answer.GetProperty("lengths")[0].GetDouble().Should().BeApproximately(expected, 1e-6);
    }

    [UnitTheory]
    [InlineData("31X AU 99999 99999")]
    [InlineData("31N AV 99999 99999")]
    [InlineData("31C AA 00000 00000")]
    [Operation(Operations.FromGeoCoordinateString)]
    public void FromMgrs_OutOfRangeOrWrongBand_ThrowsFormatException(string mgrs)
    {
        var act = () => MgrsConverter.FromMgrs(mgrs);

        act.Should().Throw<FormatException>();
    }

    [UnitTest]
    [Operation(Operations.Distance)]
    public async Task Distance_InfiniteResult_ReturnsBadRequest()
    {
        var answer = await AnswerAsync(handler => handler.HandleDistanceAsync, new()
        {
            ["geometry1"] = """{"x":1e308,"y":0}""",
            ["geometry2"] = """{"x":-1e308,"y":0}""",
            ["sr"] = "3857",
            ["distanceUnit"] = "esriMillimeters",
            ["calculationType"] = "planar"
        });

        answer.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Relation)]
    public void OverlayBudget_CheckCumulative_EnforcesRequestWidePairLimit()
    {
        var factory = new GeometryFactory();
        var gridA = BuildGrid(factory, 10);
        var gridB = BuildGrid(factory, 10);
        var perCall = Honua.Core.Geometries.OverlayCandidatePairs.Count([gridA, gridB], long.MaxValue);
        var budget = new GeometryServiceOverlayBudget(perCall);

        for (var i = 0; i < GeometryServiceOverlayBudget.OperationsPerRequest; i++)
        {
            budget.CheckCumulative(gridA, gridB);
        }

        var act = () => budget.CheckCumulative(gridA, gridB);
        act.Should().Throw<GeometryServiceLimitException>();
    }

    [UnitTest]
    [Operation(Operations.Relation)]
    public void OverlayBudget_CheckRequestVertices_EnforcesCumulativeVertexLimit()
    {
        var factory = new GeometryFactory();
        var line = factory.CreateLineString(
            Enumerable.Range(0, 60_000).Select(i => new Coordinate(i, 0)).ToArray());
        var budget = new GeometryServiceOverlayBudget(GeometryServiceOverlayBudget.PerOperationCeiling);

        budget.CheckRequestVertices([line]);
        var act = () => budget.CheckRequestVertices([line]);

        act.Should().Throw<GeometryServiceLimitException>();
    }

    [UnitTest]
    [Operation(Operations.Relation)]
    public void OverlayBudget_CheckCumulative_WhenCancelled_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var budget = new GeometryServiceOverlayBudget(1000, cts.Token);
        var point = new GeometryFactory().CreatePoint(new Coordinate(0, 0));

        var act = () => budget.CheckCumulative(point, point);

        act.Should().Throw<OperationCanceledException>();
    }

    private static MultiLineString BuildGrid(GeometryFactory factory, int count)
    {
        var lines = Enumerable.Range(0, count)
            .Select(i => factory.CreateLineString([new Coordinate(-1, i), new Coordinate(count, i)]))
            .Concat(Enumerable.Range(0, count)
                .Select(i => factory.CreateLineString([new Coordinate(i, -1), new Coordinate(i, count)])))
            .ToArray();
        return factory.CreateMultiLineString(lines);
    }

    private async Task<JsonElement> AnswerAsync(
        Func<GeometryServiceHandler, Func<HttpContext, CancellationToken, Task<IResult>>> operation,
        Dictionary<string, string?> parameters)
    {
        var registry = CreateRegistry();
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
        var handler = new GeometryServiceHandler(
            _engine,
            new GeometryConverter(),
            resolver,
            NullLogger<GeometryServiceHandler>.Instance);

        var result = await operation(handler)(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        using var document = JsonDocument.Parse(body.ToArray());
        return document.RootElement.Clone();
    }

    private static ICrsRegistry CreateRegistry()
    {
        var registry = Substitute.For<ICrsRegistry>();
        registry.IsSridSupportedAsync(default, default).ReturnsForAnyArgs(true);
        registry.ResolveBySridAsync(default, default).ReturnsForAnyArgs(call => CreateDefinition(call.Arg<int>()));
        return registry;
    }

    private static CrsDefinition CreateDefinition(int srid)
        => new($"EPSG:{srid}", srid, AxisOrder.EastNorth, srid is not (FeetSrid or 3857))
        {
            Wkt = srid == FeetSrid
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"PROJCS[\"feet\",GEOGCS[\"g\",UNIT[\"degree\",0.0174532925199433]],UNIT[\"US survey foot\",{FootMeters:R}]]")
                : null
        };
}
