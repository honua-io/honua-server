// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Geometries;

public sealed class CurveGeometryConverterTests
{
    [UnitTest]
    public void Densify_ExactExpandedBudget_PreservesDefaultSampling()
    {
        var part = ParseCurve("""{"curvePaths":[[[0,0],{"b":[[1,1],[0,1],[1,0]]}]]}""");
        var expected = CurveGeometryConverter.Densify(part);
        expected.Should().HaveCount(33);
        CurveGeometryConverter.CountDensifiedVertices(part, 33).Should().Be(expected.Length);
        CurveGeometryConverter.Densify(part, 33).Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
    }

    [UnitTest]
    public void CountDensifiedVertices_EnforcesBudgetWithoutCollectingCoordinates()
    {
        var part = ParseCurve("""{"curvePaths":[[[0,0],{"b":[[1,1],[0,1],[1,0]]}]]}""");

        var action = () => CurveGeometryConverter.CountDensifiedVertices(part, 32);
        action.Should().Throw<ArgumentException>().WithMessage("*budget*");
    }

    [UnitTest]
    public void Densify_ExpandedBudget_StopsBeforeLaterSegments()
    {
        var part = ParseCurve("""{"curvePaths":[[[0,0],{"b":[[1,1],[0,1],[1,0]]},{"unsupported":[]}]]}""");
        var action = () => CurveGeometryConverter.Densify(part, 32);
        action.Should().Throw<ArgumentException>().WithMessage("*budget*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("[0,1,2,3,4]")]
    [InlineData("[0,1e999]")]
    [InlineData("[0,\"invalid\"]")]
    public void Densify_InvalidOrdinates_RejectsBeforeExpansion(string vertex)
    {
        var part = ParseCurve($"{{\"curvePaths\":[[{vertex}]]}}");
        var action = () => CurveGeometryConverter.Densify(part, 10);
        action.Should().Throw<ArgumentException>().WithMessage("*finite numeric ordinates*");
    }

    [UnitTest]
    public void Densify_TrailingNullOrdinates_TreatsThemAsAbsent()
    {
        var part = ParseCurve("""{"curvePaths":[[[0,0,null],{"c":[[2,0,null],[1,1]]}]]}""");

        var densified = CurveGeometryConverter.Densify(part, 100);

        densified.Should().OnlyContain(vertex => vertex.Length == 2);
        densified[^1].Should().Equal(2, 0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("[0,null]")]
    [InlineData("[0,1,null,5]")]
    public void Densify_NullPlanarOrInnerOrdinate_Rejects(string vertex)
    {
        var part = ParseCurve($"{{\"curvePaths\":[[{vertex}]]}}");
        var action = () => CurveGeometryConverter.Densify(part, 10);
        action.Should().Throw<ArgumentException>().WithMessage("*finite numeric ordinates*");
    }

    [UnitTest]
    public void Densify_CancelledExpansion_DoesNotProduceGeometry()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var part = ParseCurve("""{"curvePaths":[[[0,0],{"b":[[1,1],[0,1],[1,0]]}]]}""");
        var action = () => CurveGeometryConverter.Densify(part, 100, cancelled.Token);
        action.Should().Throw<OperationCanceledException>();
    }

    private static JsonElement[] ParseCurve(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("curvePaths")[0]
            .EnumerateArray().Select(element => element.Clone()).ToArray();
    }

    [UnitTest]
    public void Densify_ThreePointArc_ProducesVerticesOnCircumcircle()
    {
        // the GSR c[1] is an interior point, not the center. These three points define a circle
        // centered at (0.5, 0.5) with radius sqrt(0.5), sweeping through (0,0).
        var json = """
        {
            "curvePaths": [
                [
                    [1.0, 0.0],
                    { "c": [[0.0, 1.0], [0.0, 0.0]] }
                ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));
        path.Length.Should().BeGreaterThan(2, "the arc must be densified into multiple chords");

        // Independent Shapely 2.1.2 reference: a LineString sampled on the circumcircle has
        // distance 0 from the declared interior Point(0,0), center (0.5,0.5), radius sqrt(0.5).
        var expectedRadius = Math.Sqrt(0.5);
        foreach (var radius in path.Select(vertex => Math.Sqrt(
                ((vertex[0] - 0.5) * (vertex[0] - 0.5)) +
                ((vertex[1] - 0.5) * (vertex[1] - 0.5)))))
        {
            radius.Should().BeApproximately(expectedRadius, 1e-6);
        }

        path.Should().Contain(v => Math.Abs(v[0]) < 1e-9 && Math.Abs(v[1]) < 1e-9,
            "the circular arc must pass through Esri's declared interior point");

        // Endpoints are exact.
        path[0][0].Should().BeApproximately(1.0, 1e-9);
        path[0][1].Should().BeApproximately(0.0, 1e-9);
        path[^1][0].Should().BeApproximately(0.0, 1e-9);
        path[^1][1].Should().BeApproximately(1.0, 1e-9);
    }

    [UnitTest]
    public void Densify_CircularArc_MidpointLiesOnArc()
    {
        // The halfway point of this semicircle is the GSR declared interior point (0,0).
        var json = """
        {
            "curvePaths": [
                [
                    [1.0, 0.0],
                    { "c": [[0.0, 1.0], [0.0, 0.0]] }
                ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        path.Should().Contain(
            v => Math.Abs(v[0]) < 1e-9 && Math.Abs(v[1]) < 1e-9,
            "the declared interior point must select the correct semicircle");
    }

    [UnitTest]
    public void Densify_EllipticArc_ProducesVerticesOnDeclaredEllipse()
    {
        // Axis-aligned quarter ellipse: center (0,0), semi-major 10, ratio .5 => semi-minor 5.
        // Independent Shapely 2.1.2 reference samples the same parametric ellipse; its midpoint
        // at theta=pi/4 is (7.071067811865476, 3.5355339059327373).
        var json = """
        {
            "curvePaths": [
                [
                    [10.0, 0.0],
                    { "a": [[0.0, 5.0], [0.0, 0.0], 1, 0, 0.0, 10.0, 0.5] }
                ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        path.Length.Should().BeGreaterThan(2);
        path.Should().Contain(v =>
            Math.Abs(v[0] - 7.071067811865476) < 1e-9 &&
            Math.Abs(v[1] - 3.5355339059327373) < 1e-9);
        foreach (var vertex in path)
        {
            var ellipseEquation = (vertex[0] * vertex[0] / 100.0) + (vertex[1] * vertex[1] / 25.0);
            ellipseEquation.Should().BeApproximately(1.0, 1e-9);
        }
    }

    [UnitTest]
    public void Densify_FullCircleAForm_ProducesClosedCircle()
    {
        var json = """
        {
            "curvePaths": [
                [
                    [3.5, 1.0],
                    { "a": [[3.5, 1.0], [3.0, 2.0], 0, 1] }
                ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        path.Length.Should().BeGreaterThan(100);
        path[0].Should().Equal(path[^1]);
        var expectedRadius = Math.Sqrt(1.25);
        foreach (var radius in path.Select(vertex => Math.Sqrt(
                ((vertex[0] - 3.0) * (vertex[0] - 3.0)) +
                ((vertex[1] - 2.0) * (vertex[1] - 2.0)))))
        {
            radius.Should().BeApproximately(expectedRadius, 1e-6);
        }
    }

    [UnitTest]
    public void Densify_CubicBezier_EndpointsExactAndMonotonicSampling()
    {
        // Bézier from (0,0) to (10,0) bulging upward via control points (3,5) and (7,5).
        var json = """
        {
            "curvePaths": [
                [
                    [0.0, 0.0],
                    { "b": [[10.0, 0.0], [3.0, 5.0], [7.0, 5.0]] }
                ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        // First vertex is the start; last is the declared endpoint.
        path[0][0].Should().BeApproximately(0.0, 1e-9);
        path[0][1].Should().BeApproximately(0.0, 1e-9);
        path[^1][0].Should().BeApproximately(10.0, 1e-9);
        path[^1][1].Should().BeApproximately(0.0, 1e-9);

        // Sampled count is bounded and stable (BezierSegments chords => start + BezierSegments points).
        path.Length.Should().Be(CurveGeometryConverter.BezierSegments + 1);

        // The midpoint t=0.5 of a symmetric cubic with control y=5 sits at y = 3/8*5 + 3/8*5 = 3.75.
        var mid = path[CurveGeometryConverter.BezierSegments / 2];
        mid[0].Should().BeApproximately(5.0, 1e-6);
        mid[1].Should().BeApproximately(3.75, 1e-6);
    }

    [UnitTest]
    public void Densify_CircularArcWithZAndM_InterpolatesEveryOrdinate()
    {
        var json = """
        {
            "hasZ": true,
            "hasM": true,
            "curvePaths": [
                [ [1.0, 0.0, 3.0, 4.0], { "c": [[0.0, 1.0, 5.0, 6.0], [0.0, 0.0]] } ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        path.Should().OnlyContain(vertex => vertex.Length == 4);
        var interior = path.Single(vertex => Math.Abs(vertex[0]) < 1e-9 && Math.Abs(vertex[1]) < 1e-9);
        interior[2].Should().BeApproximately(4.0, 1e-9);
        interior[3].Should().BeApproximately(5.0, 1e-9);
    }

    [UnitTest]
    public void Densify_CollinearCircularArc_EmitsFiniteLinearVertices()
    {
        var json = """
        {
            "curvePaths": [
                [ [0.0, 0.0], { "c": [[2.0, 0.0], [1.0, 0.0]] } ]
            ]
        }
        """;

        var path = CurveGeometryConverter.Densify(ParseCurve(json));

        path.Should().HaveCount(3);
        path.Should().OnlyContain(vertex => vertex.All(double.IsFinite));
        path[1].Should().Equal(1.0, 0.0);
    }

    [UnitTest]
    public void Densify_UnknownSegmentKey_Throws()
    {
        var json = """
        {
            "curvePaths": [ [ [0.0, 0.0], { "z": [[1.0, 1.0]] } ] ]
        }
        """;

        var action = () => CurveGeometryConverter.Densify(ParseCurve(json));
        action.Should().Throw<ArgumentException>()
            .WithMessage("*Unknown true-curve segment*");
    }

    [UnitTest]
    public void Densify_SegmentBeforeStartVertex_Throws()
    {
        var json = """
        {
            "curvePaths": [ [ { "c": [[1.0, 1.0], [0.0, 0.0]] } ] ]
        }
        """;

        var action = () => CurveGeometryConverter.Densify(ParseCurve(json));
        action.Should().Throw<ArgumentException>()
            .WithMessage("*must follow a start vertex*");
    }
}
