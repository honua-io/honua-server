// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Backpressure;

namespace Honua.Infrastructure.Models;

internal static class BackpressureResponseWriter
{
    private const int JsonRpcServerError = -32000;
    internal const int MaxAnonymousMcpBatchErrors = 5;
    internal const int MaxAuthenticatedMcpBatchErrors = 50;
    private const int MaxMcpInspectionBytes = 16 * 1024;
    private const string EventStreamMimeType = "text/event-stream";
    private static readonly byte[] SsePrefix = "event: message\ndata: "u8.ToArray();
    private static readonly byte[] SseSuffix = "\n\n"u8.ToArray();

    internal static async Task WriteAsync(
        HttpContext context,
        BackpressureResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(response);

        var (kind, retryAfterSeconds) = (response.Kind, response.RetryAfterSeconds);
        AddTransportHeaders(context, retryAfterSeconds);

        if (IsMcpPost(context))
        {
            await WriteMcpAsync(context, response, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsGrpc(context))
        {
            WriteGrpc(context, response);
            return;
        }

        var error = kind == BackpressureKind.Throttled
            ? StandardErrorResponse.TooManyRequests(response.Detail ?? "Too many requests. Please try again later.", retryAfterSeconds)
            : StandardErrorResponse.ServiceUnavailable(response.Detail ?? "The service is temporarily unavailable. Please try again later.", retryAfterSeconds);
        var machineCode = GetMachineCode(kind);
        var options = new ErrorResponseFormatterOptions
        {
            AdditionalHeaders = BuildHeaders(context, retryAfterSeconds),
            MachineCode = machineCode,
            ODataErrorCode = machineCode,
            WfsExceptionCode = machineCode,
            WmsExceptionCode = machineCode,
            Retryable = true,
            RetryAfterSeconds = retryAfterSeconds,
        };

        await StandardErrorResponseFormatter.WriteErrorAsync(context, error, options).ConfigureAwait(false);
    }

    private static async Task WriteMcpAsync(
        HttpContext context,
        BackpressureResponse response,
        CancellationToken cancellationToken)
    {
        var frame = new McpErrorFrame(response, context.TraceIdentifier);
        var maxBatchErrors = context.User?.Identity?.IsAuthenticated == true
            ? MaxAuthenticatedMcpBatchErrors
            : MaxAnonymousMcpBatchErrors;
        var request = await InspectMcpRequestAsync(context.Request, maxBatchErrors, cancellationToken).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        var eventStream = AcceptsEventStream(context);
        ArrayBufferWriter<byte>? buffered = eventStream ? new ArrayBufferWriter<byte>() : null;
        IBufferWriter<byte> output = eventStream
            ? (IBufferWriter<byte>)buffered!
            : context.Response.BodyWriter;

        context.Response.ContentType = "application/json";
        if (eventStream)
        {
            context.Response.ContentType = EventStreamMimeType;
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.Headers["Connection"] = "keep-alive";
        }

        await using var writer = new Utf8JsonWriter(output);
        WriteMcpPayload(writer, request, frame);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (buffered is not null)
        {
            await context.Response.Body.WriteAsync(SsePrefix, cancellationToken).ConfigureAwait(false);
            await context.Response.Body.WriteAsync(buffered.WrittenMemory, cancellationToken).ConfigureAwait(false);
            await context.Response.Body.WriteAsync(SseSuffix, cancellationToken).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void WriteMcpPayload(Utf8JsonWriter writer, McpRequestInspection request, McpErrorFrame frame)
    {
        if (!request.IsBatch)
        {
            WriteMcpError(writer, request.Ids.Count == 0 ? null : request.Ids[0], frame);
            return;
        }

        writer.WriteStartArray();
        var ids = request.Ids.Count == 0 && request.Omission.Count == 0
            ? new JsonElement?[] { null }
            : request.Ids;
        foreach (var id in ids)
        {
            WriteMcpError(writer, id, frame);
        }

        if (request.Omission.Count > 0)
        {
            WriteMcpError(writer, id: null, BuildOmittedSummaryFrame(frame, request.Omission));
        }

        writer.WriteEndArray();
    }

    private static McpErrorFrame BuildOmittedSummaryFrame(McpErrorFrame frame, McpBatchOmission omission)
    {
        var countText = omission.Count.ToString(CultureInfo.InvariantCulture);
        var noun = omission.Count == 1 ? "item was" : "items were";
        var qualifier = omission.State == McpScanState.Truncated ? " or more" : string.Empty;
        var baseMessage = GetMcpErrorMessage(frame.Response);
        var summary = $"{countText}{qualifier} additional batch {noun} refused. {baseMessage}";
        return frame with { Response = frame.Response with { Detail = summary } };
    }

    private static string GetMcpErrorMessage(BackpressureResponse response)
        => response.Detail ?? (response.Kind == BackpressureKind.Throttled
            ? "Request rate limit exceeded. Retry after the advised delay."
            : "The service is temporarily unavailable. Retry after the advised delay.");

    private static void WriteMcpError(Utf8JsonWriter writer, JsonElement? id, McpErrorFrame frame)
    {
        var (kind, retryAfterSeconds) = (frame.Response.Kind, frame.Response.RetryAfterSeconds);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        if (id.HasValue)
        {
            id.Value.WriteTo(writer);
        }
        else
        {
            writer.WriteNullValue();
        }

        writer.WriteStartObject("error");
        writer.WriteNumber("code", JsonRpcServerError);
        writer.WriteString("message", GetMcpErrorMessage(frame.Response));
        writer.WriteStartObject("data");
        writer.WriteString("code", kind == BackpressureKind.Throttled ? "resource_exhausted" : "unavailable");
        writer.WriteBoolean("retryable", true);
        if (retryAfterSeconds.HasValue)
        {
            writer.WriteNumber("retryAfterSeconds", retryAfterSeconds.Value);
        }

        writer.WriteString("correlationId", frame.CorrelationId);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteGrpc(HttpContext context, BackpressureResponse response)
    {
        var (kind, retryAfterSeconds) = (response.Kind, response.RetryAfterSeconds);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/grpc";
        context.Response.ContentLength = 0;
        context.Response.Headers["grpc-status"] = kind == BackpressureKind.Throttled ? "8" : "14";
        context.Response.Headers["grpc-message"] = response.Detail ?? (kind == BackpressureKind.Throttled
            ? "Request rate limit exceeded"
            : "Service temporarily unavailable");
        context.Response.Headers[BackpressureMetadata.ErrorCodeKey] = GetMachineCode(kind);
        context.Response.Headers[BackpressureMetadata.RetryableKey] = "true";
        context.Response.Headers[BackpressureMetadata.CorrelationIdKey] = context.TraceIdentifier;
        if (retryAfterSeconds.HasValue)
        {
            context.Response.Headers[BackpressureMetadata.RetryAfterKey] =
                retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static async Task<McpRequestInspection> InspectMcpRequestAsync(
        HttpRequest request,
        int maxBatchErrors,
        CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        var buffer = ArrayPool<byte>.Shared.Rent(MaxMcpInspectionBytes);
        var bytesRead = 0;
        var isBatch = false;
        try
        {
            bytesRead = await request.Body.ReadAtLeastAsync(
                buffer.AsMemory(0, MaxMcpInspectionBytes),
                minimumBytes: MaxMcpInspectionBytes,
                throwOnEndOfStream: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            isBatch = IsJsonArray(buffer.AsSpan(0, bytesRead));
            var collector = new McpBatchIdCollector(maxBatchErrors);
            try
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, bytesRead));
                if (isBatch && document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in document.RootElement.EnumerateArray())
                    {
                        collector.Add(collector.HasCapacity ? ReadRequestId(element) : null);
                    }
                }
                else if (!isBatch && document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    collector.Add(ReadRequestId(document.RootElement));
                }

                return new McpRequestInspection(isBatch, collector.Ids, new McpBatchOmission(collector.OmittedCount, McpScanState.Complete));
            }
            catch (JsonException)
            {
                if (bytesRead != MaxMcpInspectionBytes)
                {
                    return new McpRequestInspection(isBatch, [], default);
                }

                ReadRequestIdsFromPrefix(buffer.AsSpan(0, bytesRead), isBatch, collector);
                return new McpRequestInspection(isBatch, collector.Ids, new McpBatchOmission(collector.OmittedCount, McpScanState.Truncated));
            }
        }
        catch (JsonException)
        {
            // The backpressure contract still uses a valid JSON-RPC response with a null id.
            return new McpRequestInspection(isBatch, [], default);
        }
        finally
        {
            request.Body.Position = 0;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static JsonElement? ReadRequestId(JsonElement request)
        => request.ValueKind == JsonValueKind.Object && request.TryGetProperty("id", out var id)
            ? id.Clone()
            : null;

    private static void ReadRequestIdsFromPrefix(
        ReadOnlySpan<byte> payload,
        bool isBatch,
        McpBatchIdCollector collector)
    {
        var reader = new Utf8JsonReader(payload, isFinalBlock: false, state: default);

        try
        {
            if (!reader.Read())
            {
                return;
            }

            if (!isBatch)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    return;
                }

                var hasId = false;
                JsonElement? id = null;
                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.PropertyName
                        || reader.CurrentDepth != 1
                        || !reader.ValueTextEquals("id"u8))
                    {
                        continue;
                    }

                    if (!reader.Read() || !TryReadJsonValue(ref reader, out var value))
                    {
                        break;
                    }

                    id = value;
                    hasId = true;
                }

                if (hasId)
                {
                    collector.Add(id);
                }

                return;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                return;
            }

            var activeItem = false;
            var activeItemHasId = false;
            JsonElement? activeItemId = null;
            while (reader.Read())
            {
                if (!activeItem && reader.CurrentDepth == 1)
                {
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        activeItem = true;
                        activeItemHasId = false;
                        activeItemId = null;
                    }
                    else if (reader.TokenType is not JsonTokenType.EndArray)
                    {
                        collector.Add(null);
                    }

                    continue;
                }

                if (activeItem
                    && collector.HasCapacity
                    && reader.CurrentDepth == 2
                    && reader.TokenType == JsonTokenType.PropertyName
                    && reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read() || !TryReadJsonValue(ref reader, out var value))
                    {
                        break;
                    }

                    activeItemId = value;
                    activeItemHasId = true;
                    continue;
                }

                if (activeItem
                    && reader.CurrentDepth == 1
                    && reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    collector.Add(activeItemHasId ? activeItemId : null);
                    activeItem = false;
                }
            }

            // A bounded prefix may end inside the final item. A complete id property
            // is still enough to correlate that visible request in the denial envelope.
            if (activeItem && (activeItemHasId || !collector.HasCapacity))
            {
                collector.Add(activeItemHasId ? activeItemId : null);
            }
        }
        catch (JsonException)
        {
            // Keep IDs already observed before malformed or incomplete input.
        }
    }

    private static bool TryReadJsonValue(ref Utf8JsonReader reader, out JsonElement value)
    {
        try
        {
            using var document = JsonDocument.ParseValue(ref reader);
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }

    internal static bool IsJsonArray(ReadOnlySpan<byte> payload)
    {
        var index = 0;
        while (index < payload.Length && char.IsWhiteSpace((char)payload[index]))
        {
            index++;
        }

        return index < payload.Length && payload[index] == (byte)'[';
    }

    private static bool AcceptsEventStream(HttpContext context)
        => context.Request.Headers.TryGetValue("Accept", out var accept) && accept.ToString().Split(',')
            .Select(media => media.Split(';', 2)[0].Trim())
            .Any(token => token.Equals(EventStreamMimeType, StringComparison.OrdinalIgnoreCase));

    private static void AddTransportHeaders(HttpContext context, int? retryAfterSeconds)
    {
        foreach (var header in BuildHeaders(context, retryAfterSeconds))
        {
            context.Response.Headers[header.Key] = header.Value;
        }
    }

    private static Dictionary<string, string> BuildHeaders(HttpContext context, int? retryAfterSeconds)
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Correlation-ID"] = context.TraceIdentifier,
            ["Honua-Retryable"] = "true",
        };

        if (retryAfterSeconds.HasValue)
        {
            headers["Retry-After"] = retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        return headers;
    }

    private static string GetMachineCode(BackpressureKind kind) => kind == BackpressureKind.Throttled
        ? BackpressureMetadata.RateLimitExceededCode
        : BackpressureMetadata.ServiceUnavailableCode;

    private static bool IsMcpPost(HttpContext context)
        => HttpMethods.IsPost(context.Request.Method)
            && (context.Request.Path.Equals(new PathString("/mcp"))
                || context.Request.Path.Equals(new PathString("/mcp/")));

    private static bool IsGrpc(HttpContext context)
        => context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true
            || context.Request.Path.StartsWithSegments("/honua.v1", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/geospatial.v1", StringComparison.OrdinalIgnoreCase);

    private enum McpScanState
    {
        Complete,
        Truncated,
    }

    private readonly record struct McpBatchOmission(int Count, McpScanState State);

    private sealed record McpRequestInspection(
        bool IsBatch,
        IReadOnlyList<JsonElement?> Ids,
        McpBatchOmission Omission);

    private sealed class McpBatchIdCollector(int maxIds)
    {
        public List<JsonElement?> Ids { get; } = [];

        public int OmittedCount { get; private set; }

        public bool HasCapacity => Ids.Count < maxIds;

        public void Add(JsonElement? id)
        {
            if (HasCapacity)
            {
                Ids.Add(id);
            }
            else
            {
                OmittedCount++;
            }
        }
    }

    private sealed record McpErrorFrame(BackpressureResponse Response, string CorrelationId);
}

// Detail, when set, replaces the generic message so the caller learns which limit refused it.
internal sealed record BackpressureResponse
{
    public required BackpressureKind Kind { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public string? Detail { get; init; }
}

internal enum BackpressureKind
{
    Throttled,
    Saturated,
}
