// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class ProviderRoutedTileAndH3EndpointTests
{
    private const int MaxH3Cells = 100;
    private const int FullResolution = 8;
    private const int CrowdedResolution = 9;

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/h3")]
    public async Task OgcH3_MoreCellsThanTheLimit_ReturnsTheLimitAndSaysSo()
    {
        using var document = await GetOgcH3Async(CrowdedResolution);

        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(MaxH3Cells);
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(MaxH3Cells);
        document.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.QueryH3)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/h3")]
    public async Task OgcH3_ExactlyTheLimit_IsNotReportedAsTruncated()
    {
        using var document = await GetOgcH3Async(FullResolution);

        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(MaxH3Cells);
        document.RootElement.TryGetProperty("truncated", out _).Should().BeFalse();
    }

    private async Task<JsonDocument> GetOgcH3Async(int resolution)
    {
        var response = await _fixture.App.Client.GetAsync($"/ogc/features/collections/41/h3?resolution={resolution}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    public sealed partial class Fixture
    {
        // The reader honours MaxCells as the provider does.
        private void ConfigureCrowdedH3Resolutions()
        {
            ReturnCells(FullResolution, MaxH3Cells);
            ReturnCells(CrowdedResolution, MaxH3Cells * 2);
        }

        private void ReturnCells(int resolution, int cellCount)
            => SecondaryReader.QueryH3Async(
                    Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Is<H3AggregationQuery>(query => query.Resolution == resolution), Arg.Any<CancellationToken>())
                .Returns(call => Enumerable.Range(0, Math.Min(cellCount, call.Arg<H3AggregationQuery>().MaxCells ?? cellCount))
                    .SelectMany(index => CreateH3Rows($"cell-{index}"))
                    .ToImmutableArray());
    }
}
