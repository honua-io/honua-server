// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
[Collection("Database")]
public sealed class OgcFeaturesExhaustedPageTests(OgcFeaturesExhaustedPageTests.Fixture fixture)
    : IClassFixture<OgcFeaturesExhaustedPageTests.Fixture>
{
    public sealed class Fixture : IAsyncLifetime
    {
        public IFeatureReader Reader { get; } = Substitute.For<IFeatureReader, IStreamingFeatureStore, ICountedFeatureStreamReader>();
        public WebAppFixture App { get; }

        public Fixture()
        {
            var provider = Substitute.For<IFeatureDataProvider>();
            provider.ProviderName.Returns(DataProviderNames.Postgis);
            provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
            provider.Reader.Returns(Reader);
            App = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureServices(services =>
            {
                services.AddSingleton(Reader);
                services.AddSingleton((IStreamingFeatureStore)Reader);
                services.AddSingleton<IFeatureDataProviderRegistry>(new FeatureDataProviderRegistry([provider]));
            });
        }

        public Task InitializeAsync() => App.InitializeAsync();
        public Task DisposeAsync() => App.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData(0, 100)]
    [InlineData(50, 100)]
    [InlineData(200, 200)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ExactPreflightExhaustsPage_DoesNotReadOrCountAgain(int matches, int offset)
    {
        ((ICountedFeatureStreamReader)fixture.Reader).CanResolveEmptyPageFromCount(Arg.Any<FeatureQuery>()).Returns(true);
        await AssertPageAsync((1000, offset), matches, QueryResult<Feature>.Empty());

        await fixture.Reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_OneRemainingMatch_ReadsLastRow()
    {
        ((ICountedFeatureStreamReader)fixture.Reader).CanResolveEmptyPageFromCount(Arg.Any<FeatureQuery>()).Returns(true);
        var last = Feature.Create(101, null, ImmutableDictionary<string, object?>.Empty);
        await AssertPageAsync((1000, 100), 101, QueryResult<Feature>.Create(101, [last]));

        await fixture.Reader.Received(1).QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData(101)]
    [InlineData(0)]
    [InlineData(201)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_SparseCountedPage_UsesReconciledTotalAndReleasesPage(int remaining)
    {
        var reader = (ICountedFeatureStreamReader)fixture.Reader;
        var page = Substitute.For<IBufferedCountedFeaturePage>();
        page.TotalCount.Returns(101);
        var items = Enumerable.Range(101, Math.Max(0, remaining - 100))
            .Select(id => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty));
        var buffered = QueryResult<Feature>.Create(remaining, [.. items]);
        page.ReadBufferedAsync(Arg.Any<CancellationToken>()).Returns(buffered);
        fixture.Reader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(buffered);
        fixture.Reader.CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(remaining);
#pragma warning disable CA2012 // NSubstitute setup for a ValueTask-returning member.
        reader.TryOpenCountedPageAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<ICountedFeaturePage?>(page));
#pragma warning restore CA2012
        fixture.Reader.ClearReceivedCalls();
        try
        {
            await AssertPayloadAsync((1000, 100), remaining, buffered);

            await page.Received(1).ReadBufferedAsync(Arg.Any<CancellationToken>());
            await page.Received(1).DisposeAsync();
            await fixture.Reader.DidNotReceive().CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
            await fixture.Reader.DidNotReceive().QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        }
        finally
        {
#pragma warning disable CA2012 // NSubstitute setup for a ValueTask-returning member.
            reader.TryOpenCountedPageAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult<ICountedFeaturePage?>(null));
#pragma warning restore CA2012
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_EmptyPageWithoutPreflight_StillResolvesAmbiguousTotal()
    {
        ((ICountedFeatureStreamReader)fixture.Reader).CanResolveEmptyPageFromCount(Arg.Any<FeatureQuery>()).Returns(true);
        await AssertPageAsync((100, 100), 50, QueryResult<Feature>.Empty());

        await fixture.Reader.Received(1).QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ReaderRequiresPageValidation_StillReadsPage()
    {
        ((ICountedFeatureStreamReader)fixture.Reader).CanResolveEmptyPageFromCount(Arg.Any<FeatureQuery>()).Returns(false);
        await AssertPageAsync((1000, 100), 50, QueryResult<Feature>.Create(50, []));

        await fixture.Reader.Received(1).QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private async Task AssertPageAsync((int Limit, int Offset) page, int matches, QueryResult<Feature> buffered)
    {
        var reader = fixture.Reader;
        reader.CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns((long)matches);
        reader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(buffered);
        reader.ClearReceivedCalls();

        await AssertPayloadAsync(page, matches, buffered);
        await reader.Received(1).CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private async Task AssertPayloadAsync((int Limit, int Offset) page, int matches, QueryResult<Feature> buffered)
    {
        using var response = await fixture.App.Client.GetAsync(
            $"/ogc/features/collections/0/items?f=geojson&bbox=-5,-5,5,5&limit={page.Limit}&offset={page.Offset}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(matches);
        root.GetProperty("numberReturned").GetInt32().Should().Be(buffered.Items.Length);
        root.GetProperty("features").GetArrayLength().Should().Be(buffered.Items.Length);
        var relations = root.GetProperty("links").EnumerateArray().Select(link => link.GetProperty("rel").GetString());
        relations.Should().Contain("prev").And.NotContain("next");
    }
}
