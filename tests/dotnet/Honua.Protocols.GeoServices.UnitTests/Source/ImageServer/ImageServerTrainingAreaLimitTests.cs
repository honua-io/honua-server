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
        var beside = SeparateAreas(19_500).Select(static area => new Envelope(area.MinX + 1_000, area.MaxX + 1_000, area.MinY, area.MaxY));

        (await RefusalAsync([Class([.. Strips(CrossingStripsWithinTheLimit), .. beside])]))
            .Should().Contain("more than 450000000 comparisons of their areas and holes");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void CheckInProcess_AsManySeparateAreasAsTheVerticesAllow_IsAccepted()
    {
        const int verticesOfOneArea = 5;
        var areas = SeparateAreas((int)GeometryServiceOverlayBudget.MaxVerticesPerRequest / verticesOfOneArea);
        var check = () => new GeometryServiceOverlayBudget(2_000_000)
            .CheckInProcess([.. areas.Select(static area => new GeometryFactory().ToGeometry(area))]);

        check.Should().NotThrow();
    }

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

    private static string Class(IEnumerable<Envelope> areas)
        => $$"""{"geometries":[{{string.Join(',', areas.Select(ToJson))}}]}""";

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
