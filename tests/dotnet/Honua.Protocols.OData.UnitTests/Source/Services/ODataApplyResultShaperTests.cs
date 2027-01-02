// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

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
    public void Shape_OrderByAtTheSortTermLimit_SortsTheRows()
        => ShapeTwoRowsOrderedBy(RequestedSort.MaxTerms).Value.Cast<Dictionary<string, object?>>()
            .Select(row => row["objectid"]).Should().Equal(1L, 2L);

    private static ODataAggregationResult ShapeTwoRowsOrderedBy(int termCount)
        => ODataApplyResultShaper.Shape(
            new ODataAggregationResult { Value = [Row(2), Row(1)] },
            new ODataApplyResultSchema(new ParsedAggregation { Type = AggregationType.GroupBy, GroupByFields = ["objectid"] }, NoDecimals),
            new ODataApplyResultOptions(
                string.Join(',', Enumerable.Repeat("objectid", termCount)), new ODataResultPage(null, null), ODataResultCount.Omitted));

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

    [UnitTheory]
    [InlineData("\u0928\u093e\u092e")]
    [InlineData("\U00010400")]
    public void Shape_EmptyFilterResult_AcceptsAUnicodeOrderbyPropertyName(string propertyName)
    {
        var empty = new ODataAggregationResult { Value = [] };
        var filter = new ParsedAggregation { Type = AggregationType.Filter, FilterExpression = "population lt 0" };

        var shaped = ODataApplyResultShaper.Shape(
            empty, new ODataApplyResultSchema(filter, NoDecimals), new ODataApplyResultOptions(propertyName, new ODataResultPage(null, null), ODataResultCount.Omitted));

        shaped.Value.Should().BeEmpty();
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

    [UnitTest]
    public void Shape_OrderingDecimalsBeyondSystemDecimalPrecision_KeepsThemDistinct()
    {
        var result = new ODataAggregationResult
        {
            Value = [Amount("0.1234567890123456789012345678902"), Amount("0.1234567890123456789012345678901")]
        };
        var groupByAmount = new ParsedAggregation { Type = AggregationType.GroupBy, GroupByFields = ImmutableArray.Create("amount") };
        var decimals = new HashSet<string>(["amount"], StringComparer.OrdinalIgnoreCase);

        var shaped = ODataApplyResultShaper.Shape(
            result, new ODataApplyResultSchema(groupByAmount, decimals), new ODataApplyResultOptions("amount", new ODataResultPage(null, null), ODataResultCount.Omitted));

        shaped.Value.Cast<Dictionary<string, object?>>().Select(row => row["amount"])
            .Should().Equal("0.1234567890123456789012345678901", "0.1234567890123456789012345678902");
    }

    [UnitTest]
    public void WithCanonicalDecimals_EqualDecimalsOfDifferentScale_ShareADistinctKey()
    {
        var keys = OneAtDifferentScales
            .Select(amount => ODataAggregationHandler.WithCanonicalDecimals(Feature(amount), AmountField).Attributes["amount"]!)
            .Select(ODataAggregationHandler.GetDistinctKey)
            .Distinct();

        keys.Should().ContainSingle();
        ODataAggregationHandler.WithCanonicalDecimals(Feature("1.00"), []).Attributes["amount"].Should().Be("1.00");
    }

    [UnitTheory]
    [InlineData("-001.2500", "-1.25")]
    [InlineData("-0.00", "0")]
    [InlineData(".5", "0.5")]
    [InlineData("+12", "12")]
    public void ODataDecimalText_Parse_SpellsEqualValuesOneWay(string text, string canonical)
        => ODataDecimalText.Parse(text)!.ToString().Should().Be(canonical);

    [UnitTheory]
    [InlineData("1e5")]
    [InlineData("--1")]
    [InlineData("1.2.3")]
    [InlineData("abc")]
    [InlineData(".")]
    public void ODataDecimalText_Parse_RefusesTextThatIsNotADecimal(string text)
        => ODataDecimalText.Parse(text).Should().BeNull();

    [UnitTheory]
    [InlineData("price eq 12.5", new[] { "12.50" })]
    [InlineData("price eq '12.50'", new[] { "12.50" })]
    [InlineData("price ne '12.50'", new[] { "8.25", "20.0" })]
    [InlineData("price in ('8.25', '12.5')", new[] { "8.25", "12.50" })]
    [InlineData("price gt 10", new[] { "12.50", "20.0" })]
    [InlineData("price gt '10'", new[] { "12.50", "20.0" })]
    [InlineData("price lt 12.5", new[] { "8.25" })]
    [InlineData("price lt '12.5'", new[] { "8.25" })]
    public void Shape_FilterOverDecimalGroupKey_MatchesStoredTextDecimals(string filter, string[] expected)
    {
        var result = new ODataAggregationResult
        {
            Value =
            [
                new Dictionary<string, object?> { ["price"] = "8.25" },
                new Dictionary<string, object?> { ["price"] = "12.50" },
                new Dictionary<string, object?> { ["price"] = "20.0" }
            ]
        };
        var groupBy = new ParsedAggregation { Type = AggregationType.GroupBy, GroupByFields = ["price"] };
        var decimals = new HashSet<string>(["price"], StringComparer.OrdinalIgnoreCase);
        var queryService = CreateQueryService();

        var shaped = ODataApplyResultShaper.Shape(
            result,
            new ODataApplyResultSchema(groupBy, decimals),
            new ODataApplyResultOptions(null, new ODataResultPage(null, null), ODataResultCount.Included)
            {
                Filter = filter,
                ApplyFilter = queryService.ApplyBasicFilter
            });

        shaped.Count.Should().Be(expected.Length);
        shaped.Value.Cast<Dictionary<string, object?>>()
            .Select(row => row["price"])
            .Should().Equal(expected);
    }

    [UnitTheory]
    [InlineData("minPrice eq 12.5", new[] { "b" })]
    [InlineData("minPrice eq '12.50'", new[] { "b" })]
    [InlineData("maxPrice gt 15", new[] { "b", "c" })]
    [InlineData("maxPrice gt '15'", new[] { "b", "c" })]
    [InlineData("minPrice lt 10", new[] { "a" })]
    public void Shape_FilterOverDecimalMinMaxAliases_MatchesStoredTextDecimals(string filter, string[] expectedGroups)
    {
        var result = new ODataAggregationResult
        {
            Value =
            [
                new Dictionary<string, object?> { ["dept"] = "a", ["minPrice"] = "5.5", ["maxPrice"] = "9.75" },
                new Dictionary<string, object?> { ["dept"] = "b", ["minPrice"] = "12.50", ["maxPrice"] = "18.0" },
                new Dictionary<string, object?> { ["dept"] = "c", ["minPrice"] = "16.0", ["maxPrice"] = "25.0" }
            ]
        };
        var groupBy = new ParsedAggregation
        {
            Type = AggregationType.GroupBy,
            GroupByFields = ["dept"],
            Aggregates =
            [
                new AggregateExpression { Field = "price", Function = "min", Alias = "minPrice" },
                new AggregateExpression { Field = "price", Function = "max", Alias = "maxPrice" }
            ]
        };
        var decimals = new HashSet<string>(["price"], StringComparer.OrdinalIgnoreCase);
        var queryService = CreateQueryService();

        var shaped = ODataApplyResultShaper.Shape(
            result,
            new ODataApplyResultSchema(groupBy, decimals),
            new ODataApplyResultOptions(null, new ODataResultPage(null, null), ODataResultCount.Omitted)
            {
                Filter = filter,
                ApplyFilter = queryService.ApplyBasicFilter
            });

        shaped.Value.Cast<Dictionary<string, object?>>()
            .Select(row => row["dept"])
            .Should().Equal(expectedGroups);
    }

    private static ODataQueryService CreateQueryService()
    {
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(
            filterService,
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        return new ODataQueryService(filterService, adapter, Substitute.For<IQueryProcessor>());
    }

    private static readonly string[] AmountField = ["amount"];

    private static readonly string[] OneAtDifferentScales = ["1.0", "1.00", "001"];

    private static Honua.Core.Features.FeatureStore.Domain.Feature Feature(string amount) => new()
    {
        Id = 1,
        Geometry = null,
        Attributes = ImmutableDictionary<string, object?>.Empty.Add("amount", amount)
    };

    private static readonly HashSet<string> NoDecimals = [];

    private static readonly string[] TinyNumbers = ["0", "1e-29", "2e-29"];

    private static Dictionary<string, object?> Amount(string amount) => new() { ["amount"] = amount };

    private static Dictionary<string, object?> Row(long objectId) => new() { ["objectid"] = objectId };
}
