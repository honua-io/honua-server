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
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

// A request with many items answers what one request per item would answer, in a few database calls.
[Protocol(TestProtocols.GeometryService)]
public sealed class GeometryServiceMultiItemRequestTests
{
    private const int ItemCount = 250;
    private const int Batches = 3;
    private const int ProjectedSrid = 32631;
    private const double UnprojectableX = 777_777;

    private readonly RecordingGeometryOperationService _database = new();

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task Lengths_ManyItems_AnswerInOrderInFewDatabaseCalls()
    {
        var response = await SendLengthsAsync(Enumerable.Range(1, ItemCount).Select(Line));

        Numbers(response, "lengths").Should().Equal(Enumerable.Range(1, ItemCount).Select(static item => (double)item));
        _database.Calls.Should().Be(2 * Batches);
    }

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task PreserveShapeLengths_ManyItems_AnswerInOrderInFewDatabaseCalls()
    {
        var response = await SendLengthsAsync(Enumerable.Range(1, ItemCount).Select(Line), "preserveShape");

        var lengths = Numbers(response, "lengths");
        lengths.Should().HaveCount(ItemCount).And.BeInAscendingOrder();
        _database.Calls.Should().Be(2 * Batches);
    }

    [UnitTest]
    [Operation(Operations.Area)]
    public async Task AreasAndLengths_ManyItems_AnswerInOrderInFewDatabaseCalls()
    {
        var response = await SendAreasAsync(Enumerable.Range(1, ItemCount).Select(Square));

        Numbers(response, "areas").Should().Equal(Enumerable.Range(1, ItemCount).Select(static item => (double)item * item));
        Numbers(response, "lengths").Should().Equal(Enumerable.Range(1, ItemCount).Select(static item => 4d * item));
        _database.Calls.Should().Be(3 * Batches);
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public async Task ToGeoCoordinateString_ManyItems_AnswerAsSingleItemsInFewDatabaseCalls()
    {
        var coordinates = Enumerable.Range(1, ItemCount).Select(static item => $"[{item % 80},{item % 60}]").ToArray();
        var expected = new List<string?>();
        foreach (var coordinate in coordinates.Take(5))
        {
            expected.AddRange(Strings(await SendToGridAsync([coordinate])));
        }

        _database.Reset();

        var response = await SendToGridAsync(coordinates);

        Strings(response).Should().HaveCount(ItemCount).And.StartWith(expected);
        _database.Calls.Should().Be(Batches);
    }

    [UnitTest]
    [Operation(Operations.FromGeoCoordinateString)]
    public async Task FromGeoCoordinateString_ManyItems_AnswerInOrderInFewDatabaseCalls()
    {
        var points = Enumerable.Range(1, ItemCount).Select(static item => (X: item % 80, Y: item % 60)).ToArray();
        var gridReferences = Strings(await SendToGridAsync(points.Select(static point => $"[{point.X},{point.Y}]")));
        _database.Reset();

        var response = await SendFromGridAsync(gridReferences);

        var coordinates = response.Body.GetProperty("coordinates").EnumerateArray()
            .Select(static pair => (X: (int)Math.Round(pair[0].GetDouble()), Y: (int)Math.Round(pair[1].GetDouble())));
        coordinates.Should().Equal(points);
        _database.Calls.Should().Be(Batches);
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(150)]
    [InlineData(ItemCount - 1)]
    [Operation(Operations.Length)]
    public async Task Lengths_OneItemFailsInTheDatabase_AnswerAsThatItemAlone(int failingItem)
    {
        var lines = Enumerable.Range(1, ItemCount).Select(Line).ToArray();
        lines[failingItem] = UnprojectableLine;
        var alone = await SendLengthsAsync([UnprojectableLine]);

        var together = await SendLengthsAsync(lines);

        alone.Status.Should().Be(StatusCodes.Status500InternalServerError);
        together.Status.Should().Be(alone.Status);
        ErrorDetail(together).Should().Be(ErrorDetail(alone));
    }

    [UnitTheory]
    [InlineData(10, 20, StatusCodes.Status400BadRequest)]
    [InlineData(20, 10, StatusCodes.Status500InternalServerError)]
    [Operation(Operations.Length)]
    public async Task PreserveShapeLengths_TwoItemsFailDifferently_AnswerTheFirstFailure(
        int tooManyVerticesItem,
        int unprojectableItem,
        int expectedStatus)
    {
        var lines = Enumerable.Range(1, ItemCount).Select(Line).ToArray();
        lines[tooManyVerticesItem] = """{"paths":[[[0,0],[1e12,0]]]}""";
        lines[unprojectableItem] = UnprojectableLine;

        var response = await SendLengthsAsync(lines, "preserveShape");

        response.Status.Should().Be(expectedStatus);
    }

    [UnitTheory]
    [InlineData(10, 20, StatusCodes.Status400BadRequest)]
    [InlineData(20, 10, StatusCodes.Status500InternalServerError)]
    [Operation(Operations.ToGeoCoordinateString)]
    public async Task ToGeoCoordinateString_TwoItemsFailDifferently_AnswerTheFirstFailure(
        int outOfRangeItem,
        int unprojectableItem,
        int expectedStatus)
    {
        var coordinates = Enumerable.Repeat("[3,45]", ItemCount).ToArray();
        coordinates[outOfRangeItem] = "[3,95]";
        coordinates[unprojectableItem] = $"[{UnprojectableX.ToString(CultureInfo.InvariantCulture)},45]";

        var response = await SendToGridAsync(coordinates);

        response.Status.Should().Be(expectedStatus);
    }

    [UnitTheory]
    [InlineData(10, 20, StatusCodes.Status400BadRequest)]
    [InlineData(20, 10, StatusCodes.Status500InternalServerError)]
    [Operation(Operations.FromGeoCoordinateString)]
    public async Task FromGeoCoordinateString_MalformedAndUnprojectableItems_AnswerTheFirstFailure(
        int malformedItem,
        int unprojectableItem,
        int expectedStatus)
    {
        var gridReferences = Enumerable.Repeat<string?>("31TDK0000000000", ItemCount).ToArray();
        gridReferences[malformedItem] = "not a grid reference";
        gridReferences[unprojectableItem] = "18TWL8395907350";
        _database.RefusesWesternHemisphere = true;

        var response = await SendFromGridAsync(gridReferences);

        response.Status.Should().Be(expectedStatus);
    }

    private static string Line(int length)
        => string.Create(CultureInfo.InvariantCulture, $$"""{"paths":[[[0,0],[{{length}},0]]]}""");

    private static string UnprojectableLine
        => string.Create(CultureInfo.InvariantCulture, $$"""{"paths":[[[{{UnprojectableX}},0],[0,0]]]}""");

    private static string Square(int side)
        => string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"rings":[[[0,0],[0,{{side}}],[{{side}},{{side}}],[{{side}},0],[0,0]]]}""");

    private Task<Response> SendLengthsAsync(IEnumerable<string> lines, string calculationType = "geodesic")
        => SendAsync(
            static (handler, context) => handler.HandleLengthAsync(context, CancellationToken.None),
            ("polylines", $"[{string.Join(',', lines)}]"),
            ("calculationType", calculationType));

    private Task<Response> SendAreasAsync(IEnumerable<string> polygons)
        => SendAsync(
            static (handler, context) => handler.HandleAreaAsync(context, CancellationToken.None),
            ("polygons", $"[{string.Join(',', polygons)}]"),
            ("calculationType", "geodesic"));

    private Task<Response> SendToGridAsync(IEnumerable<string> coordinates)
        => SendAsync(
            static (handler, context) => handler.HandleToGeoCoordinateStringAsync(context, CancellationToken.None),
            ("coordinates", $"[{string.Join(',', coordinates)}]"),
            ("conversionType", "MGRS"));

    private Task<Response> SendFromGridAsync(IEnumerable<string?> gridReferences)
        => SendAsync(
            static (handler, context) => handler.HandleFromGeoCoordinateStringAsync(context, CancellationToken.None),
            ("strings", JsonSerializer.Serialize(gridReferences)),
            ("conversionType", "MGRS"));

    private async Task<Response> SendAsync(
        Func<GeometryServiceHandler, HttpContext, Task<IResult>> operation,
        params (string Name, string Value)[] parameters)
    {
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        crsRegistry.ResolveBySridAsync(ProjectedSrid, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition($"EPSG:{ProjectedSrid}", ProjectedSrid, AxisOrder.EastNorth, false));
        await using var services = new ServiceCollection().AddLogging().AddSingleton(crsRegistry).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "GET";
        context.Request.Query = new QueryCollection(parameters
            .Append(("f", "json"))
            .Append(("sr", ProjectedSrid.ToString(CultureInfo.InvariantCulture)))
            .ToDictionary(static pair => pair.Item1, static pair => new StringValues(pair.Item2)));
        using var body = new MemoryStream();
        context.Response.Body = body;
        var handler = new GeometryServiceHandler(
            _database,
            new GeometryConverter(),
            new SpatialReferenceResolver(Substitute.For<ICrsDetectionService>(), crsRegistry),
            NullLogger<GeometryServiceHandler>.Instance);

        await (await operation(handler, context)).ExecuteAsync(context);

        using var document = JsonDocument.Parse(body.ToArray());
        var root = document.RootElement.Clone();
        var status = root.TryGetProperty("error", out var error)
            ? error.GetProperty("code").GetInt32()
            : context.Response.StatusCode;
        return new Response(status, root);
    }

    private static string? ErrorDetail(Response response)
        => response.Body.GetProperty("detail").GetString();

    private static double[] Numbers(Response response, string property)
        => response.Body.GetProperty(property).EnumerateArray().Select(static value => value.GetDouble()).ToArray();

    private static string?[] Strings(Response response)
        => response.Body.GetProperty("strings").EnumerateArray().Select(static value => value.GetString()).ToArray();

    private sealed record Response(int Status, JsonElement Body);

    // Projection keeps coordinates and lengths and areas are planar, so every answer is known.
    private sealed class RecordingGeometryOperationService : IGeometryOperationService
    {
        public int Calls { get; private set; }

        public bool RefusesWesternHemisphere { get; set; }

        public void Reset() => Calls = 0;

        public Task<byte[]> ProjectAsync(byte[] wkb, int fromSrid, int toSrid, CancellationToken ct = default)
            => Answer(() => Project(wkb));

        public Task<IReadOnlyList<byte[]>> ProjectManyAsync(
            IReadOnlyList<byte[]> wkbs, int fromSrid, int toSrid, CancellationToken ct = default)
            => Answer<IReadOnlyList<byte[]>>(() => wkbs.Select(Project).ToArray());

        public Task<double> AreaAsync(byte[] wkb, int srid, CancellationToken ct = default)
            => Answer(() => Read(wkb).Area);

        public Task<IReadOnlyList<double>> AreaManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
            => Answer<IReadOnlyList<double>>(() => wkbs.Select(static wkb => Read(wkb).Area).ToArray());

        public Task<double> LengthAsync(byte[] wkb, int srid, CancellationToken ct = default)
            => Answer(() => Read(wkb).Length);

        public Task<IReadOnlyList<double>> LengthManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
            => Answer<IReadOnlyList<double>>(() => wkbs.Select(static wkb => Read(wkb).Length).ToArray());

        public Task<byte[]> BufferAsync(byte[] wkb, int srid, double distance, bool geodesic, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> SimplifyAsync(byte[] wkb, double tolerance, bool preserveTopology, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> MakeValidAsync(byte[] wkb, int srid, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> UnionAsync(byte[][] wkbs, int srid, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> IntersectAsync(byte[] targetWkb, byte[] intersectorWkb, int srid, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> ClipAsync(byte[] targetWkb, byte[] clipEnvelopeWkb, int srid, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<byte[]> DifferenceAsync(byte[] targetWkb, byte[] eraserWkb, int srid, CancellationToken ct = default)
            => throw new NotSupportedException();

        private async Task<T> Answer<T>(Func<T> answer)
        {
            Calls++;
            await Task.Yield();
            return answer();
        }

        private byte[] Project(byte[] wkb)
        {
            var geometry = Read(wkb);
            var refused = geometry.EnvelopeInternal.MaxX >= UnprojectableX
                || (RefusesWesternHemisphere && geometry.EnvelopeInternal.MinX < 0);
            return refused ? throw new InvalidOperationException("transform: tolerance condition error") : wkb;
        }

        private static Geometry Read(byte[] wkb) => new WKBReader().Read(wkb);
    }
}
