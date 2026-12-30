// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private const string AcceptHeader = "Accept";
    private const string ContentTypeHeader = "Content-Type";

    private static Dictionary<string, string>? WithInheritedNumberEncoding(
        Dictionary<string, string>? partHeaders,
        HttpRequest batch)
    {
        if (EnvelopeEncoding(batch) == ODataNumberEncoding.Standard || GetHeaderValue(partHeaders, AcceptHeader) is not null)
        {
            return partHeaders;
        }

        return WithHeader(partHeaders, AcceptHeader, batch.Headers.Accept.ToString());
    }

    private static ODataBatchResponseItem EncodeChangeSetItem(
        ODataBatchResponseItem item,
        BatchSegment changeSet,
        HttpRequest batch)
    {
        if (item.Body is not Dictionary<string, object?> entity)
        {
            return item;
        }

        var request = changeSet.Requests.First(request => request.Id == item.Id);
        var contentType = ODataUtilityService.GetODataContentType();
        if (ODataProtocolHeaders.IsIeee754CompatibleMediaType(GetHeaderValue(request.Headers, AcceptHeader)))
        {
            contentType += ODataProtocolHeaders.Ieee754CompatibleParameter;
            item = item with { Body = JsonElement.Parse(ODataJsonResponseWriter.EncodeEntity(entity)) };
        }

        return DeclareEncodingUnlikeEnvelope(item, contentType, batch);
    }

    // The envelope declares one number encoding for the whole batch, so an item written in the other one says so itself.
    private static ODataBatchResponseItem DeclareEncodingUnlikeEnvelope(
        ODataBatchResponseItem item,
        string? contentType,
        HttpRequest batch)
        => contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
            && EncodingOf(contentType) != EnvelopeEncoding(batch)
            ? item with { Headers = WithHeader(item.Headers, ContentTypeHeader, contentType) }
            : item;

    private static ODataNumberEncoding EnvelopeEncoding(HttpRequest batch)
        => batch.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true
            ? ODataNumberEncoding.Standard
            : EncodingOf(batch.Headers.Accept.ToString());

    private static ODataNumberEncoding EncodingOf(string? mediaType)
        => ODataProtocolHeaders.IsIeee754CompatibleMediaType(mediaType)
            ? ODataNumberEncoding.Ieee754Compatible
            : ODataNumberEncoding.Standard;

    private static Dictionary<string, string> WithHeader(Dictionary<string, string>? headers, string name, string value)
    {
        var extended = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (existingName, existingValue) in headers ?? [])
        {
            extended[existingName] = existingValue;
        }

        extended[name] = value;
        return extended;
    }
}
