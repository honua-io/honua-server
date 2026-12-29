// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal static class ODataJsonResponseWriter
{
    public static IResult CreateResponseResult(HttpContext context, ODataResponse response, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        if (!ODataProtocolHeaders.IsIeee754Compatible(context.Request, format))
        {
            return Results.Json(response, ODataJsonContext.Default.ODataResponse, contentType: contentType);
        }

        var payload = SerializeEnvelope((response.Context, response.Count, response.NextLink, response.DeltaLink, response.Value));
        return new RawJsonResult(payload, contentType, StatusCodes.Status200OK);
    }

    public static IResult CreateSearchResult(HttpContext context, ODataSearchResult result, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        if (!ODataProtocolHeaders.IsIeee754Compatible(context.Request, format))
        {
            return Results.Json(result, ODataJsonContext.Default.ODataSearchResult, contentType: contentType);
        }

        var payload = SerializeEnvelope((result.Context, result.Count, result.NextLink, null, result.Value));
        return new RawJsonResult(payload, contentType, StatusCodes.Status200OK);
    }

    public static IResult CreateAggregationResult(HttpContext context, ODataAggregationResult result, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        if (!ODataProtocolHeaders.IsIeee754Compatible(context.Request, format))
        {
            return Results.Json(result, ODataJsonContext.Default.ODataAggregationResult, contentType: contentType);
        }

        var payload = SerializeEnvelope((result.Context, result.Count, null, null, result.Value));
        return new RawJsonResult(payload, contentType, StatusCodes.Status200OK);
    }

    public static IResult CreateDictionaryResult(
        HttpContext context,
        Dictionary<string, object?> entity,
        (string? Format, int StatusCode) options)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, options.Format);
        if (!ODataProtocolHeaders.IsIeee754Compatible(context.Request, options.Format))
        {
            return Results.Json(
                entity,
                ODataJsonContext.Default.DictionaryStringObject,
                contentType: contentType,
                statusCode: options.StatusCode);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObject(writer, entity);
        }

        return new RawJsonResult(buffer.WrittenSpan.ToArray(), contentType, options.StatusCode);
    }

    private static byte[] SerializeEnvelope((string? Context, long? Count, string? NextLink, string? DeltaLink, object[] Value) envelope)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEnvelope(writer, envelope);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteEnvelope(
        Utf8JsonWriter writer,
        (string? Context, long? Count, string? NextLink, string? DeltaLink, object[] Value) envelope)
    {
        writer.WriteStartObject();
        if (envelope.Context is not null)
        {
            writer.WriteString("@odata.context", envelope.Context);
        }

        if (envelope.Count.HasValue)
        {
            writer.WriteString("@odata.count", envelope.Count.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (envelope.NextLink is not null)
        {
            writer.WriteString("@odata.nextLink", envelope.NextLink);
        }

        if (envelope.DeltaLink is not null)
        {
            writer.WriteString("@odata.deltaLink", envelope.DeltaLink);
        }

        writer.WritePropertyName("value");
        WriteArray(writer, envelope.Value);
        writer.WriteEndObject();
    }

    private static void WriteObject(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> dictionary)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in dictionary)
        {
            writer.WritePropertyName(key);
            WriteValue(writer, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable<object?> items)
    {
        writer.WriteStartArray();
        foreach (var item in items)
        {
            WriteValue(writer, item);
        }

        writer.WriteEndArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s: writer.WriteStringValue(s); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case int i: writer.WriteNumberValue(i); break;
            case short sh: writer.WriteNumberValue(sh); break;
            case byte bt: writer.WriteNumberValue(bt); break;
            case long l: writer.WriteStringValue(l.ToString(CultureInfo.InvariantCulture)); break;
            case decimal dec: writer.WriteStringValue(dec.ToString(CultureInfo.InvariantCulture)); break;
            case double d: writer.WriteNumberValue(d); break;
            case float f: writer.WriteNumberValue(f); break;
            case DateTime dt: writer.WriteStringValue(dt); break;
            case DateTimeOffset dto: writer.WriteStringValue(dto); break;
            case ODataSpatialGeometry geometry:
                JsonSerializer.Serialize(writer, geometry, ODataJsonContext.Default.ODataSpatialGeometry);
                break;
            case ODataExpandedResponse expanded:
                WriteEnvelope(writer, (expanded.Context, expanded.Count, null, null, expanded.Value));
                break;
            case IReadOnlyDictionary<string, object?> dictionary:
                WriteObject(writer, dictionary);
                break;
            case IEnumerable<object?> items:
                WriteArray(writer, items);
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            default:
                JsonSerializer.Serialize(writer, value, ODataJsonContext.Default.Object);
                break;
        }
    }

    private sealed class RawJsonResult(byte[] payload, string contentType, int statusCode) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = contentType;
            return httpContext.Response.Body.WriteAsync(payload, httpContext.RequestAborted).AsTask();
        }
    }
}
