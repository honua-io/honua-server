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
            result, new ODataApplyResultSchema(groupByObjectId, NoDecimals), new ODataApplyResultOptions("objectid desc", new ODataResultPage(null, 1), ODataResultCount.Omitted));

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
            empty, new ODataApplyResultSchema(filter, NoDecimals), new ODataApplyResultOptions("population sideways", new ODataResultPage(null, null), ODataResultCount.Included));

        shape.Should().Throw<Honua.Core.Exceptions.ValidationException>().WithMessage("*must be a property name followed by optional asc or desc.");
    }

    [UnitTest]
    public void GetDistinctKey_WholeNumbersNearTheInt64Limit_MatchAcrossTypes()
    {
        ODataAggregationHandler.GetDistinctKey(9223372036854774784d)
            .Should().Be(ODataAggregationHandler.GetDistinctKey(9223372036854774784L));
    }

    [UnitTest]
    public void Shape_EmptyFilterResult_RefusesAnOrderbyThatIsNotAPropertyName()
    {
        var empty = new ODataAggregationResult { Value = [] };
        var filter = new ParsedAggregation { Type = AggregationType.Filter, FilterExpression = "population lt 0" };

        var shape = () => ODataApplyResultShaper.Shape(
            empty, new ODataApplyResultSchema(filter, NoDecimals), new ODataApplyResultOptions("population(", new ODataResultPage(null, null), ODataResultCount.Omitted));

        shape.Should().Throw<Honua.Core.Exceptions.ValidationException>().WithMessage("*'population(', which is not a property name.");
    }

    [UnitTest]
    public void Shape_OrderingByADecimalField_ComparesTheExactValues()
    {
        var result = new ODataAggregationResult
        {
            Value = [Amount("1" + new string('0', 40)), Amount("10"), Amount("2"), Amount("2.50")]
        };
        var groupByAmount = new ParsedAggregation { Type = AggregationType.GroupBy, GroupByFields = ImmutableArray.Create("amount") };
        var decimals = new HashSet<string>(["amount"], StringComparer.OrdinalIgnoreCase);

        var shaped = ODataApplyResultShaper.Shape(
            result, new ODataApplyResultSchema(groupByAmount, decimals), new ODataApplyResultOptions("amount", new ODataResultPage(null, null), ODataResultCount.Omitted));

        shaped.Value.Cast<Dictionary<string, object?>>().Select(row => row["amount"]).Should().Equal("2", "2.50", "10", "1" + new string('0', 40));
    }

    [UnitTest]
    public void GetDistinctKey_FractionalJsonNumberNearTheInt64Limit_StaysDistinctFromTheWholeNumber()
    {
        ODataAggregationHandler.GetDistinctKey(System.Text.Json.JsonElement.Parse("9223372036854774784.1"))
            .Should().NotBe(ODataAggregationHandler.GetDistinctKey(9223372036854774784L));
    }

    [UnitTest]
    public void GetDistinctKey_TinyJsonNumbers_StayDistinctFromZeroAndEachOther()
    {
        var keys = TinyNumbers
            .Select(text => ODataAggregationHandler.GetDistinctKey(System.Text.Json.JsonElement.Parse(text)));

        keys.Should().OnlyHaveUniqueItems();
    }

    private static readonly HashSet<string> NoDecimals = [];

    private static readonly string[] TinyNumbers = ["0", "1e-29", "2e-29"];

    private static Dictionary<string, object?> Amount(string amount) => new() { ["amount"] = amount };

    private static Dictionary<string, object?> Row(long objectId) => new() { ["objectid"] = objectId };
}
