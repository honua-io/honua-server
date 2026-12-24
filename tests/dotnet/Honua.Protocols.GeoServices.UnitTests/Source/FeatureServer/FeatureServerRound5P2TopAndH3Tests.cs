// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerRound5P2TopAndH3Tests
{
    private const string TopFilterJson = """{"groupByFields":"category","topCount":2,"orderByFields":"objectid desc"}""";

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnExtentOnlyTrue_ReturnsBadRequest()
    {
        var reader = Substitute.For<IFeatureReader>();
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = TopFilterJson,
            ["returnExtentOnly"] = "true",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain(detail => detail != null && detail.Contains("returnExtentOnly", StringComparison.OrdinalIgnoreCase));
        await reader.DidNotReceive().QueryTopFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnExtentOnlyFalse_Succeeds()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryTopFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Empty());
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = TopFilterJson,
            ["returnExtentOnly"] = "false",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        await reader.Received(1).QueryTopFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnCountOnly_UsesCountReaderWithoutMaterializingFeatures()
    {
        FeatureQuery? captured = null;
        var reader = Substitute.For<IFeatureReader, ITopFeaturesCountReader>();
        ((ITopFeaturesCountReader)reader)
            .CountTopFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(42L);
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = TopFilterJson,
            ["returnCountOnly"] = "true",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        await ((ITopFeaturesCountReader)reader).Received(1)
            .CountTopFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.DidNotReceive().QueryTopFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        captured.Should().NotBeNull();
        captured!.Value.ExcludeGeometry.Should().BeTrue();
        captured.Value.OutFields!.Value.Should().BeEmpty();
        document.RootElement.GetProperty("count").GetInt64().Should().Be(42);
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnIdsOnly_CapsLimitAndOmitsGeometry()
    {
        FeatureQuery? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryTopFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(
                100_001,
                [.. Enumerable.Range(1, 100_001).Select(id => Feature.Create(id, geometry: null))]));
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = TopFilterJson,
            ["returnIdsOnly"] = "true",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        captured.Should().NotBeNull();
        captured!.Value.Limit.Should().Be(100_001);
        captured.Value.ExcludeGeometry.Should().BeTrue();
        captured.Value.OutFields!.Value.Should().BeEmpty();
        document.RootElement.GetProperty("objectIds").GetArrayLength().Should().Be(100_000);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleQueryH3Core_RowsExceedMaxCells_TrimsAndSetsExceededTransferLimit()
    {
        const int maxCells = 3;
        H3AggregationQuery? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryH3Async(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Do<H3AggregationQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(BuildH3Rows(maxCells + 1));
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader, HonuaEdition.Pro, new QueryLimits { MaxH3CellsPerQuery = maxCells });
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = "7",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryH3Core", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        captured.Should().NotBeNull();
        captured!.Value.MaxCells.Should().Be(maxCells + 1);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(maxCells);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleQueryH3Core_RowsWithinMaxCells_ReportsNotExceeded()
    {
        const int maxCells = 3;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryH3Async(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<H3AggregationQuery>(), Arg.Any<CancellationToken>())
            .Returns(BuildH3Rows(maxCells));
        var context = FeatureServerRound5P2TestHost.BuildHttpContext(reader, HonuaEdition.Pro, new QueryLimits { MaxH3CellsPerQuery = maxCells });
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = "7",
            ["f"] = "json"
        };

        var result = await FeatureServerRound5P2TestHost.InvokeCoreHandlerAsync("HandleQueryH3Core", context, values);
        using var document = await FeatureServerRound5P2TestHost.ExecuteJsonAsync(result, context);

        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(maxCells);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeFalse();
    }

    private static ImmutableArray<IReadOnlyDictionary<string, object?>> BuildH3Rows(int count)
        => [.. Enumerable.Range(1, count).Select(i =>
            (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["cellIndex"] = $"cell-{i}",
                ["count"] = i
            })];
}
