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
    private readonly StringBuilder _builder = new();
    private int _changeSetCount;

    public string Write(ODataBatchResponse response, string boundary)
    {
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
                AppendHttpPart(boundary, items[index]);
            }
            else
            {
                AppendChangeSet(boundary, items[index..end]);
            }

            index = end;
        }

        _builder.Append("--").Append(boundary).Append("--\r\n");
        return _builder.ToString();
    }

    private void AppendChangeSet(string boundary, ODataBatchResponseItem[] changeSet)
    {
        var failures = changeSet.Where(static item => item.Status >= 400).ToArray();
        if (failures.Length > 0)
        {
            AppendHttpPart(boundary, failures.FirstOrDefault(static item => item.Status != FailedDependencyStatus) ?? failures[0]);
            return;
        }

        var changeSetBoundary = $"changesetresponse_{++_changeSetCount}_{Guid.NewGuid():N}";
        _builder.Append("--").Append(boundary).Append("\r\n");
        _builder.Append("Content-Type: multipart/mixed;boundary=").Append(changeSetBoundary).Append("\r\n\r\n");
        foreach (var item in changeSet)
        {
            AppendHttpPart(changeSetBoundary, item);
        }

        _builder.Append("--").Append(changeSetBoundary).Append("--\r\n");
    }

    private void AppendHttpPart(string boundary, ODataBatchResponseItem item)
    {
        _builder.Append("--").Append(boundary).Append("\r\n");
        _builder.Append("Content-Type: application/http\r\n");
        _builder.Append("Content-Transfer-Encoding: binary\r\n");
        if (!string.IsNullOrWhiteSpace(item.Id))
        {
            _builder.Append("Content-ID: ").Append(SanitizeHeaderValue(item.Id)).Append("\r\n");
        }

        _builder.Append("\r\n");
        _builder.Append("HTTP/1.1 ")
            .Append(item.Status.ToString(CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(ReasonPhrases.GetReasonPhrase(item.Status))
            .Append("\r\n");

        _builder.Append("OData-Version: ").Append(SanitizeHeaderValue(odataVersion)).Append("\r\n");
        AppendResponseHeaders(item.Headers);

        var bodyJson = item.Body is null ? null : SerializeBody(item.Body);
        if (bodyJson != null)
        {
            var contentType = item.Headers?.GetValueOrDefault("Content-Type") ?? "application/json";
            _builder.Append("Content-Type: ").Append(SanitizeHeaderValue(contentType)).Append("\r\n");
            _builder.Append("Content-Length: ")
                .Append(Encoding.UTF8.GetByteCount(bodyJson).ToString(CultureInfo.InvariantCulture))
                .Append("\r\n");
        }

        _builder.Append("\r\n");
        if (bodyJson != null)
        {
            _builder.Append(bodyJson).Append("\r\n");
        }
    }

    private void AppendResponseHeaders(Dictionary<string, string>? headers)
    {
        foreach (var header in headers ?? [])
        {
            var key = SanitizeHeaderValue(header.Key);
            if (key.Length == 0
                || key.Contains(':', StringComparison.Ordinal)
                || key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _builder.Append(key).Append(": ").Append(SanitizeHeaderValue(header.Value)).Append("\r\n");
        }
    }

    private static string SanitizeHeaderValue(string value)
        => value.Contains('\r') || value.Contains('\n')
            ? value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)
            : value;

    private static string SerializeBody(object body) => body switch
    {
        ODataError error => JsonSerializer.Serialize(error, ODataJsonContext.Default.ODataError),
        ODataResponse odataResponse => JsonSerializer.Serialize(odataResponse, ODataJsonContext.Default.ODataResponse),
        Dictionary<string, object?> dictionary => JsonSerializer.Serialize(dictionary, ODataJsonContext.Default.DictionaryStringObject),
        _ => JsonSerializer.Serialize(body, ODataJsonContext.Default.Object)
    };
}
