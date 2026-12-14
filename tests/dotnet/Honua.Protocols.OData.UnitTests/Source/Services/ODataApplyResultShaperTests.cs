// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OData.Tests.Services;

public sealed class ODataApplyResultShaperTests
{
    [UnitTest]
    public void Shape_OrderingByLargeWholeNumbers_KeepsThemDistinct()
    {
        var result = new ODataAggregationResult
        {
            Value = [Row(9007199254740992L), Row(9007199254740993L)]
        };
        var groupByObjectId = new ParsedAggregation
        {
            Type = AggregationType.GroupBy,
            GroupByFields = ImmutableArray.Create("objectid")
        };

        var shaped = ODataApplyResultShaper.Shape(
            result, groupByObjectId, new ODataApplyResultOptions("objectid desc", new ODataResultPage(null, 1), IncludeCount: false));

        shaped.Value.Cast<Dictionary<string, object?>>().Single()["objectid"].Should().Be(9007199254740993L);
    }

    [UnitTest]
    public void GetDistinctKey_EqualNumbersOfDifferentTypes_ShareAKey()
    {
        var keys = new object[] { 1L, 1.0d, 1, 1.0m, System.Text.Json.JsonElement.Parse("1") }
            .Select(ODataAggregationHandler.GetDistinctKey)
            .Distinct();

        keys.Should().ContainSingle();
        ODataAggregationHandler.GetDistinctKey("1").Should().NotBe(ODataAggregationHandler.GetDistinctKey(1L));
    }

    [UnitTest]
    public void Shape_EmptyFilterResult_StillRefusesAMalformedOrderby()
    {
        var empty = new ODataAggregationResult { Value = [] };
        var filter = new ParsedAggregation { Type = AggregationType.Filter, FilterExpression = "population lt 0" };

        var shape = () => ODataApplyResultShaper.Shape(
            empty, filter, new ODataApplyResultOptions("population sideways", new ODataResultPage(null, null), IncludeCount: true));

        shape.Should().Throw<Honua.Core.Exceptions.ValidationException>().WithMessage("*must be a property name followed by optional asc or desc.");
    }

    [UnitTest]
    public void GetDistinctKey_WholeNumbersNearTheInt64Limit_MatchAcrossTypes()
    {
        ODataAggregationHandler.GetDistinctKey(9223372036854774784d)
            .Should().Be(ODataAggregationHandler.GetDistinctKey(9223372036854774784L));
    }

    private static Dictionary<string, object?> Row(long objectId) => new() { ["objectid"] = objectId };
}
