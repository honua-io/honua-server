// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class LayerSourcedExecutorTests
{
    private const int CountyGridSize = 10;
    private const int SegmentsPerCountyEdge = 90;
    private const double SharedBoundaryAmplitude = 0.1;

    [UnitTest]
    public async Task Dissolve_HundredAdjacentCountiesWithDefaultOptions_UnionsIntoOneState()
    {
        var counties = CountyGrid();
        counties.Sum(CountVertices).Should().BeGreaterThanOrEqualTo(30_000, "the fixture must stay county-scale");

        var (status, uri, _) = await RunAsync(
            new LayerDissolveExecutor(ScopeFactory(new FakeDagFeatureSource(HonuaLayerSourceId, counties)), Options(),
                NullLogger<LayerDissolveExecutor>.Instance),
            LayerDissolveExecutor.HandledProcessId, ("layerId", "61"), ("groupByFields", "STATEFP"));

        status.Should().Be(ExecutionJobStatus.Succeeded, _lastErrorForAssertions);
        var state = ReadFeatures(uri!).Should().ContainSingle().Subject;
        state.Geometry.Should().BeOfType<Polygon>();
        state.Geometry.Area.Should().BeApproximately(CountyGridSize * CountyGridSize, 1e-6);
        Convert.ToInt64(state.Attributes["COUNT"], CultureInfo.InvariantCulture).Should().Be(counties.Count);
        state.Attributes["STATEFP"].Should().Be("37");
    }

    private static List<DagSourceFeature> CountyGrid()
    {
        var counties = new List<DagSourceFeature>(CountyGridSize * CountyGridSize);
        for (var column = 0; column < CountyGridSize; column++)
        {
            for (var row = 0; row < CountyGridSize; row++)
            {
                counties.Add(CountyFeature(column, row));
            }
        }

        return counties;
    }

    private static DagSourceFeature CountyFeature(int column, int row)
    {
        var ring = new List<(double X, double Y)>(HorizontalBoundary(column, row));
        ring.AddRange(VerticalBoundary(column + 1, row).Skip(1));
        ring.AddRange(HorizontalBoundary(column, row + 1).Reverse().Skip(1));
        ring.AddRange(VerticalBoundary(column, row).Reverse().Skip(1));

        var coordinates = string.Join(",", ring.Select(point =>
            $"[{point.X.ToString("R", CultureInfo.InvariantCulture)},{point.Y.ToString("R", CultureInfo.InvariantCulture)}]"));
        return new DagSourceFeature
        {
            GeometryGeoJson = $$"""{"type":"Polygon","coordinates":[[{{coordinates}}]]}""",
            Attributes = new Dictionary<string, object?>
            {
                ["GEOID"] = $"37{column:D2}{row:D2}",
                ["STATEFP"] = "37",
            },
        };
    }

    // Neighbouring counties compute a shared boundary from the same arguments, so both carry identical vertices.
    private static IEnumerable<(double X, double Y)> HorizontalBoundary(int column, int gridLine)
    {
        for (var step = 0; step <= SegmentsPerCountyEdge; step++)
        {
            yield return (column + ((double)step / SegmentsPerCountyEdge), gridLine + BoundaryOffset(gridLine, column, step));
        }
    }

    private static IEnumerable<(double X, double Y)> VerticalBoundary(int gridLine, int row)
    {
        for (var step = 0; step <= SegmentsPerCountyEdge; step++)
        {
            yield return (gridLine + BoundaryOffset(gridLine, row, step), row + ((double)step / SegmentsPerCountyEdge));
        }
    }

    private static double BoundaryOffset(int gridLine, int cell, int step)
    {
        if (gridLine == 0 || gridLine == CountyGridSize)
        {
            return 0;
        }

        var direction = (gridLine + cell) % 2 == 0 ? 1 : -1;
        return direction * SharedBoundaryAmplitude * Math.Sin(Math.PI * step / SegmentsPerCountyEdge);
    }

    private static int CountVertices(DagSourceFeature feature)
        => feature.GeometryGeoJson!.Count(character => character == '[') - 2;
}
