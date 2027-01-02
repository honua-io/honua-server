// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Db.GeoServicesRest.Features.FeatureStore;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.GeoServicesRest.Tests;

public sealed class GeoServicesRestPaginationTests
{
    private const int LayerId = 1;
    private const string ServiceUrl = "https://services.arcgis.com/org/arcgis/rest/services/parcels/FeatureServer";
    private const string TestSourceName = "Honua.GeoServicesRest.Tests.Pagination";

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.GeoServicesRest, "remote.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        GeometryType = MetadataV2GeometryType.Point,
        ConnectionName = "remote-parcels",
        AttributeFields = []
    };

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_NoCallerLimit_PagesUntilUpstreamStopsFlaggingMore()
    {
        // Upstream maxRecordCount is 2: each page returns at most 2 features and
        // flags exceededTransferLimit until the final, short page. The provider
        // must loop on resultOffset and concatenate every page.
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery());

        Assert.Equal(5, result.Items.Length);
        Assert.False(result.HasMoreResults, "All records were drained; no more results remain.");
        Assert.Equal(5, result.TotalCount);
        // 0..1 (offset 0), 2..3 (offset 2), 4 (offset 4) => three requests, last short page stops the loop.
        Assert.Equal(3, client.QueryRequests.Count);
        Assert.Contains("resultOffset=2", client.QueryRequests[1], StringComparison.Ordinal);
        Assert.Contains("resultOffset=4", client.QueryRequests[2], StringComparison.Ordinal);
        Assert.Equal<long>([0, 1, 2, 3, 4], [.. result.Items.Select(f => f.Id)]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_NoCallerOrder_OrdersEveryPageByTheObjectId()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);

        await CreateReader(client).QueryAsync(LayerId, new FeatureQuery());

        Assert.Equal(3, client.QueryRequests.Count);
        Assert.All(client.QueryRequests, url => Assert.Contains("&orderByFields=objectid%20ASC&", url, StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_CallerOrderWithoutObjectId_AppendsObjectIdTieBreaker()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);

        await CreateReader(client).QueryAsync(LayerId, new FeatureQuery { OrderBy = [new OrderByClause("name", ascending: false)] });

        Assert.Equal(3, client.QueryRequests.Count);
        Assert.All(
            client.QueryRequests,
            url => Assert.Contains("&orderByFields=name%20DESC%2Cobjectid%20ASC&", url, StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_CallerOrderIncludingObjectId_DoesNotDuplicateTieBreaker()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 1);

        await CreateReader(client).QueryAsync(LayerId, new FeatureQuery { OrderBy = [new OrderByClause("OBJECTID", ascending: false)] });

        Assert.Contains("&orderByFields=OBJECTID%20DESC&", Assert.Single(client.QueryRequests), StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_NoCallerOrder_OrdersEveryPageByObjectId()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);

        var ids = await CreateReader(client).QueryObjectIdsAsync(LayerId, new FeatureQuery());

        Assert.Equal<long>([0, 1, 2, 3, 4], [.. ids]);
        Assert.Equal(3, client.ObjectIdsRequests.Count);
        Assert.All(
            client.ObjectIdsRequests,
            url => Assert.Contains("&orderByFields=objectid%20ASC&", url, StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_CallerOrderWithoutObjectId_AppendsObjectIdTieBreaker()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);

        await CreateReader(client).QueryObjectIdsAsync(
            LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("status", ascending: true)] });

        Assert.Equal(3, client.ObjectIdsRequests.Count);
        Assert.All(
            client.ObjectIdsRequests,
            url => Assert.Contains("&orderByFields=status%20ASC%2Cobjectid%20ASC&", url, StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_DistinctRows_AreNotOrderedByTheObjectId()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 1);

        await CreateReader(client).QueryAsync(LayerId, new FeatureQuery { Distinct = true, OutFields = ["name"] });

        Assert.DoesNotContain("orderByFields", Assert.Single(client.QueryRequests), StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_WithCallerLimit_HonorsLimitAndDoesNotOverFetch()
    {
        // Caller asked for 3 records; upstream pages at 2. The provider must fetch
        // exactly enough pages to satisfy the limit (2 + 1) and stop — never
        // pulling the full result set.
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 100);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Limit = 3 });

        Assert.Equal(3, result.Items.Length);
        Assert.True(result.HasMoreResults, "More records remain beyond the caller's limit.");
        Assert.Equal(2, client.QueryRequests.Count);
        // Page 1 requests min(limit, DefaultPageSize) = 3 but upstream caps at 2;
        // page 2 requests the remaining 1.
        Assert.Contains("resultRecordCount=3", client.QueryRequests[0], StringComparison.Ordinal);
        Assert.Contains("resultRecordCount=1", client.QueryRequests[1], StringComparison.Ordinal);
        Assert.Equal<long>([0, 1, 2], [.. result.Items.Select(f => f.Id)]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_WithCallerOffset_PagesFromTheRequestedWindow()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 7);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Offset = 3 });

        // Starting at offset 3, the upstream yields ids 3,4,5,6 across pages.
        Assert.Equal<long>([3, 4, 5, 6], [.. result.Items.Select(f => f.Id)]);
        Assert.False(result.HasMoreResults);
        Assert.StartsWith(ServiceUrl, client.QueryRequests[0], StringComparison.Ordinal);
        Assert.Contains("resultOffset=3", client.QueryRequests[0], StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_PastEndEmptyPageWithOffset_QueriesCountInsteadOfReturningOffset()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Offset = 25, Limit = 10 });

        Assert.Empty(result.Items);
        Assert.False(result.HasMoreResults);
        Assert.Equal(5, result.TotalCount);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_UpstreamAlwaysFlagsMoreButReturnsEmptyPage_TerminatesWithoutHang()
    {
        // A hostile/buggy upstream keeps flagging exceededTransferLimit but returns
        // no features. The empty-page guard must break the loop rather than spin.
        var client = new EmptyButFlaggingGeoServicesRestFeatureClient();
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery());

        Assert.Empty(result.Items);
        Assert.Equal(1, client.QueryCallCount);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_ShortPage_ReturnsAllIdsInOneRequest()
    {
        // returnIdsOnly typically returns every matching id in a single response
        // (ignoring maxRecordCount). A page shorter than the requested page size
        // terminates the loop after one round-trip without truncation.
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 1000, totalFeatures: 5);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery());

        Assert.Equal<long>([0, 1, 2, 3, 4], [.. ids]);
        Assert.Single(client.ObjectIdsRequests);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_WithCallerLimit_TrimsToLimit()
    {
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 1000, totalFeatures: 50);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery { Limit = 3 });

        Assert.Equal<long>([0, 1, 2], [.. ids]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_UpstreamMaxRecordCountLessThanDefaultPageSize_ReturnsAllIds()
    {
        // when the upstream maxRecordCount (e.g. 1000) is less than
        // DefaultPageSize (2000), the old short-page sentinel fired on every page,
        // causing the loop to terminate after page 1 and silently drop all IDs
        // beyond the first page. The count-first strategy must return all IDs.
        const int upstreamMaxRecordCount = 1000;
        const int totalIds = 2000; // spans exactly two upstream pages
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount, totalIds);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery());

        Assert.Equal(totalIds, ids.Length);
        Assert.Equal(0L, ids[0]);
        Assert.Equal((long)(totalIds - 1), ids[^1]);
        Assert.Equal(2, client.ObjectIdsRequests.Count);
        Assert.Contains("resultOffset=1000", client.ObjectIdsRequests[1], StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAsync_FullPageUpstream_LoopsUntilShortPage()
    {
        // Some servers do honor resultRecordCount on returnIdsOnly. When a page
        // returns exactly the requested DefaultPageSize, the provider must advance
        // the offset and fetch again until a short page arrives. Total spans one
        // full page plus a partial page.
        var totalIds = GeoServicesRestFeatureStore.DefaultPageSize + 3;
        var client = new PagingObjectIdsClient(totalIds);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery());

        Assert.Equal(totalIds, ids.Length);
        Assert.Equal(0, ids[0]);
        Assert.Equal(totalIds - 1, ids[^1]);
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains("resultOffset=" + GeoServicesRestFeatureStore.DefaultPageSize, client.Requests[1], StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAsync_MultiPageResult_EmitsOneSpanTaggedWithPageAndFeatureCounts()
    {
        // a single QueryAsync call can page many times, but must record exactly
        // one "honua.arcgisrest.query" span (not one per page) tagged with the remote
        // service/layer plus the total page and feature counts observed across the loop.
        var client = new PagingGeoServicesRestFeatureClient(upstreamMaxRecordCount: 2, totalFeatures: 5);
        var reader = CreateReader(client, out _);

        // The process-global ActivityListener means a sibling test class that
        // also matches "Honua.GeoServicesRest" can invoke this listener's ActivityStopped
        // callback concurrently from a different thread. A plain List<Activity> is not
        // thread-safe against a concurrent Add racing this test's own Assert.Single
        // enumeration ("Collection was modified" — observed once wiring this project
        // into CI for the first time). ConcurrentBag<T> tolerates concurrent adds.
        var activities = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Honua.GeoServicesRest" || source.Name == TestSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(listener);

        // The ActivityListener is process-global, so a sibling test class that also queries the
        // GeoServices REST provider can emit "honua.arcgisrest.query" spans concurrently. Anchor this
        // call under a test-local parent activity and filter captured spans by its trace id so the
        // assertion sees only the span this test produced.
        using var testSource = new ActivitySource(TestSourceName);
        using var parent = testSource.StartActivity("test.arcgisrest.query", ActivityKind.Internal)!;

        var result = await reader.QueryAsync(LayerId, new FeatureQuery());

        var span = Assert.Single(
            activities,
            a => a.OperationName == "honua.arcgisrest.query" && a.TraceId == parent.TraceId);
        Assert.Equal("honua.arcgisrest.query", span.OperationName);
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal(ServiceUrl, span.TagObjects.First(t => t.Key == "honua.arcgisrest.service_url").Value);
        Assert.Equal(LayerId, span.TagObjects.First(t => t.Key == "honua.arcgisrest.layer_id").Value);
        Assert.Equal(3, span.TagObjects.First(t => t.Key == "honua.arcgisrest.page_count").Value);
        Assert.Equal(result.Items.Length, span.TagObjects.First(t => t.Key == "honua.arcgisrest.feature_count").Value);
    }

    private static IFeatureReader CreateReader(IGeoServicesRestFeatureClient client)
        => CreateReader(client, out _);

    private static IFeatureReader CreateReader(IGeoServicesRestFeatureClient client, out GeoServicesRestFeatureStore provider)
    {
        var connection = CreateConnection();
        provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(CreateBinding(provider, connection));
    }

    private static DataConnection CreateConnection()
        => new()
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl
        };

    private static FeatureProviderBinding CreateBinding(GeoServicesRestFeatureStore provider, DataConnection connection)
        => Parcels.CreateBinding(provider, connection);

    private sealed class PagingGeoServicesRestFeatureClient(int upstreamMaxRecordCount, int totalFeatures) : IGeoServicesRestFeatureClient
    {
        public List<string> QueryRequests { get; } = [];

        public List<string> ObjectIdsRequests { get; } = [];

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            QueryRequests.Add(url);
            var (offset, recordCount) = ParsePaging(url);
            var pageSize = Math.Min(recordCount, upstreamMaxRecordCount);
            var available = Math.Max(0, totalFeatures - offset);
            var take = Math.Min(pageSize, available);

            var features = new GeoServicesRestFeature[take];
            for (var i = 0; i < take; i++)
            {
                var id = offset + i;
                features[i] = new GeoServicesRestFeature
                {
                    Attributes = ParseAttributes($$"""{"objectid": {{id}}}"""),
                    Geometry = ParseElement("""{"x": 1, "y": 2}""")
                };
            }

            var moreRemain = offset + take < totalFeatures;
            return Task.FromResult(new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                ExceededTransferLimit = moreRemain,
                Features = features
            });
        }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            ObjectIdsRequests.Add(url);
            var (offset, recordCount) = ParsePaging(url);
            var pageSize = Math.Min(recordCount, upstreamMaxRecordCount);
            var available = Math.Max(0, totalFeatures - offset);
            var take = Math.Min(pageSize, available);

            var ids = new long[take];
            for (var i = 0; i < take; i++)
            {
                ids[i] = offset + i;
            }

            return Task.FromResult(new GeoServicesRestObjectIdsResponse
            {
                ObjectIdFieldName = "objectid",
                ObjectIds = ids
            });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = totalFeatures });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());

        private static (int Offset, int RecordCount) ParsePaging(string url)
        {
            var offset = 0;
            var recordCount = int.MaxValue;
            var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq < 0)
                {
                    continue;
                }

                var key = pair[..eq];
                var value = pair[(eq + 1)..];
                if (key == "resultOffset" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var o))
                {
                    offset = o;
                }
                else if (key == "resultRecordCount" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r))
                {
                    recordCount = r;
                }
            }

            return (offset, recordCount);
        }
    }

    private sealed class PagingObjectIdsClient(int totalIds) : IGeoServicesRestFeatureClient
    {
        public List<string> Requests { get; } = [];

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            Requests.Add(url);
            var (offset, recordCount) = ParsePagingParams(url);
            var available = Math.Max(0, totalIds - offset);
            var take = Math.Min(recordCount, available);

            var ids = new long[take];
            for (var i = 0; i < take; i++)
            {
                ids[i] = offset + i;
            }

            return Task.FromResult(new GeoServicesRestObjectIdsResponse
            {
                ObjectIdFieldName = "objectid",
                ObjectIds = ids
            });
        }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestQueryResponse());

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = totalIds });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());

        private static (int Offset, int RecordCount) ParsePagingParams(string url)
        {
            var offset = 0;
            var recordCount = int.MaxValue;
            var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq < 0)
                {
                    continue;
                }

                var key = pair[..eq];
                var value = pair[(eq + 1)..];
                if (key == "resultOffset" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var o))
                {
                    offset = o;
                }
                else if (key == "resultRecordCount" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r))
                {
                    recordCount = r;
                }
            }

            return (offset, recordCount);
        }
    }

    private sealed class EmptyButFlaggingGeoServicesRestFeatureClient : IGeoServicesRestFeatureClient
    {
        private int _queryCallCount;

        public int QueryCallCount => _queryCallCount;

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _queryCallCount);
            return Task.FromResult(new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                ExceededTransferLimit = true,
                Features = []
            });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = 0 });

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestObjectIdsResponse());

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }

    private static Dictionary<string, JsonElement> ParseAttributes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            result[property.Name] = property.Value.Clone();
        }

        return result;
    }

    private static JsonElement ParseElement(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
