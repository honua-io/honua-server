// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using Honua.Core.Exceptions;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;

namespace Honua.Db.GeoServicesRest.Features.FeatureStore.Services;

internal interface IGeoServicesRestFeatureClient
{
    Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken);

    Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken);

    Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken);

    Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken);

    Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken);
}

internal sealed class GeoServicesRestFeatureClient : IGeoServicesRestFeatureClient
{
    private const string GeoServicesAuthorizationHeader = "X-Esri-Authorization";

    internal const long MaxResponseContentBytes = 64L * 1024 * 1024;
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly TimeSpan _requestTimeout;

    public GeoServicesRestFeatureClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _requestTimeout = ResolveRequestTimeout(httpClient);
    }

    public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        => GetAsync(new JsonGetRequest<GeoServicesRestQueryResponse>(url, authorizationHeader, GeoServicesRestJsonContext.Default.GeoServicesRestQueryResponse), cancellationToken);

    public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        => GetAsync(new JsonGetRequest<GeoServicesRestCountResponse>(url, authorizationHeader, GeoServicesRestJsonContext.Default.GeoServicesRestCountResponse), cancellationToken);

    public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        => GetAsync(new JsonGetRequest<GeoServicesRestExtentResponse>(url, authorizationHeader, GeoServicesRestJsonContext.Default.GeoServicesRestExtentResponse), cancellationToken);

    public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        => GetAsync(new JsonGetRequest<GeoServicesRestObjectIdsResponse>(url, authorizationHeader, GeoServicesRestJsonContext.Default.GeoServicesRestObjectIdsResponse), cancellationToken);

    public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        => GetAsync(new JsonGetRequest<GeoServicesRestLayerResponse>(url, authorizationHeader, GeoServicesRestJsonContext.Default.GeoServicesRestLayerResponse), cancellationToken);

    private async Task<T> GetAsync<T>(
        JsonGetRequest<T> getRequest,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, getRequest.Url);
        if (getRequest.AuthorizationHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(GeoServicesAuthorizationHeader, getRequest.AuthorizationHeader);
        }

        // HttpClient.Timeout stops applying once headers arrive under ResponseHeadersRead;
        // a linked deadline token bounds both the send and streamed body deserialization.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_requestTimeout);
        var effectiveToken = timeoutCts.Token;

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, effectiveToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await ReadResponseAsync(response, getRequest.TypeInfo, effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"GeoServices REST service request timed out after {_requestTimeout.TotalSeconds:0.###}s."),
                ex);
        }
        catch (HttpRequestException ex) when (IsTransientHttpFailure(ex.StatusCode))
        {
            throw CreateUnavailable(FormatHttpFailureMessage(ex), ex);
        }
        catch (IOException ex)
        {
            throw CreateUnavailable("GeoServices REST service connection failed while the response was being read.", ex);
        }
    }

    private readonly record struct JsonGetRequest<T>(
        string Url,
        string? AuthorizationHeader,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> TypeInfo);

    private static async Task<T> ReadResponseAsync<T>(
        HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        // Defense against a hostile/compromised upstream: reject any body whose
        // advertised Content-Length already exceeds the cap before reading a byte,
        // then read through a length-limited stream so a missing or lying
        // Content-Length still cannot drive unbounded allocation during
        // deserialization. ResponseHeadersRead + streamed deserialization means
        // HttpClient.MaxResponseContentBufferSize does not apply here.
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is > MaxResponseContentBytes)
        {
            throw new InvalidOperationException(
                $"GeoServices REST service response of {declaredLength} bytes exceeds the {MaxResponseContentBytes}-byte limit.");
        }

        await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var boundedStream = new LengthLimitedStream(contentStream, MaxResponseContentBytes);

        var result = await System.Text.Json.JsonSerializer.DeserializeAsync(boundedStream, typeInfo, cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException(
            "GeoServices REST service returned an empty response body.");
    }

    private static TimeSpan ResolveRequestTimeout(HttpClient httpClient)
        => httpClient.Timeout > TimeSpan.Zero && httpClient.Timeout != Timeout.InfiniteTimeSpan
            ? httpClient.Timeout
            : DefaultRequestTimeout;

    private static bool IsTransientHttpFailure(HttpStatusCode? statusCode)
        => statusCode is null
            || GeoServicesRestFeatureStore.IsTransientUpstreamErrorCode((int)statusCode.Value);

    private static ServiceUnavailableException CreateUnavailable(string message, Exception cause)
        => new(message, ServiceUnavailableException.DefaultRetryAfterSeconds, cause);

    private static string FormatHttpFailureMessage(HttpRequestException exception)
        => exception.StatusCode is { } statusCode
            ? string.Create(CultureInfo.InvariantCulture, $"GeoServices REST service returned HTTP {(int)statusCode}.")
            : "GeoServices REST service request failed due to a transport error.";

    private sealed class LengthLimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _bytesRead;

        public LengthLimitedStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Track(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            Track(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void Track(int read)
        {
            if (read <= 0)
            {
                return;
            }

            _bytesRead += read;
            if (_bytesRead > _maxBytes)
            {
                throw new InvalidOperationException(
                    $"ArcGIS REST service response exceeds the {_maxBytes}-byte limit.");
            }
        }
    }
}

internal static class GeoServicesRestServiceClientName
{
    public const string Default = "Honua.GeoServicesRest.Federation";
}
