// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Admission;
using Honua.Core.Features.Security;

namespace Honua.Geoprocessing.Inference;

internal sealed partial class HttpImageryInferenceClient
{
    internal const string HttpClientName = "honua-imagery-inference";

    internal const string ProviderId = "http";

    private const string GeoTiffMediaType = "image/tiff; application=geotiff";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HttpImageryInferenceClient> _logger;
    private readonly ISecretProvider? _secretProvider;
    private readonly IAiExecutionAdmission? _admission;

    public HttpImageryInferenceClient(
        IHttpClientFactory httpClientFactory,
        ILogger<HttpImageryInferenceClient> logger,
        ISecretProvider? secretProvider = null,
        IAiExecutionAdmission? admission = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _secretProvider = secretProvider;
        _admission = admission;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "The job executor keys its injected clients by this instance property.")]
    public string Provider => ProviderId;

    public async Task<ImageryInferenceOutcome> InferAsync(
        ImageryInferenceOptions options,
        ImageryInferenceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);

        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp))
        {
            throw new ImageryInferenceException(
                "the configured 'http' inference backend has a missing or invalid endpoint; " +
                $"set {ImageryInferenceOptions.SectionName}:Endpoint to the backend's absolute https invocation URL.");
        }

        // Both the API key and the full source scene leave the process on this
        // request, so plaintext http:// is refused outright — a deployment typo or
        // a non-TLS remote endpoint would otherwise expose credentials and
        // potentially sensitive imagery on the wire. The only exception is a
        // loopback host, where the traffic never leaves the machine and local
        // model-server development is a legitimate workflow.
        if (endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback)
        {
            throw new ImageryInferenceException(
                "the configured inference endpoint uses plaintext http:// to a non-loopback host; " +
                "the API key and the full source raster would travel unencrypted. Use an https:// endpoint " +
                "(plain http is permitted only for loopback development backends).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!AiDisclosurePolicy.IsAllowed(options.Disclosure,
            new AiDisclosureRequest(options.Provider, ProviderId, options.Endpoint, request.Model, "imagery-inference")))
        {
            throw new ImageryInferenceException("AI disclosure is not approved for the selected imagery provider, destination, model and workload.");
        }

        if (_admission is null || request.ExecutionContext is not { IsValid: true, UseCase: "imagery-inference" } executionContext)
            throw new ImageryInferenceException("AI invocation requires a trusted durable job owner and initialized admission policy.");
        IAiExecutionPermit permit;
        try
        {
            permit = await _admission.AcquireAsync(executionContext, cancellationToken).ConfigureAwait(false);
        }
        catch (AiAdmissionException ex)
        {
            Log.AdmissionDenied(_logger, endpoint.Host, ex.Code);
            throw new ImageryInferenceException("AI invocation admission is unavailable or denied.");
        }
        await using var ownedPermit = permit;
        try
        {
            await permit.BeginInvocationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (AiAdmissionException ex)
        {
            Log.AdmissionDenied(_logger, endpoint.Host, ex.Code);
            throw new ImageryInferenceException("AI invocation admission is no longer current.");
        }
        var permitToken = permit.Token;
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, permitToken);
        string apiKey;
        try
        {
            apiKey = await ResolveApiKeyAsync(options, executionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && permitToken.IsCancellationRequested)
        {
            throw CreateAdmissionPermitExpiredException(endpoint.Host);
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(BuildRequestBody(request))
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!string.IsNullOrEmpty(apiKey))
        {
            if (string.IsNullOrWhiteSpace(options.ApiKeyHeader))
            {
                message.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            }
            else
            {
                message.Headers.TryAddWithoutValidation(options.ApiKeyHeader, apiKey);
            }
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 3600));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(executionCts.Token);
        timeoutCts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            await permit.AuthorizeSendAsync(executionCts.Token).ConfigureAwait(false);
            response = await client
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (AiAdmissionException ex)
        {
            Log.AdmissionDenied(_logger, endpoint.Host, ex.Code);
            throw new ImageryInferenceException("AI invocation admission is no longer current.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateRequestCancellationFailure(endpoint.Host, timeout, permitToken);
        }
        catch (HttpRequestException ex)
        {
            // Log the transport detail server-side; the job-status message stays
            // endpoint-free and detail-free.
            Log.RequestFailed(_logger, endpoint.Host, ex);
            throw new ImageryInferenceException(
                "the configured inference endpoint could not be reached.", ex);
        }

        using (response)
        {
            // Defence in depth behind the handler's AllowAutoRedirect = false: if a
            // redirect ever reaches this far it is refused outright rather than
            // chased to a destination that was never scheme-validated.
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                Log.BackendErrorStatus(_logger, endpoint.Host, (int)response.StatusCode);
                throw new ImageryInferenceException(
                    $"the inference endpoint replied with a redirect (HTTP {(int)response.StatusCode}), which is " +
                    "not followed: the redirect target is not covered by the configured endpoint's transport " +
                    "validation and following it could resend credentials and imagery over an unvalidated " +
                    "connection. Configure Endpoint to the final https invocation URL.");
            }

            if (!response.IsSuccessStatusCode)
            {
                Log.BackendErrorStatus(_logger, endpoint.Host, (int)response.StatusCode);
                throw new ImageryInferenceException(
                    $"the inference request failed with HTTP {(int)response.StatusCode}.");
            }

            byte[] body;
            try
            {
                body = await ReadBoundedBodyAsync(response, request.MaxArtifactBytes, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw CreateBodyReadCancellationFailure(endpoint.Host, timeout, permitToken);
            }
            catch (HttpRequestException ex)
            {
                Log.RequestFailed(_logger, endpoint.Host, ex);
                throw new ImageryInferenceException(
                    "the inference response body could not be read from the endpoint.", ex);
            }

            return ParseResponse(body, endpoint.Host);
        }
    }

    private async Task<string> ResolveApiKeyAsync(
        ImageryInferenceOptions options,
        CancellationToken cancellationToken)
    {
        var configured = options.ApiKey;

        if (!string.IsNullOrWhiteSpace(configured)
            && _secretProvider is not null
            && _secretProvider.IsSecretReference(configured))
        {
            var resolved = await _secretProvider
                .GetSecretOrDefaultAsync(configured, defaultValue: null, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }

            throw new ImageryInferenceException(
                "the configured inference API key secret reference could not be resolved.");
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var fromEnv = Environment.GetEnvironmentVariable(ImageryInferenceOptions.ApiKeyEnvironmentVariable);
        return string.IsNullOrWhiteSpace(fromEnv) ? string.Empty : fromEnv;
    }

    private static byte[] BuildRequestBody(ImageryInferenceRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", request.Model);
            writer.WriteString("task", request.Task);
            writer.WriteBase64String("image", request.ImageBytes);
            writer.WriteString("imageMediaType", GeoTiffMediaType);
            if (request.SourceCrsCode != 0)
            {
                writer.WriteNumber("sourceCrs", request.SourceCrsCode);
            }
            if (request.ConfidenceThreshold is { } threshold)
            {
                writer.WriteNumber("confidenceThreshold", threshold);
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    // The response buffer is capped from the artifact ceiling so a runaway backend cannot exhaust memory before the executor's own guard.
    private static async Task<byte[]> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        long maxArtifactBytes,
        CancellationToken cancellationToken)
    {
        // base64 inflates 4/3x; leave envelope headroom on top.
        var cap = Math.Max(1024L * 1024L, maxArtifactBytes * 2);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > cap)
            {
                throw new ImageryInferenceException(
                    $"the inference response exceeded the {cap} byte response ceiling; " +
                    "reduce the scene size or raise Geoprocessing:Executors:MaxArtifactBytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private ImageryInferenceOutcome ParseResponse(byte[] body, string host)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ImageryInferenceException("the inference backend returned a non-JSON response.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("outputType", out var outputTypeElement)
                || outputTypeElement.ValueKind != JsonValueKind.String)
            {
                throw new ImageryInferenceException(
                    "the inference backend response is missing the required 'outputType' " +
                    "('raster' or 'features') discriminator.");
            }

            var outputType = outputTypeElement.GetString();
            if (string.Equals(outputType, "raster", StringComparison.OrdinalIgnoreCase))
            {
                if (!root.TryGetProperty("raster", out var rasterElement)
                    || rasterElement.ValueKind != JsonValueKind.String
                    || !rasterElement.TryGetBytesFromBase64(out var rasterBytes)
                    || rasterBytes is null
                    || rasterBytes.Length == 0)
                {
                    throw new ImageryInferenceException(
                        "the inference backend declared a raster output but supplied no valid " +
                        "base64 'raster' payload.");
                }

                return new ImageryInferenceOutcome
                {
                    OutputType = ImageryInferenceOutputType.Raster,
                    RasterBytes = rasterBytes
                };
            }

            if (string.Equals(outputType, "features", StringComparison.OrdinalIgnoreCase))
            {
                if (!root.TryGetProperty("features", out var featuresElement)
                    || featuresElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ImageryInferenceException(
                        "the inference backend declared a features output but supplied no " +
                        "'features' GeoJSON object.");
                }

                using var featureBuffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(featureBuffer))
                {
                    featuresElement.WriteTo(writer);
                }

                return new ImageryInferenceOutcome
                {
                    OutputType = ImageryInferenceOutputType.Features,
                    FeatureCollectionJson = featureBuffer.ToArray()
                };
            }

            // The raw value is backend-controlled: echoing it into the exception
            // would put provider-chosen content — potentially sensitive, and of
            // unbounded length — straight onto the client-visible job status,
            // breaking this adapter's sanitization contract. It is logged
            // server-side, truncated, and the client sees a fixed message.
            Log.UnrecognizedOutputType(_logger, host, Truncate(outputType));
            throw new ImageryInferenceException(
                "the inference backend returned an unrecognized outputType; " +
                "expected 'raster' or 'features'.");
        }
    }

    private ImageryInferenceException CreateAdmissionPermitExpiredException(string host)
    {
        Log.AdmissionPermitExpired(_logger, host);
        return new ImageryInferenceException(
            "AI invocation admission deadline expired or permit was invalidated.");
    }

    private ImageryInferenceException CreateRequestCancellationFailure(
        string host, TimeSpan timeout, CancellationToken permitToken)
    {
        if (permitToken.IsCancellationRequested)
        {
            return CreateAdmissionPermitExpiredException(host);
        }

        Log.RequestTimedOut(_logger, host, (int)timeout.TotalSeconds);
        return new ImageryInferenceException(
            $"the inference request timed out after {(int)timeout.TotalSeconds}s; " +
            "increase the configured TimeoutSeconds or reduce the scene size.");
    }

    private ImageryInferenceException CreateBodyReadCancellationFailure(
        string host, TimeSpan timeout, CancellationToken permitToken)
    {
        if (permitToken.IsCancellationRequested)
        {
            return CreateAdmissionPermitExpiredException(host);
        }

        Log.RequestTimedOut(_logger, host, (int)timeout.TotalSeconds);
        return new ImageryInferenceException(
            $"the inference response body stalled and timed out after {(int)timeout.TotalSeconds}s; " +
            "increase the configured TimeoutSeconds or reduce the scene size.");
    }

    private static string Truncate(string? value)
    {
        const int MaxLength = 64;

        if (string.IsNullOrEmpty(value))
        {
            return "<none>";
        }

        return value.Length <= MaxLength ? value : value[..MaxLength] + "...";
    }

    private static partial class Log
    {
        [LoggerMessage(9310, LogLevel.Warning,
            "Imagery inference request to backend host {Host} timed out after {TimeoutSeconds}s")]
        public static partial void RequestTimedOut(ILogger logger, string host, int timeoutSeconds);

        [LoggerMessage(9311, LogLevel.Warning,
            "Imagery inference request to backend host {Host} failed at transport level")]
        public static partial void RequestFailed(ILogger logger, string host, Exception exception);

        [LoggerMessage(9323, LogLevel.Warning,
            "Imagery inference backend host {Host} returned an unrecognized outputType '{OutputType}'")]
        public static partial void UnrecognizedOutputType(ILogger logger, string host, string outputType);

        [LoggerMessage(9312, LogLevel.Warning,
            "Imagery inference backend host {Host} returned HTTP {StatusCode}")]
        public static partial void BackendErrorStatus(ILogger logger, string host, int statusCode);

        [LoggerMessage(9313, LogLevel.Warning,
            "Imagery inference admission denied for backend host {Host} with code '{AdmissionCode}'")]
        public static partial void AdmissionDenied(ILogger logger, string host, string admissionCode);

        [LoggerMessage(9314, LogLevel.Warning,
            "Imagery inference admission permit expired or was invalidated for backend host {Host}")]
        public static partial void AdmissionPermitExpired(ILogger logger, string host);
    }
}
