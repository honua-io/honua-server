// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;

namespace Honua.Core.Tests.Features.Geocoding.Providers;

public sealed class AzureMapsGeocodeProviderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ForwardGeocodeAsync_ValidResponse_ReturnsCandidate()
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };

        var provider = CreateProvider(httpClient);

        var results = await provider.ForwardGeocodeAsync(
            new ForwardGeocodeRequest("1 Microsoft Way", 5, 4326, null),
            CancellationToken.None);

        var candidate = Assert.Single(results);
        Assert.Equal("1 Microsoft Way, Redmond, WA", candidate.Address);
        Assert.Equal(-122.1298d, candidate.X, 4);
        Assert.Equal(47.6396d, candidate.Y, 4);
        Assert.Equal("azure-forward-1", candidate.ProviderId);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReverseGeocodeAsync_ValidResponse_ReturnsMatch()
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };

        var provider = CreateProvider(httpClient);

        var result = await provider.ReverseGeocodeAsync(
            new ReverseGeocodeRequest(-122.1298d, 47.6396d, 4326),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("1 Microsoft Way, Redmond, WA", result.Address);
        Assert.Equal(-122.1298d, result.X, 4);
        Assert.Equal(47.6396d, result.Y, 4);
        Assert.Equal("azure-reverse-1", result.ProviderId);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SuggestAsync_ValidResponse_ReturnsSuggestions()
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };

        var provider = CreateProvider(httpClient);

        var results = await provider.SuggestAsync(
            new SuggestGeocodeRequest("microsoft", 5, null),
            CancellationToken.None);

        var suggestion = Assert.Single(results);
        Assert.Equal("Microsoft Visitor Center", suggestion.Text);
        Assert.Equal("azure-suggest-1", suggestion.MagicKey);
    }

    private static AzureMapsGeocodeProvider CreateProvider(HttpClient httpClient)
    {
        return new AzureMapsGeocodeProvider(
            new AzureMapsProviderConfiguration
            {
                BaseUrl = "https://example.com",
                SubscriptionKey = "test-key",
                TimeoutSeconds = 10,
                ApiVersion = "1.0",
                MaxResults = 10
            },
            httpClient);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        // Response ownership transfers to HttpClient's pipeline via the return
        // value; the calling HttpClient/HttpResponseMessage consumer disposes it,
        // so there is no leak despite the local not being wrapped in `using`.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = request.RequestUri?.AbsoluteUri switch
            {
                { } uri when uri.Contains("/search/address/reverse/json", StringComparison.Ordinal) =>
                    """
                    {"addresses":[{"type":"Point Address","id":"azure-reverse-1","entityType":"Address","matchCode":"Exact","address":{"streetNumber":"1","streetName":"Microsoft Way","municipality":"Redmond","countrySubdivision":"WA","postalCode":"98052","country":"United States","freeformAddress":"1 Microsoft Way, Redmond, WA"}}]}
                    """,
                { } uri when uri.Contains("typeahead=true", StringComparison.Ordinal) =>
                    """
                    {"results":[{"type":"POI","id":"azure-suggest-1","address":{"freeformAddress":"Microsoft Visitor Center"},"poi":{"name":"Microsoft Visitor Center"}}]}
                    """,
                _ =>
                    """
                    {"results":[{"type":"Point Address","id":"azure-forward-1","score":0.95,"entityType":"Address","position":{"lat":47.6396,"lon":-122.1298},"address":{"streetNumber":"1","streetName":"Microsoft Way","municipality":"Redmond","countrySubdivision":"WA","postalCode":"98052","country":"United States","freeformAddress":"1 Microsoft Way, Redmond, WA"},"matchCode":"Exact"}]}
                    """
            };

            var response = new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            return Task.FromResult<HttpResponseMessage>(response);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ForwardGeocodeAsync_WhenBodyStallsAfterHeaders_TimesOutAsNetworkTimeout()
    {
        using var httpClient = new HttpClient(new StalledBodyHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };
        var provider = new AzureMapsGeocodeProvider(
            new AzureMapsProviderConfiguration
            {
                BaseUrl = "https://example.com",
                SubscriptionKey = "test-key",
                TimeoutSeconds = 1,
                ApiVersion = "1.0",
                MaxResults = 10
            },
            httpClient);

        var exception = await Assert.ThrowsAsync<GeocodeProviderException>(() => provider
            .ForwardGeocodeAsync(new ForwardGeocodeRequest("1 Microsoft Way", 5, 4326, null), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(4)));

        Assert.Equal(GeocodeErrorCodes.NetworkTimeout, exception.ErrorCode);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ForwardGeocodeAsync_WhenResponseExceedsMaxBytes_ThrowsGeocodeProviderException()
    {
        using var httpClient = new HttpClient(new OversizedBodyHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };
        var provider = CreateProvider(httpClient);

        var exception = await Assert.ThrowsAsync<GeocodeProviderException>(() => provider
            .ForwardGeocodeAsync(new ForwardGeocodeRequest("1 Microsoft Way", 5, 4326, null), CancellationToken.None));

        Assert.Equal(GeocodeErrorCodes.ServiceUnavailable, exception.ErrorCode);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CheckHealthAsync_WhenRequestTimesOut_WrapsAsGeocodeProviderException()
    {
        using var httpClient = new HttpClient(new TimeoutHttpMessageHandler())
        {
            BaseAddress = new Uri("https://example.com/", UriKind.Absolute)
        };
        var provider = CreateProvider(httpClient);

        var health = await provider.CheckHealthAsync(CancellationToken.None);

        Assert.False(health.IsHealthy);
        Assert.Contains("GeocodeProviderException", health.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("timed out", health.ErrorMessage, StringComparison.Ordinal);
    }

    private sealed class StalledBodyHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new NeverEndingStream())
            };
            return Task.FromResult<HttpResponseMessage>(response);
        }
    }

    private sealed class OversizedBodyHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new RepeatingByteStream(5 * 1024 * 1024))
            };
            return Task.FromResult<HttpResponseMessage>(response);
        }
    }

    private sealed class TimeoutHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new TaskCanceledException("simulated timeout", new TimeoutException()));
    }

    private sealed class NeverEndingStream : Stream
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
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class RepeatingByteStream(int remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var toRead = Math.Min(count, remaining);
            buffer.AsSpan(offset, toRead).Fill((byte)'a');
            remaining -= toRead;
            return toRead;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
