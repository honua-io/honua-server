// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.MultiTenancy;

internal enum TenantDenialKind
{
    AuthenticationRequired,
    InvalidTenantHeader,
    PermissionDenied,
    TenantSuspended,
    TenantDeleted,
}

internal static class TenantDenialResponseWriter
{
    private const string CorrelationHeaderName = "X-Correlation-ID";
    private const int JsonRpcServerError = -32000;
    private const int JsonRpcInvalidParamsError = -32602;
    internal const int MaxAnonymousMcpBatchErrors = 5;
    internal const int MaxAuthenticatedMcpBatchErrors = 50;
    internal const int MaxMcpInspectionBytes = 16 * 1024;

    internal static Task WriteAsync(HttpContext context, TenantDenialKind denial)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.Headers[CorrelationHeaderName] = context.TraceIdentifier;
        if (denial == TenantDenialKind.AuthenticationRequired)
        {
            AddAuthenticationChallenge(context);
        }

        if (IsMcpJsonRpcRequest(context.Request))
        {
            return WriteMcpAsync(context, denial);
        }

        if (IsGrpcRequest(context.Request))
        {
            WriteGrpc(context, denial);
            return Task.CompletedTask;
        }

        var statusCode = GetHttpStatusCode(denial);
        var machineCode = GetMachineCode(denial);
        var errorResponse = new StandardErrorResponse(
            statusCode,
            GetHttpTitle(denial),
            GetMessage(denial),
            [$"CorrelationId: {context.TraceIdentifier}"]);
        var options = new ErrorResponseFormatterOptions
        {
            MachineCode = machineCode,
            ODataErrorCode = machineCode,
            WfsExceptionCode = GetXmlCode(denial),
            WcsExceptionCode = GetXmlCode(denial),
            WmtsExceptionCode = GetXmlCode(denial),
            WmsExceptionCode = GetXmlCode(denial),
            GeoServicesBodyCode = GetGeoServicesBodyCode(denial),
        };

        return StandardErrorResponseFormatter.WriteErrorAsync(context, errorResponse, options);
    }

    internal static async Task<bool> IsTenantBoundMcpRequestAsync(HttpRequest request)
    {
        if (!IsMcpRequest(request.Path))
        {
            return false;
        }

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsDelete(request.Method))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method) || request.ContentLength == 0)
        {
            return false;
        }

        return await WithBoundedMcpPrefixAsync(
            request,
            static (payload, bytesRead) => IsTenantBoundMcpPayload(payload, bytesRead),
            request.HttpContext.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsTenantBoundMcpPayload(ReadOnlyMemory<byte> payload, int bytesRead)
    {
        if (bytesRead == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Any(IsTenantBoundMcpElement)
                : IsTenantBoundMcpElement(document.RootElement);
        }
        catch (JsonException)
        {
            // Fail closed when a tenantless MCP payload exceeds the bounded inspection cap.
            return bytesRead == MaxMcpInspectionBytes;
        }
    }

    private static async Task<TResult> WithBoundedMcpPrefixAsync<TResult>(
        HttpRequest request,
        Func<ReadOnlyMemory<byte>, int, TResult> inspect,
        CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        var buffer = ArrayPool<byte>.Shared.Rent(MaxMcpInspectionBytes);
        try
        {
            var bytesRead = await request.Body.ReadAtLeastAsync(
                buffer.AsMemory(0, MaxMcpInspectionBytes),
                minimumBytes: MaxMcpInspectionBytes,
                throwOnEndOfStream: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return inspect(buffer.AsMemory(0, bytesRead), bytesRead);
        }
        finally
        {
            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }

            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteMcpAsync(HttpContext context, TenantDenialKind denial)
    {
        var maxBatchErrors = context.User?.Identity?.IsAuthenticated == true
            ? MaxAuthenticatedMcpBatchErrors
            : MaxAnonymousMcpBatchErrors;
        var request = await InspectMcpRequestAsync(context.Request, maxBatchErrors, context.RequestAborted)
            .ConfigureAwait(false);
        if (request.Shape == McpRequestShape.Notification)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
        {
            WriteMcpPayload(writer, request, new McpDenial(context, denial));
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(output.WrittenMemory, context.RequestAborted).ConfigureAwait(false);
    }

    private static void WriteMcpPayload(Utf8JsonWriter writer, McpRequestInspection request, McpDenial denial)
    {
        if (request.Shape != McpRequestShape.Batch)
        {
            WriteMcpError(writer, denial, new McpErrorEntry(request.Ids.Count == 0 ? null : request.Ids[0]));
            return;
        }

        writer.WriteStartArray();
        var ids = request.Ids.Count == 0 && request.Omission.Count == 0
            ? new JsonElement?[] { null }
            : request.Ids;
        foreach (var id in ids)
        {
            WriteMcpError(writer, denial, new McpErrorEntry(id));
        }

        if (request.Omission.Count > 0)
        {
            var summary = BuildOmittedSummaryMessage(denial.Kind, request.Omission);
            WriteMcpError(writer, denial, new McpErrorEntry(null, summary));
        }

        writer.WriteEndArray();
    }

    private static string BuildOmittedSummaryMessage(TenantDenialKind denial, McpBatchOmission omission)
    {
        var countText = omission.Count.ToString(CultureInfo.InvariantCulture);
        var noun = omission.Count == 1 ? "item was" : "items were";
        var qualifier = omission.State == McpScanState.Truncated ? " or more" : string.Empty;
        return $"{countText}{qualifier} additional batch {noun} refused. {GetMessage(denial)}";
    }

    private static void WriteMcpError(Utf8JsonWriter writer, McpDenial mcpDenial, McpErrorEntry entry)
    {
        var id = entry.Id;
        var denial = mcpDenial.Kind;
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
        writer.WriteNumber("code", GetJsonRpcErrorCode(denial));
        writer.WriteString("message", entry.MessageOverride ?? GetMessage(denial));
        writer.WriteStartObject("data");
        writer.WriteString("code", GetMachineCode(denial));
        writer.WriteString("correlationId", mcpDenial.Context.TraceIdentifier);
        if (denial == TenantDenialKind.AuthenticationRequired)
        {
            writer.WriteBoolean("requiresReauthentication", true);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static Task<McpRequestInspection> InspectMcpRequestAsync(
        HttpRequest request,
        int maxBatchErrors,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            return Task.FromResult(McpRequestInspection.Empty);
        }

        return WithBoundedMcpPrefixAsync(
            request,
            (payload, bytesRead) => InspectBoundedMcpPayload(payload, bytesRead, maxBatchErrors),
            cancellationToken);
    }

    private static McpRequestInspection InspectBoundedMcpPayload(
        ReadOnlyMemory<byte> payload,
        int bytesRead,
        int maxBatchErrors)
    {
        if (bytesRead == 0)
        {
            return McpRequestInspection.Empty;
        }

        if (ParseCompleteMcpPayloadOrNull(payload, maxBatchErrors) is { } inspection)
        {
            return inspection;
        }

        return bytesRead == MaxMcpInspectionBytes
            ? ParseTruncatedPayload(payload.Span, maxBatchErrors)
            : McpRequestInspection.Empty;
    }

    private static McpRequestInspection? ParseCompleteMcpPayloadOrNull(ReadOnlyMemory<byte> payload, int maxBatchErrors)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return ParseCompleteBatch(document.RootElement, maxBatchErrors);
            }

            return document.RootElement.ValueKind == JsonValueKind.Object
                ? ParseSingleObject(document.RootElement)
                : McpRequestInspection.Empty;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static McpRequestInspection ParseTruncatedPayload(ReadOnlySpan<byte> payload, int maxBatchErrors)
        => IsJsonArray(payload)
            ? ParseTruncatedBatchPrefix(payload, maxBatchErrors)
            : ParseTruncatedObjectPrefix(payload);

    private static McpRequestInspection ParseCompleteBatch(JsonElement array, int maxBatchErrors)
    {
        var collector = new McpBatchCollector(maxBatchErrors);
        foreach (var element in array.EnumerateArray())
        {
            collector.Record(ParseMcpBatchItem(element));
        }

        return collector.Build(McpScanState.Complete);
    }

    private static McpRequestInspection ParseSingleObject(JsonElement element)
    {
        var item = ParseMcpBatchItem(element);
        if (item.IsNotification)
        {
            return McpRequestInspection.Notification;
        }

        return new McpRequestInspection(McpRequestShape.SingleObject, [item.Id], default);
    }

    private static McpRequestInspection ParseTruncatedObjectPrefix(ReadOnlySpan<byte> payload)
    {
        var scanner = new TruncatedMcpReader(payload);
        try
        {
            return scanner.Read()
                ? scanner.ParseSingleObject()
                : McpRequestInspection.Empty;
        }
        catch (JsonException)
        {
            // Keep the single-object error shape when a non-array prefix is malformed.
            return McpRequestInspection.Empty;
        }
    }

    private static McpRequestInspection ParseTruncatedBatchPrefix(ReadOnlySpan<byte> payload, int maxBatchErrors)
    {
        var collector = new McpBatchCollector(maxBatchErrors);
        var scanner = new TruncatedMcpReader(payload);
        try
        {
            if (!scanner.Read() || scanner.TokenType != JsonTokenType.StartArray)
            {
                return McpRequestInspection.Empty;
            }

            scanner.ScanBatchItems(collector);
        }
        catch (JsonException)
        {
            // Keep items already observed before the truncation boundary.
        }

        return collector.Build(McpScanState.Truncated);
    }

    private ref struct TruncatedMcpReader(ReadOnlySpan<byte> payload)
    {
        private Utf8JsonReader _reader = new(payload, isFinalBlock: false, state: default);
        private PrefixItemState _item;

        public readonly JsonTokenType TokenType => _reader.TokenType;

        public bool Read() => _reader.Read();

        public McpRequestInspection ParseSingleObject()
        {
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                return McpRequestInspection.Empty;
            }

            JsonElement? id = null;
            while (_reader.Read())
            {
                if (_reader.TokenType != JsonTokenType.PropertyName
                    || _reader.CurrentDepth != 1
                    || !_reader.ValueTextEquals("id"u8))
                {
                    continue;
                }

                var value = TryReadJsonValue();
                if (!value.HasValue)
                {
                    break;
                }

                id = IsValidMcpRequestId(value.Value) ? value.Value : null;
            }

            return new McpRequestInspection(McpRequestShape.SingleObject, [id], default);
        }

        public void ScanBatchItems(McpBatchCollector collector)
        {
            _item = default;
            while (_reader.Read())
            {
                if (!_item.Active && _reader.CurrentDepth == 1)
                {
                    BeginPrefixItem(collector);
                    continue;
                }

                if (_item.Active && _reader.CurrentDepth == 2 && _reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (!ReadPrefixItemProperty())
                    {
                        break;
                    }

                    continue;
                }

                if (_item.Active
                    && _reader.CurrentDepth == 1
                    && _reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    collector.Record(new McpBatchItem(_item.Id, _item.IsNotification));
                    _item = default;
                }
            }

            if (_item.Active && (!_item.IsNotification || !collector.HasCapacity))
            {
                collector.RecordRequest(_item.HasId ? _item.Id : null);
            }
        }

        private void BeginPrefixItem(McpBatchCollector collector)
        {
            if (_reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                _item = new PrefixItemState { Active = true, IsObject = _reader.TokenType == JsonTokenType.StartObject };
            }
            else if (_reader.TokenType is not JsonTokenType.EndArray)
            {
                collector.RecordRequest(null);
            }
        }

        private bool ReadPrefixItemProperty()
        {
            if (!_item.IsObject)
            {
                return true;
            }

            if (_reader.ValueTextEquals("id"u8))
            {
                var value = TryReadJsonValue();
                if (!value.HasValue)
                {
                    return false;
                }

                _item.HasId = true;
                _item.Id = IsValidMcpRequestId(value.Value) ? value.Value : null;
                return true;
            }

            if (_reader.ValueTextEquals("method"u8))
            {
                if (!_reader.Read())
                {
                    return false;
                }

                if (_reader.TokenType == JsonTokenType.String)
                {
                    _item.IsNotificationMethod = _reader.GetString()?.StartsWith("notifications/", StringComparison.Ordinal) == true;
                }
            }

            return true;
        }

        private JsonElement? TryReadJsonValue()
        {
            if (!_reader.Read())
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.ParseValue(ref _reader);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static bool IsJsonArray(ReadOnlySpan<byte> payload)
    {
        var index = 0;
        while (index < payload.Length && char.IsWhiteSpace((char)payload[index]))
        {
            index++;
        }

        return index < payload.Length && payload[index] == (byte)'[';
    }

    private static bool IsMcpJsonRpcRequest(HttpRequest request)
        => HttpMethods.IsPost(request.Method) && IsMcpRequest(request.Path);

    private static McpBatchItem ParseMcpBatchItem(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new McpBatchItem(null, false);
        }

        var hasId = element.TryGetProperty("id", out var id);
        var method = element.TryGetProperty("method", out var methodElement)
            && methodElement.ValueKind == JsonValueKind.String
            ? methodElement.GetString()
            : null;
        var isNotification = !hasId
            && method?.StartsWith("notifications/", StringComparison.Ordinal) == true;
        JsonElement? normalizedId = hasId && IsValidMcpRequestId(id) ? id.Clone() : null;
        return new McpBatchItem(normalizedId, isNotification);
    }

    private static bool IsTenantBoundMcpElement(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("method", out var method)
            && method.ValueKind == JsonValueKind.String
            && (string.Equals(method.GetString(), "tools/call", StringComparison.Ordinal)
                || string.Equals(method.GetString(), "resources/read", StringComparison.Ordinal));

    private static bool IsValidMcpRequestId(JsonElement id)
    {
        if (id.ValueKind == JsonValueKind.String)
        {
            return true;
        }

        if (id.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        var raw = id.GetRawText().AsSpan();
        var start = raw.Length > 0 && raw[0] == '-' ? 1 : 0;
        return start < raw.Length && raw[start..].IndexOfAny('.', 'e', 'E') < 0;
    }

    private static void WriteGrpc(HttpContext context, TenantDenialKind denial)
    {
        var status = denial switch
        {
            TenantDenialKind.AuthenticationRequired => 16,
            TenantDenialKind.InvalidTenantHeader => 3,
            _ => 7,
        };
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/grpc";
        context.Response.Headers["grpc-status"] = status.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["grpc-message"] = Uri.EscapeDataString(GetMessage(denial));
        context.Response.Headers["honua-error-code"] = GetMachineCode(denial);
        context.Response.Headers["correlation-id"] = context.TraceIdentifier;
    }

    private static bool IsMcpRequest(PathString path)
        => path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/mcp/", StringComparison.OrdinalIgnoreCase);

    private static bool IsGrpcRequest(HttpRequest request)
        => request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;

    private enum McpScanState
    {
        Complete,
        Truncated,
    }

    private readonly record struct McpBatchOmission(int Count, McpScanState State);

    private readonly record struct McpBatchItem(JsonElement? Id, bool IsNotification);

    private readonly record struct McpDenial(HttpContext Context, TenantDenialKind Kind);

    private readonly record struct McpErrorEntry(JsonElement? Id, string? MessageOverride = null);

    private struct PrefixItemState
    {
        public bool Active;
        public bool IsObject;
        public bool HasId;
        public JsonElement? Id;
        public bool IsNotificationMethod;

        public readonly bool IsNotification => IsObject && !HasId && IsNotificationMethod;
    }

    private enum McpRequestShape
    {
        SingleObject,
        Notification,
        EmptyBatch,
        Batch,
    }

    private sealed record McpRequestInspection(
        McpRequestShape Shape,
        IReadOnlyList<JsonElement?> Ids,
        McpBatchOmission Omission)
    {
        public static McpRequestInspection Empty { get; } = new(McpRequestShape.SingleObject, [], default);

        public static McpRequestInspection Notification { get; } = new(McpRequestShape.Notification, [], default);
    }

    private sealed class McpBatchCollector(int maxIds)
    {
        private readonly List<JsonElement?> _ids = [];

        public int TotalItems { get; private set; }

        public int OmittedCount { get; private set; }

        public bool HasCapacity => _ids.Count < maxIds;

        public void Record(McpBatchItem item)
        {
            if (item.IsNotification)
            {
                TotalItems++;
                return;
            }

            RecordRequest(item.Id);
        }

        public void RecordRequest(JsonElement? id)
        {
            TotalItems++;
            if (HasCapacity)
            {
                _ids.Add(id);
            }
            else
            {
                OmittedCount++;
            }
        }

        public McpRequestInspection Build(McpScanState state)
        {
            var shape = McpRequestShape.Batch;
            if (state == McpScanState.Complete && TotalItems == 0)
            {
                shape = McpRequestShape.EmptyBatch;
            }
            else if (state == McpScanState.Complete && TotalItems > 0 && _ids.Count == 0 && OmittedCount == 0)
            {
                shape = McpRequestShape.Notification;
            }

            return new McpRequestInspection(shape, _ids, new McpBatchOmission(OmittedCount, state));
        }
    }

    private static void AddAuthenticationChallenge(HttpContext context)
    {
        const string bearerChallenge = "Bearer";
        var challenge = bearerChallenge;
        if (IsMcpRequest(context.Request.Path))
        {
            var oidc = context.RequestServices?.GetService<IOptions<OidcAuthenticationOptions>>()?.Value;
            if (oidc is not null && OidcProviderCatalog.GetMcpAuthorizationServers(oidc).Count > 0)
            {
                var metadata = $"{BaseUrlResolver.GetBaseUrl(context).TrimEnd('/')}/.well-known/oauth-protected-resource/mcp";
                challenge = $"{bearerChallenge} resource_metadata=\"{metadata}\"";
            }
        }

        AuthenticationChallenge.AppendUniqueChallenge(context, challenge);
    }

    private static int GetHttpStatusCode(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => StatusCodes.Status401Unauthorized,
        TenantDenialKind.InvalidTenantHeader => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status403Forbidden,
    };

    private static string GetHttpTitle(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => "Authentication Required",
        TenantDenialKind.InvalidTenantHeader => "Bad Request",
        _ => "Forbidden",
    };

    private static int GetGeoServicesBodyCode(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => GeoServicesErrorCodes.TokenRequired,
        TenantDenialKind.InvalidTenantHeader => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status403Forbidden,
    };

    private static int GetJsonRpcErrorCode(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.InvalidTenantHeader => JsonRpcInvalidParamsError,
        _ => JsonRpcServerError,
    };

    private static string GetMachineCode(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => "authentication_required",
        TenantDenialKind.InvalidTenantHeader => "invalid_tenant_header",
        TenantDenialKind.PermissionDenied => "permission_denied",
        TenantDenialKind.TenantSuspended => "tenant_suspended",
        TenantDenialKind.TenantDeleted => "tenant_deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(denial), denial, null),
    };

    private static string GetXmlCode(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => "AuthenticationRequired",
        TenantDenialKind.InvalidTenantHeader => "InvalidParameterValue",
        TenantDenialKind.PermissionDenied => "AccessDenied",
        TenantDenialKind.TenantSuspended => "TenantSuspended",
        TenantDenialKind.TenantDeleted => "TenantDeleted",
        _ => throw new ArgumentOutOfRangeException(nameof(denial), denial, null),
    };

    private static string GetMessage(TenantDenialKind denial) => denial switch
    {
        TenantDenialKind.AuthenticationRequired => "Authentication with a tenant claim is required.",
        TenantDenialKind.InvalidTenantHeader => "The X-Honua-Tenant header is invalid.",
        TenantDenialKind.PermissionDenied => "The caller is not authorized to select this tenant.",
        TenantDenialKind.TenantSuspended => "Tenant access is currently suspended.",
        TenantDenialKind.TenantDeleted => "Tenant access is unavailable.",
        _ => throw new ArgumentOutOfRangeException(nameof(denial), denial, null),
    };
}
