// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class SpatialJoinSupportBudgetTests
{
    private static readonly GeometryFactory Factory = new();

    [UnitTest]
    public void Join_CandidatesOverlapEnvelopeButFailPredicate_ChargesTheCandidateBudget()
    {
        // A diagonal line's envelope covers the whole square, so every off-diagonal point
        // survives the STRtree prune and reaches the exact predicate — and every one of them
        // fails it. Zero matches means zero carried values, so the carried budget stays
        // untouched no matter how many comparisons this costs.
        var (target, index) = BuildOffDiagonalCase(candidateCount: 200);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 50);

        var act = () => SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0, carryFields: [], stats: [], budget);

        act.Should().Throw<Exception>()
            .WithMessage("*cumulative candidate budget of 50*");
    }

    [UnitTest]
    public void Join_CandidateBudgetNotExhausted_Completes()
    {
        // The bound must not fire on an ordinary join: 200 comparisons against a ceiling of
        // 1000 completes and reports its (zero) matches normally.
        var (target, index) = BuildOffDiagonalCase(candidateCount: 200);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 1_000);

        var result = SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0, carryFields: [], stats: [], budget);

        result.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute).Should().Be(0L);
    }

    [UnitTest]
    public void Join_CarriesNoFields_IsStillBounded()
    {
        // The case the carried-value budget structurally cannot bound. Charge(0) returns
        // immediately, so before the candidate budget existed a join carrying no fields had
        // NO ceiling at all — it ran to completion however long that took.
        var (target, index) = BuildOffDiagonalCase(candidateCount: 200);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1_000_000, candidateLimit: 25);

        var act = () => SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0, carryFields: [], stats: [], budget);

        act.Should().Throw<Exception>().WithMessage("*candidate budget*");
    }

    [UnitTest]
    public void Join_LoweredCarriedValueBudget_DoesNotLowerTheCandidateCeiling()
    {
        // `maxCarriedMatchValues` is a caller-facing knob that may only be LOWERED, and the
        // carried-value budget is legitimately zero for a join that carries no fields. Deriving
        // the candidate ceiling from it therefore turned an intentional, modest carried-value
        // cap into a candidate cap that fires on the first comparison — failing joins that were
        // never pathological, and with the wrong remedy attached. The two ceilings count
        // different things and must stay independent.
        var (target, index) = BuildOffDiagonalCase(candidateCount: 200);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 0);

        var result = SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0, carryFields: [], stats: [], budget);

        result.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute).Should().Be(0L);
    }

    [UnitTest]
    public void Join_CancelledMidCandidateLoop_Throws()
    {
        // A single target against a broadly overlapping dataset can sit in this loop for a
        // long time. Checking the token only BETWEEN targets left a dismissed job holding a
        // worker until the current target finished.
        var (target, index) = BuildOffDiagonalCase(candidateCount: 200);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0, carryFields: [], stats: [],
            budget: null, cancellationToken: cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void Join_DuplicateCarryFields_AppendsAndChargesOncePerMatch()
    {
        var target = new Feature(Factory.CreatePoint(new Coordinate(0, 0)), new AttributesTable());
        var matchAttrs = new AttributesTable { { "tag", "alpha" } };
        var joinFeature = new Feature(Factory.CreatePoint(new Coordinate(0, 0)), matchAttrs);
        var index = SpatialJoinSupport.BuildIndex([joinFeature], CancellationToken.None);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 1);

        var result = SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0,
            carryFields: ["tag", "tag"], stats: [], budget: budget);

        result.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute).Should().Be(1L);
        var carried = result.Attributes.GetOptionalValue("tag").Should().BeAssignableTo<object?[]>().Subject;
        carried.Should().Equal("alpha");
    }

    [UnitTest]
    public void Join_GeographicTargetStraddlingAntimeridian_MatchesIndexedFeatureBeyond180()
    {
        var targetPolygon = Factory.CreatePolygon([
            new Coordinate(175, 0),
            new Coordinate(185, 0),
            new Coordinate(185, 5),
            new Coordinate(175, 5),
            new Coordinate(175, 0),
        ]);
        targetPolygon.SRID = 4326;
        var joinPolygon = Factory.CreatePolygon([
            new Coordinate(182, 1),
            new Coordinate(183, 1),
            new Coordinate(183, 2),
            new Coordinate(182, 2),
            new Coordinate(182, 1),
        ]);
        joinPolygon.SRID = 4326;
        var target = new Feature(targetPolygon, new AttributesTable());
        var index = SpatialJoinSupport.BuildIndex([new Feature(joinPolygon, new AttributesTable { { "id", "east" } })], CancellationToken.None);

        var result = SpatialJoinSupport.Join(
            target, index, SpatialJoinPredicate.Intersects, distance: 0,
            carryFields: ["id"], stats: [], srid: 4326);

        result.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute).Should().Be(1L);
        result.Attributes.GetOptionalValue("id").Should().BeAssignableTo<object?[]>().Subject.Should().Equal("east");
    }

    [UnitTest]
    public void NearestOnGround_SourceAndCandidateBeyond180_FindsCandidate()
    {
        var source = Factory.CreatePoint(new Coordinate(185, 0));
        source.SRID = 4326;
        var candidatePoint = Factory.CreatePoint(new Coordinate(186, 0));
        candidatePoint.SRID = 4326;
        var candidate = new Feature(candidatePoint, new AttributesTable { { "id", "east" } });
        var index = SpatialJoinSupport.BuildIndex([candidate], CancellationToken.None);

        var nearest = SpatialJoinSupport.NearestOnGround(index, source);

        nearest.Should().BeSameAs(candidate);
    }

    [UnitTest]
    public void NearestOnGround_WrappedTargetFindsIndexedFeatureBeyond180()
    {
        var source = Factory.CreatePoint(new Coordinate(-178, 0));
        source.SRID = 4326;
        var candidatePoint = Factory.CreatePoint(new Coordinate(182, 0));
        candidatePoint.SRID = 4326;
        var candidate = new Feature(candidatePoint, new AttributesTable { { "id", "wrapped" } });
        var index = SpatialJoinSupport.BuildIndex([candidate], CancellationToken.None);

        var nearest = SpatialJoinSupport.NearestOnGround(index, source);

        nearest.Should().BeSameAs(candidate);
    }

    [UnitTest]
    public void NearestOnGround_CandidateBudgetExceeded_Throws()
    {
        var source = Factory.CreatePoint(new Coordinate(0, 0));
        source.SRID = 4326;
        var candidates = new List<IFeature>();
        for (var i = 0; i < 20; i++)
        {
            var angle = i * (2 * Math.PI / 20);
            var pt = Factory.CreatePoint(new Coordinate(Math.Cos(angle) * 0.01, Math.Sin(angle) * 0.01));
            pt.SRID = 4326;
            candidates.Add(new Feature(pt, new AttributesTable()));
        }

        var index = SpatialJoinSupport.BuildIndex(candidates, CancellationToken.None);
        var budget = new SpatialJoinSupport.MatchBudget(limit: 100, candidateLimit: 1);

        var act = () => SpatialJoinSupport.NearestOnGround(
            index,
            source,
            new SpatialJoinSupport.NearestGroundSearchOptions(Budget: budget));

        act.Should().Throw<Exception>().WithMessage("*candidate budget*");
    }

    [UnitTest]
    public void NearestOnGround_CancelledToken_Throws()
    {
        var source = Factory.CreatePoint(new Coordinate(0, 0));
        source.SRID = 4326;
        var pt = Factory.CreatePoint(new Coordinate(0.01, 0.01));
        pt.SRID = 4326;
        var index = SpatialJoinSupport.BuildIndex([new Feature(pt, new AttributesTable())], CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => SpatialJoinSupport.NearestOnGround(
            index,
            source,
            new SpatialJoinSupport.NearestGroundSearchOptions(CancellationToken: cts.Token));

        act.Should().Throw<OperationCanceledException>();
    }

    private static (IFeature Target, NetTopologySuite.Index.Strtree.STRtree<IFeature> Index) BuildOffDiagonalCase(
        int candidateCount)
    {
        var target = new Feature(
            Factory.CreateLineString([new Coordinate(0, 0), new Coordinate(candidateCount, candidateCount)]),
            new AttributesTable());

        var joinFeatures = new List<IFeature>(candidateCount);
        for (var i = 0; i < candidateCount; i++)
        {
            // Off the diagonal by a half unit, so inside the target's envelope but never on it.
            joinFeatures.Add(new Feature(
                Factory.CreatePoint(new Coordinate(i, i + 0.5)),
                new AttributesTable()));
        }

        return (target, SpatialJoinSupport.BuildIndex(joinFeatures, CancellationToken.None));
    }
}
