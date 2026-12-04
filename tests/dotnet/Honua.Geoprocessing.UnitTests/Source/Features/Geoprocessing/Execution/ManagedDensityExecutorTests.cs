// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ManagedDensityExecutorTests : ManagedExecutorTestBase
{
    [UnitTest]
    public async Task SquareMode_BucketsPointsByCellAndEmitsPerCellCount()
    {
        var executor = new ManagedDensityExecutor(Options());

        // Three points fall into cell (0,0) (cellSize=10), one into (1,0), one into (0,1).
        var input = BuildUri(
            Feature(Point(1, 1)),
            Feature(Point(2, 2)),
            Feature(Point(3, 3)),
            Feature(Point(15, 1)),
            Feature(Point(1, 15)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", input),
            ("mode", "square"),
            ("cellSize", "10"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(3, "three distinct cells received input");

        var counts = features.ToDictionary(
            f => (
                Convert.ToInt64(f.Attributes.GetOptionalValue(ManagedDensityExecutor.CellColumnAttribute), CultureInfo.InvariantCulture),
                Convert.ToInt64(f.Attributes.GetOptionalValue(ManagedDensityExecutor.CellRowAttribute), CultureInfo.InvariantCulture)),
            f => Convert.ToInt64(f.Attributes.GetOptionalValue(ManagedDensityExecutor.CountAttribute), CultureInfo.InvariantCulture));

        counts[(0L, 0L)].Should().Be(3);
        counts[(1L, 0L)].Should().Be(1);
        counts[(0L, 1L)].Should().Be(1);

        features.Should().AllSatisfy(f => f.Geometry.Should().BeAssignableTo<Polygon>());
    }

    [UnitTest]
    public async Task HexMode_BucketsPointsByCell_AndEmitsHexagonGeometry()
    {
        var executor = new ManagedDensityExecutor(Options());

        // Two points near the origin should land in the same hex cell at cellSize=100.
        var input = BuildUri(
            Feature(Point(0, 0)),
            Feature(Point(1, 1)),
            Feature(Point(500, 0)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", input),
            ("mode", "hex"),
            ("cellSize", "100"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Count.Should().BeGreaterThan(0);

        // Sum of per-cell counts must equal input count.
        var total = features.Sum(f => Convert.ToInt64(
            f.Attributes.GetOptionalValue(ManagedDensityExecutor.CountAttribute),
            CultureInfo.InvariantCulture));
        total.Should().Be(3);

        // Pointy-top hex cells have six exterior vertices (closed ring → 7 coordinates).
        features.Should().AllSatisfy(f =>
        {
            var polygon = (Polygon)f.Geometry;
            polygon.ExteriorRing.Coordinates.Length.Should().Be(7);
        });
    }

    [UnitTest]
    public async Task WeightField_SumsNumericWeights_AndSkipsMissingOrNonNumeric()
    {
        var executor = new ManagedDensityExecutor(Options());

        // All three points fall in the same square cell.
        var input = BuildUri(
            Feature(Point(1, 1), ("pop", 10)),
            Feature(Point(2, 2), ("pop", 5)),
            Feature(Point(3, 3), ("pop", "n/a")));

        var (status, uri) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", input),
            ("mode", "square"),
            ("cellSize", "10"),
            ("weightField", "pop"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1);

        Convert.ToInt64(features[0].Attributes.GetOptionalValue(ManagedDensityExecutor.CountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(3);
        Convert.ToDouble(features[0].Attributes.GetOptionalValue("SUM_pop"), CultureInfo.InvariantCulture)
            .Should().BeApproximately(15, 1e-6);
    }

    [UnitTest]
    public async Task OutputCells_PreserveTheInputSrid()
    {
        var executor = new ManagedDensityExecutor(Options());

        // Source factory uses SRID 4326; emitted cell polygons must inherit it.
        var input = BuildUri(
            Feature(Point(0, 0)),
            Feature(Point(20, 20)));

        var (status, uri) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", input),
            ("mode", "square"),
            ("cellSize", "10"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().NotBeEmpty();
        features.Should().AllSatisfy(f => f.Geometry.SRID.Should().Be(4326));
    }

    [UnitTest]
    public async Task MissingCellSize_FailsCleanly()
    {
        var executor = new ManagedDensityExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task UnsupportedMode_FailsCleanly()
    {
        var executor = new ManagedDensityExecutor(Options());
        var (status, _) = await RunAsync(
            executor,
            ManagedDensityExecutor.HandledProcessId,
            ("input", BuildUri(Feature(Point(0, 0)))),
            ("mode", "triangle"),
            ("cellSize", "10"));

        status.Should().Be(ExecutionJobStatus.Failed);
    }
}
