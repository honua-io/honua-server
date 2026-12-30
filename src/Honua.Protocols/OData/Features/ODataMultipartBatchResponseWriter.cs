// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Infrastructure.Models;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Protocols.OData;

// OData 4.01 Part 1 section 11.7.7.5: the multipart response matches the request part for part. A
// change set is answered by a nested multipart part, or by one application/http part when it failed.
internal sealed class ODataMultipartBatchResponseWriter(string odataVersion)
{
    private const int FailedDependencyStatus = 424;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private int _changeSetCount;

    public string Write(ODataBatchResponse response, string boundary)
        => Utf8NoBom.GetString(WriteBytes(response, boundary));

    public byte[] WriteBytes(ODataBatchResponse response, string boundary)
    {
        using var stream = new MemoryStream();
        var items = response.Responses;
        for (var index = 0; index < items.Length;)
        {
            var group = items[index].AtomicityGroup;
            var end = index + 1;
            while (group is not null && end < items.Length && items[end].AtomicityGroup == group)
            {
                end++;
            }

            if (group is null)
            {
                AppendHttpPart(stream, boundary, items[index]);
            }
            else
            {
                AppendChangeSet(stream, boundary, items[index..end]);
            }

            index = end;
        }

        WriteUtf8(stream, $"--{boundary}--\r\n");
        return stream.ToArray();
    }

    private void AppendChangeSet(MemoryStream stream, string boundary, ODataBatchResponseItem[] changeSet)
    {
        var failures = changeSet.Where(static item => item.Status >= 400).ToArray();
        if (failures.Length > 0)
        {
            AppendHttpPart(stream, boundary, failures.FirstOrDefault(static item => item.Status != FailedDependencyStatus) ?? failures[0]);
            return;
        }

        var changeSetBoundary = $"changesetresponse_{++_changeSetCount}_{Guid.NewGuid():N}";
        WriteUtf8(stream, $"--{boundary}\r\n");
        WriteUtf8(stream, $"Content-Type: multipart/mixed;boundary={changeSetBoundary}\r\n\r\n");
        foreach (var item in changeSet)
        {
            AppendHttpPart(stream, changeSetBoundary, item);
        }

        WriteUtf8(stream, $"--{changeSetBoundary}--\r\n");
    }

    private void AppendHttpPart(MemoryStream stream, string boundary, ODataBatchResponseItem item)
    {
        WriteUtf8(stream, $"--{boundary}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n");
        if (!string.IsNullOrWhiteSpace(item.Id))
        {
            WriteUtf8(stream, $"Content-ID: {SanitizeHeaderValue(item.Id)}\r\n");
        }

        var reason = ReasonPhrases.GetReasonPhrase(item.Status);
        WriteUtf8(stream, $"\r\nHTTP/1.1 {item.Status.ToString(CultureInfo.InvariantCulture)} {reason}\r\n");
        WriteUtf8(stream, $"OData-Version: {SanitizeHeaderValue(odataVersion)}\r\n");
        AppendResponseHeaders(stream, item.Headers);
        WritePartBody(stream, item);
    }

    private static void AppendResponseHeaders(MemoryStream stream, Dictionary<string, string>? headers)
    {
        foreach (var header in headers ?? [])
        {
            var key = SanitizeHeaderValue(header.Key);
            if (key.Length == 0 ||
                key.Contains(':', StringComparison.Ordinal) ||
                key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            WriteUtf8(stream, $"{key}: {SanitizeHeaderValue(header.Value)}\r\n");
        }
    }

    private static void WritePartBody(MemoryStream stream, ODataBatchResponseItem item)
    {
        if (item.RawBody is { Length: > 0 } rawBody)
        {
            var contentType = string.IsNullOrWhiteSpace(item.RawContentType)
                ? "application/octet-stream"
                : SanitizeHeaderValue(item.RawContentType);
            WriteUtf8(stream, $"Content-Type: {contentType}\r\n");
            WriteUtf8(stream, $"Content-Length: {rawBody.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
            stream.Write(rawBody, 0, rawBody.Length);
            WriteUtf8(stream, "\r\n");
            return;
        }

        var bodyJson = item.Body is null ? null : SerializeBody(item.Body);
        if (bodyJson is null)
        {
            WriteUtf8(stream, "\r\n");
            return;
        }

        var jsonBytes = Utf8NoBom.GetBytes(bodyJson);
        WriteUtf8(stream, "Content-Type: application/json\r\n");
        WriteUtf8(stream, $"Content-Length: {jsonBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        stream.Write(jsonBytes, 0, jsonBytes.Length);
        WriteUtf8(stream, "\r\n");
    }

    private static string SanitizeHeaderValue(string value)
        => value.Contains('\r') || value.Contains('\n')
            ? value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)
            : value;

    private static void WriteUtf8(MemoryStream stream, string value)
    {
        var bytes = Utf8NoBom.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string SerializeBody(object body) => body switch
    {
        ODataError error => JsonSerializer.Serialize(error, ODataJsonContext.Default.ODataError),
        ODataResponse odataResponse => JsonSerializer.Serialize(odataResponse, ODataJsonContext.Default.ODataResponse),
        Dictionary<string, object?> dictionary => JsonSerializer.Serialize(dictionary, ODataJsonContext.Default.DictionaryStringObject),
        _ => JsonSerializer.Serialize(body, ODataJsonContext.Default.Object)
    };
}
