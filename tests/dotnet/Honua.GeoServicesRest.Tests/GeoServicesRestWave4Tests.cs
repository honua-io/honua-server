// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.GeoServicesRest.Features.FeatureStore;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.GeoServicesRest.Tests;

[Trait("Tier", "Fast")]
public sealed class GeoServicesRestWave4Tests
{
    private const int LayerId = 1;
    private const string ServiceUrl = "https://example.com/org/geoservices/rest/services/parcels/FeatureServer";

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.GeoServicesRest, "remote.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        GeometryType = MetadataV2GeometryType.Point,
        ConnectionName = "remote-parcels",
        AttributeFields = []
    };

    [Fact]
    public async Task BoundReader_WithLayerDiscriminatorColumn_FailsClosedBeforeUpstreamCall()
    {
        var client = new CountingClient();
        var provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        var baseBinding = Parcels.CreateBinding(provider, CreateConnection());
        var binding = baseBinding with
        {
            StorageMapping = baseBinding.StorageMapping with
            {
                LayerDiscriminatorColumn = "layer_id",
                LayerDiscriminatorValue = LayerId
            }
        };
        var reader = ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryAsync(LayerId, new FeatureQuery()));
        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<NotSupportedException>(() => reader.CountAsync(LayerId, new FeatureQuery()));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.GetExtentAsync(LayerId));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryObjectIdsAsync(LayerId, new FeatureQuery()));
        Assert.Equal(0, client.TotalCalls);
    }

    [Fact]
    public void BuildUrls_NonDefaultVersionContext_ThrowsNotSupported()
    {
        var branchVersion = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "sde.edit_branch" };
        var query = new FeatureQuery { VersionContext = branchVersion };

        var ex = Assert.Throws<NotSupportedException>(() =>
            GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, LayerId, query));
        Assert.Contains("sde.edit_branch", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() =>
            GeoServicesRestQueryParameters.BuildCountUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() =>
            GeoServicesRestQueryParameters.BuildExtentUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() =>
            GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, LayerId, query));

        var defaultUrl = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(
            ServiceUrl,
            LayerId,
            query with { VersionContext = VersionContext.Default });
        Assert.Contains("/1/query?", defaultUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryAsync_HostileUpstreamIgnoresResultRecordCount_TrimsOversizedPageToLimit()
    {
        var client = new OversizedPageClient(returnedPerPage: 10, totalCount: 50);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Limit = 3 });

        Assert.Equal(3, result.Items.Length);
        Assert.Equal<long>([0, 1, 2], [.. result.Items.Select(f => f.Id)]);
        Assert.True(result.HasMoreResults);
        Assert.Equal(50, result.TotalCount);
        Assert.Equal(1, client.QueryCalls);
    }

    [Fact]
    public async Task QueryAsync_CumulativePayloadExceedsMemoryCeiling_ThrowsBeforeUnboundedAccumulation()
    {
        // Each feature carries a ~2 MiB string attribute (1_048_576 chars * 2 bytes);
        // 10 features/page = ~20 MiB/page, crossing the 128 MiB cap within 7 pages.
        var client = new LargePayloadPagingClient(featuresPerPage: 10, charsPerFeature: 1_048_576);
        var reader = CreateReader(client);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.QueryAsync(LayerId, new FeatureQuery()));

        Assert.Contains("memory limit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(client.QueryCalls, 1, 10);
    }

    [Fact]
    public async Task QueryObjectIdsAsync_UnboundedQuery_CapsAtMaxAccumulatedObjectIds()
    {
        var client = new UnlimitedObjectIdsClient(pageSize: GeoServicesRestFeatureStore.DefaultPageSize, reportedTotal: int.MaxValue);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery());

        var expectedCalls = (GeoServicesRestFeatureStore.MaxAccumulatedObjectIds + GeoServicesRestFeatureStore.DefaultPageSize - 1)
            / GeoServicesRestFeatureStore.DefaultPageSize;
        Assert.Equal(GeoServicesRestFeatureStore.MaxAccumulatedObjectIds, ids.Length);
        Assert.Equal(expectedCalls, client.ObjectIdsCalls);
    }

    [Fact]
    public async Task Client_StalledResponseBodyAfterHeaders_ThrowsTimeoutExceptionWithinDeadline()
    {
        using var httpClient = new HttpClient(new StalledBodyHandler())
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };
        var client = new GeoServicesRestFeatureClient(httpClient);
        using var callerCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<TimeoutException>(
            () => client.QueryAsync($"{ServiceUrl}/1/query?f=json", authorizationHeader: null, callerCts.Token));
    }

    [Fact]
    public async Task Client_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var httpClient = new HttpClient(new StalledBodyHandler())
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        var client = new GeoServicesRestFeatureClient(httpClient);
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.QueryAsync($"{ServiceUrl}/1/query?f=json", authorizationHeader: null, callerCts.Token));
    }

    [Fact]
    public async Task Client_TransportError_ThrowsServiceUnavailableWithInnerException()
    {
        var transportFailure = new HttpRequestException("Upstream host unreachable");
        using var httpClient = new HttpClient(new FailingHandler(() => throw transportFailure));
        var client = new GeoServicesRestFeatureClient(httpClient);

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => client.QueryAsync($"{ServiceUrl}/1/query?f=json", authorizationHeader: null, CancellationToken.None));

        Assert.Same(transportFailure, ex.InnerException);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(498)]
    [InlineData(499)]
    public async Task Client_TransientHttpStatus_ThrowsServiceUnavailableWithInnerException(int statusCode)
    {
        using var httpClient = new HttpClient(new FailingHandler(() => new HttpResponseMessage((HttpStatusCode)statusCode)));
        var client = new GeoServicesRestFeatureClient(httpClient);

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => client.QueryAsync($"{ServiceUrl}/1/query?f=json", authorizationHeader: null, CancellationToken.None));

        var inner = Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Equal((HttpStatusCode)statusCode, inner.StatusCode);
        Assert.Equal(ServiceUnavailableException.DefaultRetryAfterSeconds, ex.RetryAfterSeconds);
    }

    [Fact]
    public async Task Client_ConnectionDroppedWhileReadingBody_ThrowsServiceUnavailableWithInnerException()
    {
        var droppedConnection = new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        using var httpClient = new HttpClient(new FailingHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ScriptedReadStream(_ => throw droppedConnection))
        }));
        var client = new GeoServicesRestFeatureClient(httpClient);

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => client.QueryAsync($"{ServiceUrl}/1/query?f=json", authorizationHeader: null, CancellationToken.None));

        Assert.Same(droppedConnection, ex.InnerException);
        Assert.Equal(ServiceUnavailableException.DefaultRetryAfterSeconds, ex.RetryAfterSeconds);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(498)]
    [InlineData(499)]
    public async Task QueryAsync_TransientUpstreamErrorPayload_ThrowsServiceUnavailable(int errorCode)
    {
        var reader = CreateReader(new ErrorPayloadClient(errorCode));

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => reader.QueryAsync(LayerId, new FeatureQuery()));

        Assert.Contains(errorCode.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
        Assert.Equal(ServiceUnavailableException.DefaultRetryAfterSeconds, ex.RetryAfterSeconds);
    }

    private static IFeatureReader CreateReader(IGeoServicesRestFeatureClient client)
    {
        var provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Parcels.CreateBinding(provider, CreateConnection()));
    }

    private static DataConnection CreateConnection()
        => new()
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl
        };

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

    private sealed class CountingClient : IGeoServicesRestFeatureClient
    {
        public int TotalCalls { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestQueryResponse());
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestCountResponse());
        }

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestExtentResponse());
        }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestObjectIdsResponse());
        }

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestLayerResponse());
        }
    }

    private sealed class OversizedPageClient(int returnedPerPage, long totalCount) : IGeoServicesRestFeatureClient
    {
        public int QueryCalls { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            QueryCalls++;
            var features = new GeoServicesRestFeature[returnedPerPage];
            for (var i = 0; i < returnedPerPage; i++)
            {
                features[i] = new GeoServicesRestFeature
                {
                    Attributes = ParseAttributes(string.Create(CultureInfo.InvariantCulture, $"{{\"objectid\": {i}}}")),
                    Geometry = ParseElement("""{"x": 1, "y": 2}""")
                };
            }

            return Task.FromResult(new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                ExceededTransferLimit = false,
                Features = features
            });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = totalCount });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestObjectIdsResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }

    private sealed class LargePayloadPagingClient(int featuresPerPage, int charsPerFeature) : IGeoServicesRestFeatureClient
    {
        private readonly JsonElement _payloadElement = JsonSerializer.SerializeToElement(new string('A', charsPerFeature));

        public int QueryCalls { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            var pageIndex = QueryCalls++;
            var features = new GeoServicesRestFeature[featuresPerPage];
            for (var i = 0; i < featuresPerPage; i++)
            {
                var id = (pageIndex * featuresPerPage) + i;
                features[i] = new GeoServicesRestFeature
                {
                    Attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["objectid"] = JsonSerializer.SerializeToElement(id),
                        ["blob"] = _payloadElement
                    },
                    Geometry = ParseElement("""{"x": 1, "y": 2}""")
                };
            }

            return Task.FromResult(new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                ExceededTransferLimit = true,
                Features = features
            });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = 10_000 });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestObjectIdsResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }

    private sealed class UnlimitedObjectIdsClient(int pageSize, long reportedTotal) : IGeoServicesRestFeatureClient
    {
        public int ObjectIdsCalls { get; private set; }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            var pageIndex = ObjectIdsCalls++;
            var ids = new long[pageSize];
            var start = (long)pageIndex * pageSize;
            for (var i = 0; i < pageSize; i++)
            {
                ids[i] = start + i;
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
            => Task.FromResult(new GeoServicesRestCountResponse { Count = reportedTotal });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }

    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ScriptedReadStream(async cancellation =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
                    return 0;
                }))
            };
            return Task.FromResult(response);
        }
    }

    private sealed class ScriptedReadStream(Func<CancellationToken, ValueTask<int>> read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => read(cancellationToken);
    }

    private sealed class FailingHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder());
    }

    private sealed class ErrorPayloadClient(int errorCode) : IGeoServicesRestFeatureClient
    {
        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestQueryResponse
            {
                Error = new GeoServicesRestError { Code = errorCode, Message = "Upstream transient failure" }
            });

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse());

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestObjectIdsResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }
}
