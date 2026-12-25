// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Services;
using Honua.Core.Geometries;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Union;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
[Collection(CancelledRequestTestGroup.Name)]
public sealed class ImageServerTrainingAreaLimitTests
{
    // Every row crosses every column at four corners, and each corner adds a vertex to both.
    private const int CrossingStripsWithinTheLimit = 111;

    // Each class of this many strips adds 20,000 vertices, a twentieth of what a request may add.
    private const int CrossingStripsOfOneOfMany = 50;
    private const int ClassesWithinTheTotal = 20;

    // One ring over this many rows and columns crosses itself in a little more than half as many places as
    // a request may.
    private const int LinesOfHalfTheTotal = 52;

    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ImageServerComputeClassStatisticsHandler _handler;

    public ImageServerTrainingAreaLimitTests()
    {
        _handler = new ImageServerComputeClassStatisticsHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1),
            _rasterStore,
            new RasterClassStatisticsAnalyzer(_rasterStore),
            Options.Create(new ImageServerClassStatisticsOptions()),
            NullLogger<ImageServerComputeClassStatisticsHandler>.Instance);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_RandomAreas_CombinesThemIntoTheirUnion()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 100; round++)
        {
            var boxes = Enumerable.Range(0, 2 + random.Next(20)).Select(_ => RandomBox(random)).ToArray();

            var combined = CombinedArea(boxes);
            var expected = UnaryUnionOp.Union(boxes.Select(static box => new GeometryFactory().ToGeometry(box)));
            combined.EqualsTopologically(expected).Should().BeTrue();
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_AreasCrossingAtTheLimit_AreCombined()
        => CombinedArea(Strips(CrossingStripsWithinTheLimit)).IsEmpty.Should().BeFalse();

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_ThousandSeparateAreas_AreCombined()
    {
        var areas = SeparateAreas(1_000);

        CombinedArea(areas).NumGeometries.Should().Be(areas.Length);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AreasCrossingOverTheLimit_AnswersBadRequestNamingTheLimit()
        => (await RefusalAsync([Class(Strips(CrossingStripsWithinTheLimit + 1))])).Should().Contain("more than 100000 vertices");

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_ClassesCrossingOverTheTotal_AnswersBadRequestNamingTheTotal()
        => (await RefusalAsync(ClassesOfCrossingStrips(ClassesWithinTheTotal + 1))).Should().Contain("more than 400000 vertices in total");

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_ClassesCrossingAtTheTotal_AreCombined()
        => ParseClasses(ClassesOfCrossingStrips(ClassesWithinTheTotal), 2_000_000).Should().HaveCount(ClassesWithinTheTotal);

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_ClassesOverTheTotalOfPairs_AreRefusedWithTheTotal()
    {
        var pairsOfOneClass = OverlayCandidatePairs.Count(
            [.. Strips(5).Select(static strip => new GeometryFactory().ToGeometry(strip))], long.MaxValue);
        var classes = Enumerable.Repeat(Class(Strips(5)), GeometryServiceOverlayBudget.OperationsPerRequest + 1).ToArray();

        var error = ErrorOf(classes, pairsOfOneClass);

        error.Should().Contain($"more than {pairsOfOneClass * GeometryServiceOverlayBudget.OperationsPerRequest} pairs");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParse_ManyClassesOfDigitizedAreas_AreCombined()
    {
        const int classes = 20;
        var digitized = $$"""{"geometries":[{{string.Join(',', Enumerable.Range(0, 50).Select(static i => DigitizedArea(3 * (i % 10), 3 * (i / 10))))}}]}""";

        ParseClasses([.. Enumerable.Repeat(digitized, classes)], 2_000_000).Should().HaveCount(classes);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AreasWithTooManyVertices_AnswersBadRequestNamingTheLimit()
        => (await RefusalAsync([.. Enumerable.Repeat(Class(SeparateAreas(1_001)), 20)])).Should().Contain("more than 100000 vertices in total");

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AreasThatLeaveManyHolesBesideManyAreas_AnswersBadRequestNamingTheLimit()
    {
        var areas = Class([.. Strips(CrossingStripsWithinTheLimit), .. SeparateAreas(19_500).Select(BesideTheOthers)]);

        (await RefusalAsync([areas])).Should().Contain("more than 450000000 comparisons of their areas and holes");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AreasWithMatchingCornersThatCloseManyGaps_AnswersBadRequestNamingTheLimit()
        => (await RefusalAsync([Class([.. AreasClosingGaps(9_000), .. SeparateAreas(10_000).Select(ToJson)])]))
            .Should().Contain("more than 450000000 comparisons of their areas and holes");

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_ManyGapsBesideFlatAreas_AnswersBadRequestNamingTheLimit()
        => (await RefusalAsync([Class([.. AreasClosingGaps(5_500), .. FlatAreas(5_500), .. Triangles(12_500)])]))
            .Should().Contain("more than 450000000 comparisons of their areas and holes");

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AreasThatCrossThemselvesOverTheTotal_AnswersBadRequestNamingTheTotal()
        => (await RefusalAsync([Class([Tangle(LinesOfHalfTheTotal), Tangle(LinesOfHalfTheTotal)])]))
            .Should().Contain("themselves in more than 5000 places in total");

    [UnitTest]
    [Operation(Operations.Query)]
    public void CheckInProcess_ClassesThatCrossThemselvesOverTheTotal_AreRefused()
    {
        var corners = CornersOfTangle(LinesOfHalfTheTotal);
        var area = new GeometryFactory().CreatePolygon([.. corners.Append(corners[0]).Select(static at => new Coordinate(at.X, at.Y))]);
        var budget = new GeometryServiceOverlayBudget(2_000_000);
        var check = () => budget.CheckInProcess(area);

        check.Should().NotThrow();
        check.Should().Throw<GeometryServiceLimitException>().WithMessage("*5000 places in total*");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void CountSelfContacts_AreaWithRepeatedPoints_CountsNone()
    {
        var corners = Enumerable.Range(0, 5_000).Select(static i => 2 * Math.PI * (i % 4_999) / 4_999)
            .Select(static angle => new Coordinate(Math.Cos(angle), Math.Sin(angle)));
        var area = new GeometryFactory().CreatePolygon([.. corners.SelectMany(static corner => new[] { corner, corner.Copy() })]);

        JoinedAreaHoles.CountSelfContacts(area, 1_000).Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_ClassesOverTheTotalOfAreaComparisons_AnswersBadRequestNamingTheTotal()
    {
        var oneClass = Class([.. Strips(45), .. SeparateAreas(1_500).Select(BesideTheOthers)]);

        (await RefusalAsync([.. Enumerable.Repeat(oneClass, 12)])).Should().Contain("more than 450000000 comparisons of their areas and holes");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void CheckInProcess_AsManySeparateAreasAsTheVerticesAllow_IsAccepted()
    {
        const int verticesOfOneArea = 5;

        AssertAccepted(SeparateAreas((int)GeometryServiceOverlayBudget.MaxVerticesPerRequest / verticesOfOneArea));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void CheckInProcess_ThousandsOfAdjoiningAreas_AreAccepted()
        => AssertAccepted([.. Enumerable.Range(0, 2_000).Select(static i => new Envelope(i % 40, (i % 40) + 1, i / 40, (i / 40) + 1))]);

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_TooManyClasses_AreRefusedBeforeTheirAreasAreRead()
        => (await RefusalAsync([.. Enumerable.Repeat("""{"geometry":{}}""", new ImageServerClassStatisticsOptions().MaxClasses + 1)]))
            .Should().Contain("exceeding the limit of 64");

    [UnitTest]
    [Operation(Operations.Query)]
    public Task ComputeAsync_CancelledRequest_StopsWork()
    {
        var classes = ClassesOfCrossingStrips(ClassesWithinTheTotal);
        return CancelledRequest.AssertStopsWorkAsync(cancellationToken => ComputeAsync(classes, CreateContext(cancellationToken)));
    }

    private async Task<string> RefusalAsync(string[] classes)
    {
        var context = CreateContext(CancellationToken.None);
        var result = await ComputeAsync(classes, context);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var body = new StreamReader(context.Response.Body, leaveOpen: true);
        return await body.ReadToEndAsync();
    }

    private Task<IResult> ComputeAsync(string[] classes, HttpContext context)
        => _handler.ComputeAsync(
            context,
            1,
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["classDescriptions"] = Request(classes)
            },
            context.RequestAborted);

    private static DefaultHttpContext CreateContext(CancellationToken cancellationToken)
    {
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeClassStatistics");
        context.RequestAborted = cancellationToken;
        return context;
    }

    private static Geometry CombinedArea(Envelope[] areas)
        => new WKBReader().Read(ParseClasses([Class(areas)], 2_000_000)[0].ClipGeometry);

    private static IReadOnlyList<ImageServerClassDescriptions.ParsedClass> ParseClasses(string[] classes, long pairsPerClass)
    {
        ImageServerClassDescriptions.TryParse(Request(classes), SettingsFor(pairsPerClass), out var parsed, out var error)
            .Should().BeTrue(error);
        return parsed;
    }

    private static string? ErrorOf(string[] classes, long pairsPerClass)
    {
        ImageServerClassDescriptions.TryParse(Request(classes), SettingsFor(pairsPerClass), out _, out var error).Should().BeFalse();
        return error;
    }

    private static ImageServerClassDescriptions.Settings SettingsFor(long pairsPerClass)
        => new(null, 64, new GeometryServiceOverlayBudget(pairsPerClass));

    private static string Request(string[] classes) => $$"""{"classes":[{{string.Join(',', classes)}}]}""";

    private static string[] ClassesOfCrossingStrips(int count)
        => [.. Enumerable.Repeat(Class(Strips(CrossingStripsOfOneOfMany)), count)];

    private static string Class(IEnumerable<Envelope> areas) => Class(areas.Select(ToJson));

    private static string Class(IEnumerable<string> areas) => $$"""{"geometries":[{{string.Join(',', areas)}}]}""";

    private static string ToJson(Envelope area)
        => string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"xmin":{{area.MinX:R}},"ymin":{{area.MinY:R}},"xmax":{{area.MaxX:R}},"ymax":{{area.MaxY:R}}}""");

    // An area of 60 vertices that overlaps its neighbours a little.
    private static string DigitizedArea(double x, double y)
    {
        const int vertices = 60;
        var ring = Enumerable.Range(0, vertices).Select(i =>
        {
            var angle = -2 * Math.PI * (i % (vertices - 1)) / (vertices - 1);
            var radius = 1.6 + (0.1 * Math.Sin(7 * angle));
            return string.Create(CultureInfo.InvariantCulture, $"[{x + (radius * Math.Cos(angle)):R},{y + (radius * Math.Sin(angle)):R}]");
        });
        return $$"""{"rings":[[{{string.Join(',', ring)}}]]}""";
    }

    // A plate with notches in its upper edge, and a strip on it with a corner at both ends of every notch.
    private static string[] AreasClosingGaps(int count)
    {
        const int below = -10_000;
        var ends = Enumerable.Range(0, count).SelectMany(static i => new[] { (X: 3 * i, Y: below), (X: (3 * i) + 2, Y: below) }).ToArray();
        var notches = Enumerable.Range(0, count).SelectMany(static i => new[] { (X: 3 * i, Y: below), (X: (3 * i) + 1, Y: below - 1), (X: (3 * i) + 2, Y: below) });
        return
        [
            Polygon([.. notches, (3 * count, below - 2), (0, below - 2), (0, below)]),
            Polygon([.. ends, (3 * count, below + 1), (0, below + 1), (0, below)])
        ];
    }

    // Rings that run along a line and back.
    private static IEnumerable<string> FlatAreas(int count)
        => Enumerable.Range(0, count).Select(static i =>
        {
            var (x, y) = (3 * (i % 100), -1_000 + (2 * (i / 100)));
            return Polygon([(x, y), (x + 1, y), (x + 1, y), (x, y)]);
        });

    private static IEnumerable<string> Triangles(int count)
        => Enumerable.Range(0, count).Select(static i =>
        {
            var (x, y) = (3 * (i % 100), 3 * (i / 100));
            return Polygon([(x, y), (x, y + 2), (x + 2, y)]);
        });

    // One ring that runs along every row and then along every column.
    private static (int X, int Y)[] CornersOfTangle(int lines)
    {
        var end = 2 * lines;
        var rows = Enumerable.Range(0, lines).SelectMany(i => i % 2 == 0 ? new[] { (-1, 2 * i), (end, 2 * i) } : [(end, 2 * i), (-1, 2 * i)]);
        var columns = Enumerable.Range(0, lines).SelectMany(i => i % 2 == 0 ? new[] { ((2 * i) + 1, end), ((2 * i) + 1, -1) } : [((2 * i) + 1, -1), ((2 * i) + 1, end)]);
        return [.. rows, .. columns];
    }

    private static string Tangle(int lines) => Polygon(CornersOfTangle(lines));

    private static string Polygon((int X, int Y)[] ring)
        => $$"""{"rings":[[{{string.Join(',', ring.Select(static at => $"[{at.X},{at.Y}]"))}}]]}""";

    private static Envelope BesideTheOthers(Envelope area) => new(area.MinX + 1_000, area.MaxX + 1_000, area.MinY, area.MaxY);

    private static void AssertAccepted(Envelope[] areas)
    {
        var check = () => new GeometryServiceOverlayBudget(2_000_000)
            .CheckInProcess([.. areas.Select(static area => new GeometryFactory().ToGeometry(area))]);

        check.Should().NotThrow();
    }

    private static Envelope[] SeparateAreas(int count)
        => [.. Enumerable.Range(0, count).Select(static i => new Envelope(i % 40 * 3, (i % 40 * 3) + 2, i / 40 * 3, (i / 40 * 3) + 2))];

    private static Envelope[] Strips(int count)
        => [.. Enumerable.Range(0, count).SelectMany(i => new[]
        {
            new Envelope(-1, 2 * count, 2 * i, (2 * i) + 1),
            new Envelope(2 * i, (2 * i) + 1, -1, 2 * count)
        })];

    private static Envelope RandomBox(Random random)
    {
        var (x, y) = (random.Next(40), random.Next(40));
        return new Envelope(x, x + 1 + random.Next(20), y, y + 1 + random.Next(20));
    }
}
