// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Collection("Database")]
[Protocol(TestProtocols.Stac)]
public sealed class StacPagingRegressionTests : IAsyncLifetime
{
    private const int RowsBeyondEveryPagingLimit = 1_100_000;
    private static readonly string[] SearchCollections = ["0", "1"];
    private int _rows = 3;
    private readonly IFeatureReader _reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
    private readonly WebAppFixture _fixture;

    public StacPagingRegressionTests()
    {
        _reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var page = Page(call.ArgAt<int>(0), call.ArgAt<FeatureQuery>(1));
                return QueryResult<Feature>.Create(3, page.Items, page.HasMoreResults);
            });
        _reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(3L);
        ((IPagedFeatureReader)_reader).QueryPageAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => Page(call.ArgAt<int>(0), call.ArgAt<FeatureQuery>(1)));
        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns("postgis");
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);
        provider.Reader.Returns(_reader);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(_reader);
        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IFeatureDataProvider>();
            services.AddSingleton(provider);
            // Collection metadata reads extents through the directly injected reader.
            services.RemoveAll<IFeatureReader>();
            services.AddSingleton(_reader);
            services.PostConfigure<StacOptions>(options => options.NumberMatchedPolicy = StacNumberMatchedPolicy.OmitWhenExpensive);
        });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var primaryPublication = snapshot.Graph.Publications.First(p => p.LayerIndex == 0);
        var primaryBinding = snapshot.Graph.StorageBindings.First(b => b.ResourceId == primaryPublication.ResourceId && b.StorageLayerId.HasValue);
        var secondaryPublication = snapshot.Graph.Publications.First(p => p.LayerIndex == 1);
        var secondaryBinding = primaryBinding with
        {
            Metadata = primaryBinding.Metadata with { Id = $"{primaryBinding.Metadata.Id}-paging-secondary" },
            ResourceId = secondaryPublication.ResourceId,
            StorageLayerId = 1
        };
        _fixture.GetService<TestMetadataV2GraphProvider>().SetGraph(snapshot.Graph with
        {
            Publications = snapshot.Graph.Publications.Select(p => p.LayerIndex is 0 or 1
                ? p with { StorageBindingId = p.LayerIndex == 0 ? primaryBinding.Metadata.Id : secondaryBinding.Metadata.Id }
                : p).ToArray(),
            StorageBindings = [.. snapshot.Graph.StorageBindings, secondaryBinding],
            Revision = snapshot.Graph.Revision + 1
        }, schema: _fixture.CurrentSchema);
        _reader.ClearReceivedCalls();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task ExactCounts_CrossCollectionOffset_DoesNotCountThePageCollectionTwice()
    {
        _fixture.GetService<IOptions<StacOptions>>().Value.NumberMatchedPolicy = StacNumberMatchedPolicy.Exact;
        var response = await _fixture.Client.GetAsync("/stac/search?collections=0,1&limit=1&offset=4");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(6);
        json.RootElement.GetProperty("features")[0].GetProperty("id").GetString().Should().Be("1-1");
        await _reader.Received(1).CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await _reader.Received(1).CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await _reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
        await ((IPagedFeatureReader)_reader).Received(1).QueryPageAsync(
            1, Arg.Is<FeatureQuery>(query => query.Offset == 1 && query.Limit == 1), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData("get", 0, 4, true)]
    [InlineData("get", 2, 2, true)]
    [InlineData("get", 3, 2, true)]
    [InlineData("get", 4, 2, false)]
    [InlineData("get", 8, 0, false)]
    [InlineData("post", 2, 2, true)]
    [InlineData("post", 4, 2, false)]
    [InlineData("items", 0, 2, true)]
    [InlineData("items", 2, 1, false)]
    [Endpoint("GET /stac/search")]
    [Endpoint("POST /stac/search")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Operation(Operations.StacSearch)]
    public async Task OptionalCounts_PageAcrossCollectionsWithoutCounting(string route, int offset, int returned, bool hasNext)
    {
        var limit = returned == 4 ? 4 : 2;
        var response = route switch
        {
            "items" => await _fixture.Client.GetAsync($"/stac/collections/0/items?limit={limit}&offset={offset}"),
            "get" => await _fixture.Client.GetAsync($"/stac/search?collections=0,1&limit={limit}&offset={offset}"),
            _ => await _fixture.Client.PostAsJsonAsync("/stac/search", new { collections = SearchCollections, limit, token = $"offset:{offset}" })
        };
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        var root = json.RootElement;
        root.GetProperty("numberReturned").GetInt32().Should().Be(returned);
        root.TryGetProperty("numberMatched", out _).Should().BeFalse();
        root.GetProperty("context").TryGetProperty("matched", out _).Should().BeFalse();
        root.GetProperty("links").EnumerateArray().Any(link => link.GetProperty("rel").GetString() == "next")
            .Should().Be(hasNext);
        root.GetProperty("features").EnumerateArray().Select(item => item.GetProperty("id").GetString())
            .Should().Equal(Enumerable.Range(0, route == "items" ? 3 : 6).Skip(offset).Take(limit)
                .Select(i => $"{i / 3}-{i % 3}"));
        await _reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
        await _reader.DidNotReceiveWithAnyArgs().CountAsync(default, default!, default);
    }

    [IntegrationTheory]
    [InlineData("get-offset", "100000000", 2)]
    [InlineData("get-offset", "9999", 2)]
    [InlineData("get-next", "2147483647", 10000)]
    [InlineData("get-token", "2000000000", 10000)]
    [InlineData("post", "2000000000", 10000)]
    [InlineData("post", "2147483647", 1)]
    [Endpoint("GET /stac/search")]
    [Endpoint("POST /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task CrossCollectionSortBy_OffsetBeyondWindowBudget_IsRejectedBeforeAnyRead(string route, string offset, int limit)
    {
        var response = route switch
        {
            "get-offset" => await _fixture.Client.GetAsync($"/stac/search?collections=0,1&sortby=name&limit={limit}&offset={offset}"),
            "get-next" => await _fixture.Client.GetAsync($"/stac/search?collections=0,1&sortby=name&limit={limit}&next=offset:{offset}"),
            "get-token" => await _fixture.Client.GetAsync($"/stac/search?sortby=name&limit={limit}&token=offset:{offset}"),
            _ => await _fixture.Client.PostAsJsonAsync("/stac/search", new
            {
                sortby = new[] { new { field = "name", direction = "asc" } },
                limit,
                token = $"offset:{offset}"
            })
        };

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("Narrow collections to a single collection");
        RequestedLimits().Should().BeEmpty("an out-of-budget cross-collection sort must not read any collection");
    }

    [IntegrationTheory]
    [InlineData("/stac/search?collections=0,1&sortby=name&limit=10&offset=9980")]
    [InlineData("/stac/search?collections=0,1&limit=10&offset=9990")]
    [InlineData("/stac/collections/0/items?limit=10&offset=999990")]
    [Endpoint("GET /stac/search")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Operation(Operations.StacSearch)]
    public async Task NextLink_BelowThePagingLimit_LeadsToAPage(string path)
    {
        _rows = RowsBeyondEveryPagingLimit;

        var next = await ReadNextLinkAsync(path);

        using var followed = await _fixture.Client.GetAsync(next);
        followed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [InlineData("/stac/search?collections=0,1&sortby=name&limit=10&offset=9990")]
    [InlineData("/stac/search?collections=0,1&limit=10&offset=9995")]
    [InlineData("/stac/collections/0/items?limit=10&offset=999995")]
    [Endpoint("GET /stac/search")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Operation(Operations.StacSearch)]
    public async Task NextLink_AtThePagingLimit_IsLeftOut(string path)
    {
        _rows = RowsBeyondEveryPagingLimit;

        (await ReadNextLinkAsync(path)).Should().BeNull();
    }

    private async Task<string?> ReadNextLinkAsync(string path)
    {
        using var page = JsonDocument.Parse(await _fixture.Client.GetStringAsync(path));
        return page.RootElement.GetProperty("links").EnumerateArray()
            .Where(link => link.GetProperty("rel").GetString() == "next")
            .Select(link => link.GetProperty("href").GetString())
            .SingleOrDefault();
    }

    [IntegrationTheory]
    [InlineData("/stac/search?limit=abc", "limit must be a valid integer.")]
    [InlineData("/stac/search?limit=1.5", "limit must be a valid integer.")]
    [InlineData("/stac/search?offset=abc", "offset must be a valid integer.")]
    [InlineData("/stac/search?offset=-1", "offset must be greater than or equal to 0.")]
    [InlineData("/stac/collections/0/items?limit=abc", "limit must be a valid integer.")]
    [InlineData("/stac/collections/0/items?offset=-1", "offset must be greater than or equal to 0.")]
    [Endpoint("GET /stac/search")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Operation(Operations.StacSearch)]
    public async Task InvalidPagingParameter_ReturnsProblemBodyBeforeAnyRead(string path, string expectedDetail)
    {
        var response = await _fixture.Client.GetAsync(path);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(content);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(expectedDetail);
        RequestedLimits().Should().BeEmpty("an invalid paging parameter must not read any collection");
    }

    [IntegrationTheory]
    [InlineData("/stac?f=bogus")]
    [InlineData("/stac/collections?f=bogus")]
    [InlineData("/stac/collections/0?f=bogus")]
    [InlineData("/stac/collections/0/items?f=bogus")]
    [InlineData("/stac/search?f=bogus")]
    [Endpoint("GET /stac")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /stac/search")]
    [Operation(Operations.StacCatalog)]
    [Operation(Operations.StacSearch)]
    public async Task UnknownFormat_ReturnsProblemBodyNamingTheFormat(string path)
    {
        var response = await _fixture.Client.GetAsync(path);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(content);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(
            "Unsupported format 'bogus'. Supported formats: json, geojson.");
        RequestedLimits().Should().BeEmpty("an unsupported format must not read any collection");
    }

    [IntegrationTheory]
    [InlineData("/stac/search?f=json")]
    [InlineData("/stac/search?f=geojson")]
    [InlineData("/stac/search?f=application/geo%2Bjson")]
    [InlineData("/stac/collections?f=application/json")]
    [Endpoint("GET /stac/search")]
    [Endpoint("GET /stac/collections")]
    [Operation(Operations.StacCatalog)]
    [Operation(Operations.StacSearch)]
    public async Task JsonFormat_IsServed(string path)
    {
        var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTheory]
    [InlineData("get-offset")]
    [InlineData("get-next")]
    [InlineData("post")]
    [Endpoint("GET /stac/search")]
    [Endpoint("POST /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task OmitWhenExpensive_MultiCollectionOffsetAboveBudget_RejectedBeforeAnyRead(string route)
    {
        var excessiveOffset = StacConstants.MaxOmitCountSearchOffset + 1;
        var response = route switch
        {
            "get-offset" => await _fixture.Client.GetAsync($"/stac/search?collections=0,1&limit=2&offset={excessiveOffset}"),
            "get-next" => await _fixture.Client.GetAsync($"/stac/search?collections=0,1&limit=2&next=offset:{excessiveOffset}"),
            _ => await _fixture.Client.PostAsJsonAsync("/stac/search", new
            {
                collections = SearchCollections,
                limit = 2,
                token = $"offset:{excessiveOffset}"
            })
        };

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        RequestedLimits().Should().BeEmpty("an excessive multi-collection omit-count offset must not scan any collection");
    }

    [IntegrationTheory]
    [InlineData("get", 0, 2)]
    [InlineData("get", 9999, 1)]
    [InlineData("post", 9998, 2)]
    [Endpoint("GET /stac/search")]
    [Endpoint("POST /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task CrossCollectionSortBy_WithinWindowBudget_ReadsAtMostOneBoundedWindowPerCollection(string route, int offset, int limit)
    {
        var response = route == "get"
            ? await _fixture.Client.GetAsync($"/stac/search?collections=0,1&sortby=name&limit={limit}&offset={offset}")
            : await _fixture.Client.PostAsJsonAsync("/stac/search", new
            {
                collections = SearchCollections,
                sortby = new[] { new { field = "name", direction = "asc" } },
                limit,
                token = $"offset:{offset}"
            });

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var limits = RequestedLimits();
        limits.Should().HaveCount(2, "each collection contributes one ordered prefix");
        limits.Should().AllSatisfy(requested => requested.Should().Be(offset + limit + 1)
            .And.BeLessThanOrEqualTo(StacConstants.MaxSearchLimit + 1));
    }

    [IntegrationTheory]
    [InlineData("get")]
    [InlineData("post")]
    [Endpoint("GET /stac/search")]
    [Endpoint("POST /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task UnscopedSearch_SkipsCollectionWhoseTableIsMissing(string route)
    {
        StubMissingTable(layerId: 1);
        var response = route == "get"
            ? await _fixture.Client.GetAsync("/stac/search?limit=100")
            : await _fixture.Client.PostAsJsonAsync("/stac/search", new { limit = 100 });

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        var ids = json.RootElement.GetProperty("features").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        ids.Should().Contain(["0-0", "0-1", "0-2"]).And.NotContain(id => id!.StartsWith("1-", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task ScopedSearch_NamingCollectionWhoseTableIsMissing_StillFails()
    {
        StubMissingTable(layerId: 1);
        var response = await _fixture.Client.GetAsync("/stac/search?collections=0,1&limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        await ((IPagedFeatureReader)_reader).Received().QueryPageAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task UnscopedSearch_SkipsEveryCollectionWhoseTableIsMissing()
    {
        var listed = ListedLayerIds(await _fixture.Client.GetStringAsync("/stac/collections"));
        listed.Should().HaveCountGreaterThan(2, "two or more collections must be missing beside a healthy one");
        StubMissingTables(() => Arg.Is<int>(layerId => layerId != 0));

        var response = await _fixture.Client.GetAsync("/stac/search?limit=100");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).Should().NotBeEmpty()
            .And.OnlyContain(id => id!.StartsWith("0-", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /stac/search")]
    [Operation(Operations.StacSearch)]
    public async Task UnscopedSearch_WhenEveryTableIsMissing_StillFails()
    {
        var listed = ListedLayerIds(await _fixture.Client.GetStringAsync("/stac/collections"));
        StubMissingTables(() => Arg.Is<int>(layerId => listed.Contains(layerId)));

        var response = await _fixture.Client.GetAsync("/stac/search?limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [IntegrationTest]
    [Endpoint("GET /stac/collections")]
    [Operation(Operations.Query)]
    public async Task CollectionsListing_LeavesOutCollectionWhoseTableIsMissing()
    {
        StubMissingTemporalTable(layerId: 1);
        var response = await _fixture.Client.GetAsync("/stac/collections");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        ListedCollectionIds(content).Should().Contain("0").And.NotContain("1");
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        await _reader.Received().GetTemporalExtentAsync(1, Arg.Any<string>(), Arg.Any<TemporalPropertyType>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /stac/collections")]
    [Operation(Operations.Query)]
    public async Task CollectionsListing_AfterMissingTableIsRestored_ListsCollectionWithoutMetadataChange()
    {
        StubMissingTemporalTable(layerId: 1);
        var partial = await _fixture.Client.GetAsync("/stac/collections");
        partial.StatusCode.Should().Be(HttpStatusCode.OK);
        ListedCollectionIds(await partial.Content.ReadAsStringAsync()).Should().NotContain("1");

        _reader.GetTemporalExtentAsync(1, Arg.Any<string>(), Arg.Any<TemporalPropertyType>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TemporalExtentResult?>(null));
        var recovered = await _fixture.Client.GetAsync("/stac/collections");

        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        ListedCollectionIds(await recovered.Content.ReadAsStringAsync()).Should().Contain(["0", "1"]);
        await _reader.Received(2).GetTemporalExtentAsync(1, Arg.Any<string>(), Arg.Any<TemporalPropertyType>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /stac/collections/{collectionId}")]
    [Operation(Operations.GetById)]
    public async Task NamedCollection_WhoseTableIsMissing_StillFails()
    {
        StubMissingTemporalTable(layerId: 1);
        var response = await _fixture.Client.GetAsync("/stac/collections/1");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        await _reader.Received().GetTemporalExtentAsync(1, Arg.Any<string>(), Arg.Any<TemporalPropertyType>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /stac/collections")]
    [Operation(Operations.Query)]
    public async Task CollectionsListing_WhenEveryTableIsMissing_StillFails()
    {
        var listed = ListedCollectionIds(await _fixture.Client.GetStringAsync("/stac/collections"));
        listed.Should().Contain(["0", "1"]);
        foreach (var collectionId in listed)
        {
            StubMissingTemporalTable(int.Parse(collectionId!, System.Globalization.CultureInfo.InvariantCulture));
        }

        var response = await _fixture.Client.GetAsync("/stac/collections");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    private static int[] ListedLayerIds(string content)
        => [.. ListedCollectionIds(content).Select(id => int.Parse(id!, System.Globalization.CultureInfo.InvariantCulture))];

    private static string?[] ListedCollectionIds(string content)
    {
        using var json = JsonDocument.Parse(content);
        return [.. json.RootElement.GetProperty("collections").EnumerateArray().Select(item => item.GetProperty("id").GetString())];
    }

    // Gives the publication a temporal field, so the listing reads its table for the temporal extent,
    // and makes that read fail as a dropped table does.
    private void StubMissingTemporalTable(int layerId)
    {
        _fixture.UpdateV2ResourceSchemaField(layerId, new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime });
        _fixture.UpdateV2ResourceMetadata(layerId, temporal: new MetadataV2ObjectTemporal { StartTimeField = "observed_at" });
        _reader.GetTemporalExtentAsync(layerId, Arg.Any<string>(), Arg.Any<TemporalPropertyType>(), Arg.Any<CancellationToken>())
            .Returns<Task<TemporalExtentResult?>>(_ => throw new MissingTableException());
    }

    private void StubMissingTable(int layerId) => StubMissingTables(() => Arg.Is(layerId));

    private void StubMissingTables(Func<int> layer)
    {
        _reader.CountAsync(layer(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<Task<long>>(_ => throw new MissingTableException());
        _reader.QueryAsync(layer(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<Task<QueryResult<Feature>>>(_ => throw new MissingTableException());
        ((IPagedFeatureReader)_reader).QueryPageAsync(layer(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<Task<PagedQueryResult<Feature>>>(_ => throw new MissingTableException());
    }

    private sealed class MissingTableException() : DbException("relation does not exist")
    {
        public override string? SqlState => "42P01";
    }

    private int?[] RequestedLimits()
        => _reader.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name is nameof(IFeatureReader.QueryAsync) or nameof(IPagedFeatureReader.QueryPageAsync))
            .Select(call => call.GetArguments().OfType<FeatureQuery>().Single().Limit)
            .ToArray();

    private PagedQueryResult<Feature> Page(int layerId, FeatureQuery query)
    {
        var offset = query.Offset ?? 0;
        var limit = query.Limit ?? 2;
        var features = Enumerable.Range(offset, Math.Clamp(_rows - offset, 0, limit))
            .Select(i => Feature.Create(i, null, ImmutableDictionary<string, object?>.Empty
                .Add("stac_id", $"{layerId}-{i}").Add("timestamp", "2024-01-01T00:00:00Z"))).ToImmutableArray();
        return PagedQueryResult<Feature>.Create(features, offset + features.Length < _rows);
    }
}
