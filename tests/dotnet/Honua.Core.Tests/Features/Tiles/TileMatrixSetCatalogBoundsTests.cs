// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Tiles;

public class TileMatrixSetCatalogBoundsTests
{
    private const string FixturePath = "Features/Tiles/Fixtures/reference-tile-bounds.json";
    private const double RelativeTolerance = 1e-6;
    private const int MeasuredRuns = 5;
    private const long StartupBudgetMilliseconds = 50;

    public static TheoryData<string> FixtureGridIds() =>
        new(["WGS1984Quad", "EuropeanETRS89_LAEAQuad", "NZTM2000Quad", "UTM31WGS84Quad", "UPSArcticWGS84Quad"]);

    // protects=catalogue tile bounds agree with the reference TMS implementation; fails_when=origin, axis order or cell size of an embedded grid drifts from the reference release recorded in the catalogue manifest; no_claim=levels other than z=3 or grids outside the fixture
    [UnitTheory]
    [MemberData(nameof(FixtureGridIds))]
    public void GetTileBounds_CatalogGridAtZ3Row2Col1_MatchesReferenceFixture(string gridId)
    {
        var fixture = LoadFixture();
        var expected = fixture.Grids.Single(grid => grid.Id == gridId);
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions { Catalog = [gridId] });

        registry.TryGetGeometry(gridId, fixture.Tile.Z, out var geometry).Should().BeTrue();
        var bounds = geometry!.GetTileBounds(fixture.Tile.Col, fixture.Tile.Row, fixture.Tile.Z);

        bounds.Should().NotBeNull();
        AssertRelativelyEqual(bounds!.XMin, expected.Left, "left");
        AssertRelativelyEqual(bounds.YMin, expected.Bottom, "bottom");
        AssertRelativelyEqual(bounds.XMax, expected.Right, "right");
        AssertRelativelyEqual(bounds.YMax, expected.Top, "top");
    }

    // protects=the fixture stays pinned to the manifest's source release; fails_when=the catalogue is refreshed from a newer reference release without regenerating the fixture; no_claim=fixture values themselves
    [UnitTest]
    public void ReferenceFixture_SourceVersion_MatchesEmbeddedManifestVersion()
    {
        var fixture = LoadFixture();
        using var manifest = JsonDocument.Parse(ReadEmbeddedCatalogResource("manifest.json"));

        fixture.Source.Should().Be(manifest.RootElement.GetProperty("source").GetString());
        fixture.SourceVersion.Should().Be(manifest.RootElement.GetProperty("sourceVersion").GetString());
    }

    // protects=opting into every catalogue grid stays cheap at startup; fails_when=loading and registering all embedded grids adds 50 ms or more over the default registry; no_claim=one-time JIT cost of the first load in a cold process
    [UnitTest]
    public void Registry_CatalogWildcard_AddsLessThan50MillisecondsOverDefaultStartup()
    {
        var wildcard = new TileMatrixSetDefinitionOptions { Catalog = [TileMatrixSetJsonLoader.CatalogWildcard] };
        var defaults = new TileMatrixSetDefinitionOptions();
        MeasureCatalogStartup(wildcard);
        MeasureDefaultStartup(defaults);

        var catalogMs = Median(Enumerable.Range(0, MeasuredRuns).Select(_ => MeasureCatalogStartup(wildcard)));
        var defaultMs = Median(Enumerable.Range(0, MeasuredRuns).Select(_ => MeasureDefaultStartup(defaults)));

        (catalogMs - defaultMs).Should().BeLessThan(StartupBudgetMilliseconds);
    }

    private static double MeasureCatalogStartup(TileMatrixSetDefinitionOptions options)
    {
        var stopwatch = Stopwatch.StartNew();
        var catalog = TileMatrixSetJsonLoader.BuildCatalog();
        var registry = new TileMatrixSetRegistry(options);
        stopwatch.Stop();
        registry.All.Should().HaveCount(2 + catalog.Ids.Length);
        return stopwatch.Elapsed.TotalMilliseconds;
    }

    private static double MeasureDefaultStartup(TileMatrixSetDefinitionOptions options)
    {
        var stopwatch = Stopwatch.StartNew();
        var registry = new TileMatrixSetRegistry(options);
        stopwatch.Stop();
        registry.All.Should().HaveCount(2);
        return stopwatch.Elapsed.TotalMilliseconds;
    }

    private static double Median(IEnumerable<double> samples)
    {
        var ordered = samples.Order().ToArray();
        return ordered[ordered.Length / 2];
    }

    private static void AssertRelativelyEqual(double actual, double expected, string edge)
    {
        var tolerance = Math.Max(Math.Abs(expected), 1.0) * RelativeTolerance;
        actual.Should().BeApproximately(expected, tolerance, $"the {edge} edge must match the reference fixture");
    }

    private static ReferenceFixture LoadFixture()
    {
        var path = Path.Join(AppContext.BaseDirectory, FixturePath);
        return JsonSerializer.Deserialize<ReferenceFixture>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException($"{FixturePath} is empty.");
    }

    private static string ReadEmbeddedCatalogResource(string fileName)
    {
        var assembly = typeof(TileMatrixSetJsonLoader).Assembly;
        using var stream = assembly.GetManifestResourceStream($"Honua.Core.Features.Tiles.Catalog.{fileName}")
            ?? throw new InvalidDataException($"Missing embedded catalogue resource {fileName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record ReferenceFixture
    {
        public required string Source { get; init; }
        public required string SourceVersion { get; init; }
        public required FixtureTile Tile { get; init; }
        public required IReadOnlyList<FixtureGrid> Grids { get; init; }
    }

    private sealed record FixtureTile(int Z, int Row, int Col);

    private sealed record FixtureGrid
    {
        public required string Id { get; init; }
        public required string Crs { get; init; }
        public required double Left { get; init; }
        public required double Bottom { get; init; }
        public required double Right { get; init; }
        public required double Top { get; init; }
    }
}
