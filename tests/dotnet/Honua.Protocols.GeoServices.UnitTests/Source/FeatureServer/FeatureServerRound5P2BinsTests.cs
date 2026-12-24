// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerRound5P2BinsTests
{
    [UnitTest]
    public async Task HandleQueryBinsCore_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        BinDefinition? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryBinsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Do<BinDefinition>(b => captured = b), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["bin"] = """{"classificationBin":{"field":"CATEGORY"}}""",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryBinsCore", context, values);
        await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        captured.Should().NotBeNull();
        captured!.Value.Field.Should().Be("category");
    }

    [UnitTest]
    public async Task HandleQueryDateBinsCore_MixedCaseBinFieldName_CanonicalizesToSchemaCase()
    {
        DateBinDefinition? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryDateBinsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Do<DateBinDefinition>(b => captured = b), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader, HonuaEdition.Pro);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["binField"] = "OBSERVED_AT",
            ["bin"] = """{"calendarBin":{"unit":"day"}}""",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryDateBinsCore", context, values);
        await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        captured.Should().NotBeNull();
        captured!.Value.BinField.Should().Be("observed_at");
    }

    [UnitTheory]
    [InlineData("HandleQueryBinsCore", """{"fixedIntervalBin":{"field":"objectid","start":0,"intervalSize":1}}""", 3)]
    [InlineData("HandleQueryBinsCore", """{"classificationBin":{"field":"category"}}""", 3)]
    [InlineData("HandleQueryBinsCore", """{"classificationBin":{"field":"category"}}""", 2)]
    [InlineData("HandleQueryDateBinsCore", """{"calendarBin":{"unit":"day"}}""", 3)]
    [InlineData("HandleQueryDateBinsCore", """{"calendarBin":{"unit":"day"}}""", 2)]
    public async Task HandleQueryBins_MoreBinsThanTheRecordLimit_ReturnsTheLimitAndSaysSo(
        string handler, string bin, int binCount)
    {
        const int maxRecordCount = 2;
        FeatureQuery? captured = null;
        var bins = Enumerable.Range(0, binCount)
            .Select(IReadOnlyDictionary<string, object?> (index) => new Dictionary<string, object?> { ["boundary"] = index, ["count"] = 1L })
            .ToImmutableArray();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryBinsAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(query => captured = query), Arg.Any<BinDefinition>(), Arg.Any<CancellationToken>())
            .Returns(bins);
        reader.QueryDateBinsAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(query => captured = query), Arg.Any<DateBinDefinition>(), Arg.Any<CancellationToken>())
            .Returns(bins);
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader, HonuaEdition.Pro, new QueryLimits { MaxRecordCount = maxRecordCount });
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["binField"] = "observed_at",
            ["bin"] = bin,
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync(handler, context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        captured!.Value.Limit.Should().Be(maxRecordCount + 1);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(maxRecordCount);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().Be(binCount > maxRecordCount);
    }

    [UnitTest]
    public void ParseSpatialAggregationSummaryItem_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(Substitute.For<IFeatureReader>(), HonuaEdition.Pro);
        using var document = JsonDocument.Parse("""{"id":"byCat","kind":"category","field":"CATEGORY"}""");
        var parseMethod = typeof(FeatureServerEndpoints).GetMethod("ParseSpatialAggregationSummaryItem", BindingFlags.NonPublic | BindingFlags.Static)!;
        var inputType = parseMethod.GetParameters()[0].ParameterType;
        var input = Activator.CreateInstance(inputType)!;
        inputType.GetProperty("Context")!.SetValue(input, context);
        inputType.GetProperty("Resource")!.SetValue(input, FeatureServerRound5P2TestHost.CreateResource());
        inputType.GetProperty("Element")!.SetValue(input, document.RootElement);
        inputType.GetProperty("SeenIds")!.SetValue(input, new HashSet<string>(StringComparer.Ordinal));
        inputType.GetProperty("TotalBucketSubQueries")!.SetValue(input, 0);

        var parsed = parseMethod.Invoke(null, [input])!;
        var definition = (SpatialAggregationSummaryDefinition?)parsed.GetType().GetProperty("Definition")!.GetValue(parsed);

        definition.Should().NotBeNull();
        definition!.Value.Field.Should().Be("category");
    }

    [UnitTest]
    public void TryParseSpatialAggregationGroupBy_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(Substitute.For<IFeatureReader>(), HonuaEdition.Pro);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["groupBy"] = """[{"field":"CATEGORY"}]"""
        };
        var method = typeof(FeatureServerEndpoints).GetMethod("TryParseSpatialAggregationGroupBy", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [context, values, FeatureServerRound5P2TestHost.CreateResource(), null, null];

        ((bool)method.Invoke(null, args)!).Should().BeTrue();
        var first = ((System.Collections.IEnumerable)args[3]!).Cast<object>().Single();
        first.GetType().GetProperty("Field")!.GetValue(first).Should().Be("category");
    }

    [UnitTest]
    public void TryParseBinDefinition_DateBinFixedBinOrigin_PreservesOrigin()
    {
        const long originMs = 1_704_067_200_000L;
        var method = typeof(FeatureServerEndpoints).GetMethod("TryParseBinDefinition", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = ["{\"dateBin\":{\"field\":\"observed_at\",\"fixedBin\":{\"intervalCount\":7,\"intervalUnit\":\"days\",\"origin\":" + originMs + "}}}", default(BinDefinition), null];

        ((bool)method.Invoke(null, args)!).Should().BeTrue();
        var binDef = (BinDefinition)args[1]!;
        binDef.DateBin.Should().NotBeNull();
        binDef.DateBin!.Value.FixedIntervalOrigin.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(originMs));
    }

    [UnitTheory]
    [InlineData("""{"calendarBin":{"unit":"day","timezone":"America/New_York"}}""", "timezone")]
    [InlineData("""{"calendarBin":{"unit":"day","offset":3}}""", "offset")]
    public void TryParseDateBin_UnsupportedCalendarBinMembers_ReturnsFalse(string binJson, string expectedMember)
    {
        FeatureServerEndpoints.TryParseDateBin(binJson, "observed_at", out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace().And.Contain(expectedMember);
    }

    [UnitTheory]
    [InlineData("""{"dateBin":{"field":"observed_at","calendarBin":{"unit":"day","timezone":"America/New_York"}}}""", "timezone")]
    [InlineData("""{"dateBin":{"field":"observed_at","calendarBin":{"unit":"day","offset":3}}}""", "offset")]
    [InlineData("""{"dateBin":{"field":"observed_at","fixedBin":{"intervalCount":7,"intervalUnit":"days","origin":"bad"}}}""", "origin")]
    public void TryParseBinDefinition_UnsupportedOrInvalidDateBinMembers_ReturnsFalse(string binJson, string expectedMember)
    {
        var method = typeof(FeatureServerEndpoints).GetMethod("TryParseBinDefinition", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [binJson, default(BinDefinition), null];

        ((bool)method.Invoke(null, args)!).Should().BeFalse();
        ((string?)args[2]).Should().NotBeNullOrWhiteSpace().And.Contain(expectedMember);
    }

    [UnitTest]
    public void TryParseDateBin_CalendarBinUtcTimezone_Succeeds()
    {
        FeatureServerEndpoints.TryParseDateBin("""{"calendarBin":{"unit":"day","timezone":"UTC"}}""", "observed_at", out var dateBin, out var error)
            .Should().BeTrue();
        error.Should().BeNull();
        dateBin.CalendarUnit.Should().Be("day");
    }
}
