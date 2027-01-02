// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataEntityReply(Dictionary<string, object?> Entity, int StatusCode);

internal static class ODataJsonResponseWriter
{
    public static IResult CreateResponseResult(HttpContext context, ODataResponse response, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        if (!ODataProtocolHeaders.IsIeee754Compatible(context.Request, format))
        {
            return Results.Json(response, ODataJsonContext.Default.ODataResponse, contentType: contentType);
        }

        return Results.Text(
            EncodeCollection(new CollectionEnvelope(response.Context, response.Count, response.Value)
            {
                NextLink = response.NextLink,
                DeltaLink = response.DeltaLink
            }),
            contentType);
    }

    public static IResult CreateSearchResult(HttpContext context, ODataSearchResult result, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        return ODataProtocolHeaders.IsIeee754Compatible(context.Request, format)
            ? Results.Text(
                EncodeCollection(new CollectionEnvelope(result.Context, result.Count, result.Value) { NextLink = result.NextLink }),
                contentType)
            : Results.Json(result, ODataJsonContext.Default.ODataSearchResult, contentType: contentType);
    }

    public static IResult CreateAggregationResult(HttpContext context, ODataAggregationResult result, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        return ODataProtocolHeaders.IsIeee754Compatible(context.Request, format)
            ? Results.Text(EncodeCollection(new CollectionEnvelope(result.Context, result.Count, result.Value)), contentType)
            : Results.Json(result, ODataJsonContext.Default.ODataAggregationResult, contentType: contentType);
    }

    public static IResult CreateEntityResult(HttpContext context, ODataEntityReply reply, string? format)
    {
        var contentType = ODataUtilityService.GetODataContentType(context.Request, format);
        return ODataProtocolHeaders.IsIeee754Compatible(context.Request, format)
            ? Results.Text(EncodeEntity(reply.Entity), contentType, reply.StatusCode)
            : Results.Json(
                reply.Entity,
                ODataJsonContext.Default.DictionaryStringObject,
                contentType: contentType,
                statusCode: reply.StatusCode);
    }

    public static byte[] EncodeEntity(Dictionary<string, object?> entity)
        => Encode(values => values.WriteObject(entity));

    private static byte[] EncodeCollection(CollectionEnvelope envelope)
        => Encode(values => WriteCollection(values, envelope));

    private static byte[] Encode(Action<ODataJsonValueWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(new ODataJsonValueWriter(writer, ODataNumberEncoding.Ieee754Compatible));
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteCollection(ODataJsonValueWriter values, CollectionEnvelope envelope)
    {
        var writer = values.Writer;
        writer.WriteStartObject();
        if (envelope.Context is not null)
        {
            writer.WriteString("@odata.context", envelope.Context);
        }

        if (envelope.Count is { } count)
        {
            writer.WritePropertyName("@odata.count");
            values.WriteInt64(count);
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
        values.WriteArray(envelope.Value);
        writer.WriteEndObject();
    }

    private sealed record CollectionEnvelope(string? Context, long? Count, object[] Value)
    {
        public string? NextLink { get; init; }
        public string? DeltaLink { get; init; }
    }
}
