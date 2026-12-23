// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Security;

// The test database has no H3 extension, so the stores are replaced by ones that record the published layer they read for.
[Collection("Database")]
[Operation(Operations.QueryH3)]
public sealed class PublishedLayerH3Tests : IAsyncLifetime
{
    private readonly PublishedLayerReadFixture _fixture = new();
    private readonly List<string?> _layersRead = [];

    public async Task InitializeAsync()
    {
        var checker = Substitute.For<IH3CapabilityChecker>();
        checker.IsH3AvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        _fixture.App.ReplaceService(checker).ReplaceService(CreateReader()).ReplaceService(CreateTileProvider());
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.FeatureServer)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/h3")]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    [InlineData("/ogc/features/collections/1/h3?resolution=5", "pub-layer-1")]
    [InlineData("/tiles/1/h3/0/0/0.mvt", "pub-feature-1")]
    public async Task H3_LayerPublishedTwice_ReadsForThePublishedLayer(string url, string publishedLayer)
    {
        using var response = await _fixture.App.Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _layersRead.Should().Equal(publishedLayer);
    }

    private IFeatureReader CreateReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryH3Async(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<H3AggregationQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _layersRead.Add(LayerDefinitionFilterScope.Current?.Metadata.Id);
                return ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty;
            });
        return reader;
    }

    private ITileProvider CreateTileProvider()
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetH3MvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<FeatureQuery?>(),
                Arg.Any<TileOptions>(), Arg.Any<TileLimits>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _layersRead.Add(LayerDefinitionFilterScope.Current?.Metadata.Id);
                return (byte[]?)[0x1A, 0x02, 0x28, 0x29];
            });
        return provider;
    }
}
