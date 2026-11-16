// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.Compression;

// Strong validators must differ between content codings, while handlers compute them over the
// uncompressed body. This runs outside response compression: it gives a compressed response's
// strong ETag a coding suffix and removes that suffix from incoming conditional headers, so every
// handler keeps comparing against the tag it computed.
internal static class ContentCodingEntityTags
{
    private const string CodingMarker = "-ce-";

    private static readonly string[] Codings = ["br", "gzip", "zstd", "deflate"];

    internal static Task ApplyAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Request.Headers;
        var codedValidators = RemoveCoding(headers, HeaderNames.IfNoneMatch);
        RemoveCoding(headers, HeaderNames.IfMatch);
        context.Response.OnStarting(
            static state =>
            {
                var (response, coded) = ((HttpResponse, Dictionary<string, string>?))state;
                AddCoding(response, coded);
                return Task.CompletedTask;
            },
            (context.Response, codedValidators));
        return next(context);
    }

    private static Dictionary<string, string>? RemoveCoding(IHeaderDictionary headers, string name)
    {
        var values = headers[name];
        if (StringValues.IsNullOrEmpty(values) || !EntityTagHeaderValue.TryParseList(values, out var tags))
        {
            return null;
        }

        Dictionary<string, string>? coded = null;
        var rewritten = new string[tags.Count];
        for (var index = 0; index < tags.Count; index++)
        {
            var tag = tags[index];
            if (!tag.IsWeak && TryRemoveCoding(tag.Tag.Value!, out var uncoded))
            {
                coded ??= new(StringComparer.Ordinal);
                coded.TryAdd(uncoded, tag.Tag.Value!);
                rewritten[index] = uncoded;
            }
            else
            {
                rewritten[index] = tag.ToString();
            }
        }

        if (coded is not null)
        {
            headers[name] = string.Join(", ", rewritten);
        }

        return coded;
    }

    private static void AddCoding(HttpResponse response, Dictionary<string, string>? codedValidators)
    {
        if (!EntityTagHeaderValue.TryParse(response.Headers.ETag.ToString(), out var etag) || etag.IsWeak)
        {
            return;
        }

        var tag = etag.Tag.Value!;
        if (response.StatusCode == StatusCodes.Status304NotModified)
        {
            if (codedValidators is not null && codedValidators.TryGetValue(tag, out var coded))
            {
                response.Headers.ETag = coded;
            }

            return;
        }

        var coding = response.Headers.ContentEncoding.ToString();
        if (Array.IndexOf(Codings, coding) >= 0)
        {
            response.Headers.ETag = string.Concat(tag.AsSpan(0, tag.Length - 1), CodingMarker, coding, "\"");
        }
    }

    private static bool TryRemoveCoding(string tag, out string uncoded)
    {
        foreach (var coding in Codings)
        {
            var suffixLength = CodingMarker.Length + coding.Length + 1;
            if (tag.Length > suffixLength + 1 &&
                tag.EndsWith(string.Concat(CodingMarker, coding, "\""), StringComparison.Ordinal))
            {
                uncoded = string.Concat(tag.AsSpan(0, tag.Length - suffixLength), "\"");
                return true;
            }
        }

        uncoded = tag;
        return false;
    }
}
