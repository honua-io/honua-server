// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;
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

// Every GeometryServer operation answers the sample requests below, each of their parameters missing, empty or
// malformed, and each failure of the geometry engine, with the status and body recorded in GeometryServiceRequestContract.txt, where
// an escaped quote is written plainly.
[Protocol(TestProtocols.GeometryService)]
public sealed partial class GeometryServiceRequestContractTests
{
    private const string Square = """{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}""";
    private const string OverlappingSquare = """{"rings":[[[5,5],[5,15],[15,15],[15,5],[5,5]]]}""";
    private const string CrossingLine = """{"paths":[[[-5,5],[15,5]]]}""";
    private const string BentLine = """{"paths":[[[-5,2],[5,8],[15,2]]]}""";
    private const string ShortLine = """{"paths":[[[0,0],[5,0]]]}""";
    private const string TrimLine = """{"paths":[[[10,-5],[10,5]]]}""";
    private const string Squares = $$"""{"geometryType":"esriGeometryPolygon","geometries":[{{Square}}]}""";

    private static readonly (string Name, Exception Failure)[] EngineFailures =
    [
        ("engine rejects the argument", new ArgumentException("rejected by the engine")),
        ("engine fails", new InvalidOperationException("engine detail that clients must not see")),
    ];

    // Requests that reach a limit, a rule or a branch that varying one parameter at a time does not.
    private static readonly (string Operation, string Name, Dictionary<string, string> Parameters)[] ParticularRequests =
    [
        ("buffer", "too many geometries times distances", new() { ["geometries"] = Repeated(Square, 2), ["distances"] = Repeated("5", 600) }),
        ("buffer", "geodesic in another bufferSR", new() { ["inSR"] = "4326", ["geodesic"] = "true" }),
        ("relation", "too many pairs", new() { ["geometries1"] = Repeated(Square, 400), ["geometries2"] = Repeated(Square, 400) }),
        ("relation", "relation pattern without its parameter", new() { ["relation"] = "esriGeometryRelationRelation" }),
        ("densify", "planar", new() { ["maxSegmentLength"] = "5", ["geodesic"] = "false" }),
        ("offset", "bevel ratio of one", new() { ["bevelRatio"] = "1" }),
        ("findTransformations", "all results", new() { ["numOfResults"] = "-1" }),
        ("findTransformations", "zero results", new() { ["numOfResults"] = "0" }),
        ("findTransformations", "negative results", new() { ["numOfResults"] = "-2" }),
        ("toGeoCoordinateString", "unknown conversion mode", new() { ["conversionMode"] = "unknown" }),
    ];

    private static readonly GeometryOperation[] GeometryOperations =
    [
        new("buffer", handler => handler.HandleBufferAsync,
            new() { ["geometries"] = Squares, ["inSR"] = "3857", ["distances"] = "5", ["outSR"] = "3857", ["bufferSR"] = "3857", ["unit"] = "9001" }),
        new("simplify", handler => handler.HandleSimplifyAsync, new() { ["geometries"] = Squares, ["sr"] = "4326" }),
        new("project", handler => handler.HandleProjectAsync,
            new() { ["geometries"] = Squares, ["inSR"] = "4326", ["outSR"] = "3857", ["transformForward"] = "true" }),
        new("union", handler => handler.HandleUnionAsync, new() { ["geometries"] = Squares, ["sr"] = "4326" }),
        new("intersect", handler => handler.HandleIntersectAsync, new() { ["geometries"] = Squares, ["geometry"] = OverlappingSquare, ["sr"] = "4326" }),
        new("clip", handler => handler.HandleClipAsync,
            new() { ["geometries"] = Squares, ["envelope"] = """{"xmin":0,"ymin":0,"xmax":5,"ymax":5}""", ["sr"] = "4326" }),
        new("difference", handler => handler.HandleDifferenceAsync, new() { ["geometries"] = Squares, ["geometry"] = OverlappingSquare, ["sr"] = "4326" }),
        new("area", handler => handler.HandleAreaAsync, new() { ["polygons"] = $"[{Square}]", ["sr"] = "4326", ["calculationType"] = "geodesic" }),
        new("length", handler => handler.HandleLengthAsync, new() { ["polylines"] = $"[{ShortLine}]", ["sr"] = "4326", ["calculationType"] = "geodesic" }),
        new("distance", handler => handler.HandleDistanceAsync, new() { ["geometry1"] = Square, ["geometry2"] = CrossingLine, ["sr"] = "4326", ["geodesic"] = "true" }),
        new("relation", handler => handler.HandleRelationAsync,
            new() { ["geometries1"] = Squares, ["geometries2"] = Squares, ["sr"] = "4326", ["relation"] = "esriGeometryRelationIntersection" }),
        new("densify", handler => handler.HandleDensifyAsync, new() { ["geometries"] = Squares, ["sr"] = "4326", ["maxSegmentLength"] = "500000", ["geodesic"] = "true" }),
        new("convexHull", handler => handler.HandleConvexHullAsync, new() { ["geometries"] = Squares, ["sr"] = "4326" }),
        new("generalize", handler => handler.HandleGeneralizeAsync,
            new() { ["geometries"] = Squares, ["sr"] = "4326", ["maxDeviation"] = "1", ["deviationUnit"] = "9001" }),
        new("labelPoints", handler => handler.HandleLabelPointsAsync, new() { ["polygons"] = $"[{Square}]", ["sr"] = "4326" }),
        new("cut", handler => handler.HandleCutAsync, new() { ["target"] = Squares, ["cutter"] = CrossingLine, ["sr"] = "4326" }),
        new("trimExtend", handler => handler.HandleTrimExtendAsync,
            new() { ["polylines"] = $"[{ShortLine}]", ["trimExtendTo"] = TrimLine, ["sr"] = "4326", ["extendHow"] = "0" }),
        new("offset", handler => handler.HandleOffsetAsync,
            new() { ["geometries"] = Squares, ["sr"] = "4326", ["offsetDistance"] = "1", ["offsetUnit"] = "9001", ["offsetHow"] = "esriGeometryOffsetMitered", ["bevelRatio"] = "10" }),
        new("autoComplete", handler => handler.HandleAutoCompleteAsync, new() { ["polygons"] = $"[{Square}]", ["polylines"] = $"[{BentLine}]", ["sr"] = "4326" }),
        new("reshape", handler => handler.HandleReshapeAsync, new() { ["target"] = Square, ["reshaper"] = BentLine, ["sr"] = "4326" }),
        new("findTransformations", handler => handler.HandleFindTransformationsAsync,
            new() { ["inSR"] = "4326", ["outSR"] = "3857", ["numOfResults"] = "1", ["extentOfInterest"] = """{"xmin":0,"ymin":0,"xmax":5,"ymax":5}""" }),
        new("toGeoCoordinateString", handler => handler.HandleToGeoCoordinateStringAsync,
            new() { ["sr"] = "3857", ["coordinates"] = "[[10,20]]", ["conversionType"] = "MGRS", ["numOfDigits"] = "5" }),
        new("fromGeoCoordinateString", handler => handler.HandleFromGeoCoordinateStringAsync,
            new() { ["sr"] = "3857", ["strings"] = """["32QPH0000000000"]""", ["conversionType"] = "MGRS" }),
    ];

    [UnitTest]
    public async Task EveryOperation_AnswersEachRequestAsRecorded()
    {
        var answers = new List<string>();
        foreach (var operation in GeometryOperations)
        {
            foreach (var (name, parameters) in RequestsFor(operation))
            {
                answers.Add($"{operation.Name} | {name} | {await AnswerAsync(operation, parameters, WorkingEngine())}");
            }

            foreach (var (name, failure) in EngineFailures)
            {
                var engine = FailingEngine(failure);
                var answer = await AnswerAsync(operation, operation.Parameters, engine);
                if (engine.ReceivedCalls().Any())
                {
                    answers.Add($"{operation.Name} | {name} | {answer}");
                }
            }
        }

        var recorded = await RecordedAnswersAsync();
        answers.Except(recorded).Should().BeEmpty("each answer must be one of the recorded ones");
        answers.Should().Equal(recorded);
    }

    private static IEnumerable<(string Name, Dictionary<string, string> Parameters)> RequestsFor(GeometryOperation operation)
    {
        yield return ("valid", operation.Parameters);
        yield return ("no parameters", []);
        yield return ("unsupported format", With(operation.Parameters, "f", "xml"));
        foreach (var parameter in operation.Parameters.Keys)
        {
            yield return ($"{parameter} missing", operation.Parameters.Where(entry => entry.Key != parameter).ToDictionary());
            yield return ($"{parameter} blank", With(operation.Parameters, parameter, " "));
            yield return ($"{parameter} empty array", With(operation.Parameters, parameter, "[]"));
            yield return ($"{parameter} malformed", With(operation.Parameters, parameter, "{?"));
            yield return ($"{parameter} oversized number", With(operation.Parameters, parameter, "1e308"));
        }

        foreach (var particular in ParticularRequests.Where(particular => particular.Operation == operation.Name))
        {
            yield return (particular.Name, operation.Parameters.Concat(particular.Parameters).GroupBy(entry => entry.Key).ToDictionary(entries => entries.Key, entries => entries.Last().Value));
        }
    }

    private static string Repeated(string value, int count)
        => $"[{string.Join(',', Enumerable.Repeat(value, count))}]";

    private static Dictionary<string, string> With(Dictionary<string, string> parameters, string name, string value)
        => new(parameters) { [name] = value };

    private static async Task<string> AnswerAsync(GeometryOperation operation, Dictionary<string, string> parameters, IGeometryOperationService engine)
    {
        var registry = CrsRegistry();
        var handler = new GeometryServiceHandler(
            engine,
            new GeometryConverter(),
            new SpatialReferenceResolver(Substitute.For<ICrsDetectionService>(), registry),
            NullLogger<GeometryServiceHandler>.Instance);
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(registry)
            .AddSingleton(Substitute.For<IDatumTransformationCatalog>());
        await using var provider = services.BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = "GET";
        context.Request.Path = $"{GeometryServiceTestContexts.GeometryServer}/{operation.Name}";
        context.Request.Query = new QueryCollection(parameters.ToDictionary(entry => entry.Key, entry => new StringValues(entry.Value)));
        context.Response.Body = body;

        var result = await operation.Handle(handler)(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        return $"{context.Response.StatusCode} {PerRequestDetails().Replace(Encoding.UTF8.GetString(body.ToArray()), "").Replace("\\u0027", "'", StringComparison.Ordinal)}";
    }

    [GeneratedRegex(",?\"(CorrelationId|Timestamp): [^\"]*\"")]
    private static partial Regex PerRequestDetails();

    private static ICrsRegistry CrsRegistry()
    {
        var registry = Substitute.For<ICrsRegistry>();
        registry.IsSridSupportedAsync(Arg.Is<int>(srid => srid == 4326 || srid == 3857), Arg.Any<CancellationToken>()).Returns(true);
        registry.ResolveBySridAsync(4326, Arg.Any<CancellationToken>()).Returns(new CrsDefinition("EPSG:4326", 4326, AxisOrder.NorthEast, true));
        registry.ResolveBySridAsync(3857, Arg.Any<CancellationToken>()).Returns(new CrsDefinition("EPSG:3857", 3857, AxisOrder.EastNorth, false));
        return registry;
    }

    // Answers every call with its first geometry, or with a round number.
    private static IGeometryOperationService WorkingEngine()
        => Engine(call => call.Args()[0] is IEnumerable<byte[]> geometries ? geometries.First() : (byte[])call.Args()[0]!, () => 1000d);

    private static IGeometryOperationService FailingEngine(Exception failure)
        => Engine(_ => throw failure, () => throw failure);

    private static IGeometryOperationService Engine(Func<NSubstitute.Core.CallInfo, byte[]> geometry, Func<double> measure)
    {
        var engine = Substitute.For<IGeometryOperationService>();
        engine.ProjectToBufferPlaneAsync(default!, default, default).ReturnsForAnyArgs(call => new BufferPlane(geometry(call), 1d));
        engine.BufferAsync(default!, default, default, default, default).ReturnsForAnyArgs(geometry);
        engine.SimplifyAsync(default!, default, default, default).ReturnsForAnyArgs(geometry);
        engine.ProjectAsync(default!, default, default, default(CancellationToken)).ReturnsForAnyArgs(geometry);
        engine.ProjectAsync(default!, default, default, default(DatumTransformationSelection), default).ReturnsForAnyArgs(geometry);
        engine.ProjectManyAsync(default!, default, default, default).ReturnsForAnyArgs(call => EachItem(call, _ => geometry(call)));
        engine.MakeValidAsync(default!, default, default).ReturnsForAnyArgs(geometry);
        engine.UnionAsync(default!, default, default).ReturnsForAnyArgs(geometry);
        engine.IntersectAsync(default!, default!, default, default).ReturnsForAnyArgs(geometry);
        engine.ClipAsync(default!, default!, default, default).ReturnsForAnyArgs(geometry);
        engine.DifferenceAsync(default!, default!, default, default).ReturnsForAnyArgs(geometry);
        engine.SegmentizeGeodesicAsync(default!, default, default, default).ReturnsForAnyArgs(geometry);
        engine.AreaAsync(default!, default, default).ReturnsForAnyArgs(_ => measure());
        engine.LengthAsync(default!, default, default).ReturnsForAnyArgs(_ => measure());
        engine.AreaManyAsync(default!, default, default).ReturnsForAnyArgs(call => EachItem(call, _ => measure()));
        engine.LengthManyAsync(default!, default, default).ReturnsForAnyArgs(call => EachItem(call, _ => measure()));
        engine.DistanceAsync(default!, default!, default, default).ReturnsForAnyArgs(_ => measure());
        return engine;
    }

    private static IReadOnlyList<TResult> EachItem<TResult>(NSubstitute.Core.CallInfo call, Func<byte[], TResult> answer)
        => [.. call.ArgAt<IReadOnlyList<byte[]>>(0).Select(answer)];

    private static async Task<string[]> RecordedAnswersAsync()
    {
        await using var stream = typeof(GeometryServiceRequestContractTests).Assembly.GetManifestResourceStream("GeometryServiceRequestContract.txt")!;
        using var reader = new StreamReader(stream);
        return (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed record GeometryOperation(
        string Name,
        Func<GeometryServiceHandler, Func<HttpContext, CancellationToken, Task<IResult>>> Handle,
        Dictionary<string, string> Parameters);
}
